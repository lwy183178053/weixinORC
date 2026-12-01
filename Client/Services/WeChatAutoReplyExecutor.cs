using System.Collections.Concurrent;
using System.Diagnostics;
using Client.Models;

namespace Client.Services
{
    public sealed class AutoReplyAutomationResult
    {
        public bool Success { get; init; }
        public bool WasSent { get; init; }
        public bool VerifiedWal { get; init; }
        public bool UsedNativeVoiceBubble { get; init; }
        public bool WasCancelledByEsc { get; init; }
        public bool WasSkippedByDraft { get; init; }
        public string Message { get; init; } = string.Empty;
        public long ElapsedMs { get; init; }
        public PreparedGroupSession? Session { get; init; }
    }

    /// <summary>
    /// Represents a WeChat group chat window that has already been brought to front,
    /// switched to the verified target group, and had its input box &amp; Send button coordinates located.
    /// Produced by PrepareGroupChatAsync (even while AI generation is still in flight!) and consumed
    /// by SendMessageAsync for near-instant paste &amp; send.
    /// </summary>
    public sealed class PreparedGroupSession
    {
        public bool Success { get; init; }
        public bool WasCancelledByEsc { get; init; }
        public bool UsedFastPathAlreadyInGroup { get; init; }
        public string Message { get; init; } = string.Empty;
        public string GroupName { get; init; } = string.Empty;
        public string DetectedHeader { get; init; } = string.Empty;
        public nint Hwnd { get; init; }
        public int WindowLeft { get; init; }
        public int WindowTop { get; init; }
        public int WindowWidth { get; init; }
        public int WindowHeight { get; init; }
        public int InputX { get; init; }
        public int InputY { get; init; }
        public int SendX { get; init; }
        public int SendY { get; init; }
        public bool HasSendButton { get; init; }
        public bool IsStandaloneWindow { get; init; }
        public long ElapsedMs { get; init; }
        public long UiEpoch { get; set; }
    }

    /// <summary>
    /// High-speed, high-stability visual OCR + Win32 hardware-input automation executor for Personal WeChat PC (4.x &amp; 3.x).
    /// Organized into three focused partial files:
    /// - <c>WeChatAutoReplyExecutor.cs</c>: Core orchestration (PrepareGroupChatAsync, SendMessageAsync, OpenChatSessionInWeChatAsync)
    /// - <c>WeChatAutoReplyExecutor.OcrVision.cs</c>: Generous upper-zone &amp; full-window OCR, search dropdown, title gate, session-list fallback
    /// - <c>WeChatAutoReplyExecutor.Voice.cs</c>: WeChat 4.x native green voice bubble pixel detection &amp; virtual sound card streaming
    /// Pressing ESC at any step aborts immediately.
    /// </summary>
    public sealed partial class WeChatAutoReplyExecutor
    {
        private sealed record RecentActiveWeChatSession(
            nint Hwnd,
            string SessionKey,
            string CleanTarget,
            bool IsGroup,
            bool IsStandaloneWindow,
            Win32WindowHelper.RECT WindowRect,
            int InputX,
            int InputY,
            int SendX,
            int SendY,
            bool HasSendButton,
            DateTimeOffset LastSentUtc);

        private sealed record ManagedPopoutEntry(
            nint Hwnd,
            string SessionKey,
            string Title,
            bool OpenedByUs,
            DateTimeOffset LastUsedUtc);

        private static readonly object RecentSessionLock = new();
        private static RecentActiveWeChatSession? _recentActiveSession;
        private static readonly ConcurrentDictionary<nint, ManagedPopoutEntry> ManagedPopoutWindows = new();

        internal static bool HasCollidingPrivateFriend(string targetName, bool isGroup)
        {
            if (!isGroup || string.IsNullOrWhiteSpace(targetName)) return false;
            if (OcrTextMatcher.ExtractTitleCore(targetName).Length > 10) return false;
            var reader = AppServices.WeChat4Sync.ActiveReader;
            if (reader is null) return false;
            foreach (var f in reader.Friends)
            {
                if (!string.IsNullOrWhiteSpace(f.DisplayName) &&
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetName, f.DisplayName) >= 0.85)
                {
                    return true;
                }
            }
            return false;
        }

        private static void TrackAndEnforcePopoutLru(
            nint hwnd,
            string sessionKey,
            string title,
            bool openedByUs,
            int maxPoolSize)
        {
            if (hwnd == nint.Zero) return;
            var now = DateTimeOffset.UtcNow;

            // Preserve OpenedByUs=true if already opened by us; never hijack user-opened standalone windows!
            ManagedPopoutWindows.AddOrUpdate(
                hwnd,
                _ => new ManagedPopoutEntry(hwnd, sessionKey, title, openedByUs, now),
                (_, existing) => existing with
                {
                    SessionKey = string.IsNullOrWhiteSpace(sessionKey) ? existing.SessionKey : sessionKey,
                    Title = string.IsNullOrWhiteSpace(title) ? existing.Title : title,
                    OpenedByUs = existing.OpenedByUs || openedByUs,
                    LastUsedUtc = now
                });

            // Prune closed or hidden windows from tracking table
            foreach (var kv in ManagedPopoutWindows)
            {
                if (!Win32WindowHelper.IsWindow(kv.Key) || !Win32WindowHelper.IsWindowVisible(kv.Key))
                {
                    ManagedPopoutWindows.TryRemove(kv.Key, out _);
                }
            }

            if (maxPoolSize <= 0) return;

            var ourLiveWindows = ManagedPopoutWindows.Values
                .Where(e => e.OpenedByUs && Win32WindowHelper.IsWindow(e.Hwnd) && Win32WindowHelper.IsWindowVisible(e.Hwnd))
                .OrderBy(e => e.LastUsedUtc)
                .ToList();

            int excess = ourLiveWindows.Count - maxPoolSize;
            foreach (var victim in ourLiveWindows)
            {
                if (excess <= 0) break;
                if (victim.Hwnd == hwnd) continue;

                if (Win32WindowHelper.PostCloseMessage(victim.Hwnd))
                {
                    ManagedPopoutWindows.TryRemove(victim.Hwnd, out _);
                    excess--;
                    AppServices.Logs.Info("AUTO",
                        $"独立窗口池已达上限({maxPoolSize})，已优雅关闭最久未用的自动独立窗「{victim.Title}」(0x{victim.Hwnd:X})。");
                }
            }
        }

        /// <summary>
        /// Zero-cost check (~0.05ms, no focus steal, no OCR) used by speculative pre-warm to skip work when the
        /// target chat is ALREADY foreground in the recent session cache OR already open as a standalone pop-out window.
        /// </summary>
        internal static bool IsTargetAlreadyReadyZeroCost(
            string cleanTarget,
            bool isGroup,
            string? verifySessionKey)
        {
            if (TryReuseRecentActiveSession(cleanTarget, isGroup, verifySessionKey) is not null)
            {
                return true;
            }
            return AppServices.WeChatWindows.FindStandaloneWeChatChatWindow(
                cleanTarget, isGroup, HasCollidingPrivateFriend(cleanTarget, isGroup)) is not null;
        }

        private static async Task<PreparedGroupSession?> TryAcquireStandaloneChatWindowAsync(
            string cleanTarget,
            bool isGroup,
            string? verifySessionKey,
            int slowPad,
            CancellationToken ct)
        {
            var match = AppServices.WeChatWindows.FindStandaloneWeChatChatWindow(
                cleanTarget, isGroup, HasCollidingPrivateFriend(cleanTarget, isGroup));
            if (match is null) return null;

            return await BuildStandaloneSessionFromHwndAsync(
                match.Hwnd, cleanTarget, match.Title, match.ClassName,
                verifySessionKey, openedByUs: false, slowPad, ct);
        }

        private static async Task<PreparedGroupSession?> BuildStandaloneSessionFromHwndAsync(
            nint standaloneHwnd,
            string cleanTarget,
            string windowTitle,
            string className,
            string? verifySessionKey,
            bool openedByUs,
            int slowPad,
            CancellationToken ct)
        {
            if (standaloneHwnd == nint.Zero || !Win32WindowHelper.IsWindow(standaloneHwnd)) return null;

            string? uipiErr = Win32WindowHelper.GetPrivilegeMismatchDetail(standaloneHwnd);
            if (!string.IsNullOrWhiteSpace(uipiErr))
            {
                AppServices.Logs.Warn("AUTO", $"独立聊天窗权限不匹配，回退主窗口流程：{uipiErr}");
                return null;
            }

            if (Win32WindowHelper.IsIconic(standaloneHwnd))
            {
                _ = Win32WindowHelper.ShowWindow(standaloneHwnd, Win32WindowHelper.SW_RESTORE);
                await Task.Delay(130 + slowPad / 2, ct);
            }

            bool alreadyFg = Win32WindowHelper.GetForegroundWindow() == standaloneHwnd;
            if (!alreadyFg)
            {
                _ = Win32WindowHelper.EnsureWindowTrulyActive(standaloneHwnd);
                await Task.Delay(105 + slowPad / 2, ct);
            }

            if (!Win32WindowHelper.IsWindow(standaloneHwnd) ||
                !Win32WindowHelper.IsWindowVisible(standaloneHwnd) ||
                !Win32WindowHelper.GetWindowRect(standaloneHwnd, out var curRect) ||
                curRect.Width < 300 || curRect.Height < 250)
            {
                return null;
            }

            // Final 0.01ms Unicode title sanity confirmation after activation
            string liveTitle = Win32WindowHelper.GetWindowTitleText(standaloneHwnd).Trim();
            if (!string.IsNullOrWhiteSpace(liveTitle) &&
                OcrTextMatcher.ComputeStrictChatTitleSimilarity(cleanTarget, liveTitle) < 0.85)
            {
                return null;
            }

            uint dpi = Win32WindowHelper.GetDpiForWindow(standaloneHwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            var (inX, inY, sX, sY, hasSend) = await LocateInputAndSendBoxAsync(
                standaloneHwnd, curRect, scale, ct, isStandalone: true);

            TrackAndEnforcePopoutLru(
                standaloneHwnd,
                (verifySessionKey ?? cleanTarget).Trim(),
                string.IsNullOrWhiteSpace(liveTitle) ? windowTitle : liveTitle,
                openedByUs,
                AppServices.Settings.Current.RpaMaxPopoutWindows);

            AppServices.Logs.Success("AUTO",
                $"独立聊天窗口 0.05ms 零搜索直达：「{(string.IsNullOrWhiteSpace(liveTitle) ? windowTitle : liveTitle)}」(0x{standaloneHwnd:X}, {className}, {curRect.Width}x{curRect.Height})");

            return new PreparedGroupSession
            {
                Success = true,
                UsedFastPathAlreadyInGroup = true,
                IsStandaloneWindow = true,
                GroupName = cleanTarget,
                DetectedHeader = string.IsNullOrWhiteSpace(liveTitle) ? windowTitle : liveTitle,
                Hwnd = standaloneHwnd,
                WindowLeft = curRect.Left,
                WindowTop = curRect.Top,
                WindowWidth = curRect.Width,
                WindowHeight = curRect.Height,
                InputX = inX,
                InputY = inY,
                SendX = sX,
                SendY = sY,
                HasSendButton = hasSend,
                Message = $"已通过独立聊天窗口直达「{(string.IsNullOrWhiteSpace(liveTitle) ? windowTitle : liveTitle)}」。"
            };
        }

        private static PreparedGroupSession? TryReuseRecentActiveSession(
            string cleanTarget,
            bool isGroup,
            string? verifySessionKey)
        {
            RecentActiveWeChatSession? recent;
            lock (RecentSessionLock)
            {
                recent = _recentActiveSession;
            }
            if (recent is null) return null;
            if ((DateTimeOffset.UtcNow - recent.LastSentUtc).TotalSeconds > 8.0) return null;
            if (recent.IsGroup != isGroup) return null;

            bool sameTarget = !string.IsNullOrWhiteSpace(verifySessionKey) && !string.IsNullOrWhiteSpace(recent.SessionKey)
                ? string.Equals(recent.SessionKey, verifySessionKey.Trim(), StringComparison.OrdinalIgnoreCase)
                : string.Equals(recent.CleanTarget, cleanTarget, StringComparison.OrdinalIgnoreCase);
            if (!sameTarget) return null;

            if (recent.Hwnd == nint.Zero ||
                !Win32WindowHelper.IsWindow(recent.Hwnd) ||
                !Win32WindowHelper.IsWindowVisible(recent.Hwnd) ||
                Win32WindowHelper.GetForegroundWindow() != recent.Hwnd)
            {
                return null;
            }

            if (!Win32WindowHelper.GetWindowRect(recent.Hwnd, out var curRect)) return null;
            if (Math.Abs(curRect.Left - recent.WindowRect.Left) > 4 ||
                Math.Abs(curRect.Top - recent.WindowRect.Top) > 4 ||
                Math.Abs(curRect.Width - recent.WindowRect.Width) > 4 ||
                Math.Abs(curRect.Height - recent.WindowRect.Height) > 4)
            {
                return null;
            }

            return new PreparedGroupSession
            {
                Success = true,
                UsedFastPathAlreadyInGroup = true,
                IsStandaloneWindow = recent.IsStandaloneWindow,
                GroupName = cleanTarget,
                DetectedHeader = cleanTarget,
                Hwnd = recent.Hwnd,
                WindowLeft = curRect.Left,
                WindowTop = curRect.Top,
                WindowWidth = curRect.Width,
                WindowHeight = curRect.Height,
                InputX = recent.InputX,
                InputY = recent.InputY,
                SendX = recent.SendX,
                SendY = recent.SendY,
                HasSendButton = recent.HasSendButton
            };
        }

        internal static void RecordRecentActiveSession(
            PreparedGroupSession session,
            string cleanTarget,
            bool isGroup,
            string? verifySessionKey)
        {
            lock (RecentSessionLock)
            {
                _recentActiveSession = new RecentActiveWeChatSession(
                    Hwnd: session.Hwnd,
                    SessionKey: (verifySessionKey ?? string.Empty).Trim(),
                    CleanTarget: cleanTarget,
                    IsGroup: isGroup,
                    IsStandaloneWindow: session.IsStandaloneWindow,
                    WindowRect: new Win32WindowHelper.RECT
                    {
                        Left = session.WindowLeft,
                        Top = session.WindowTop,
                        Right = session.WindowLeft + session.WindowWidth,
                        Bottom = session.WindowTop + session.WindowHeight
                    },
                    InputX: session.InputX,
                    InputY: session.InputY,
                    SendX: session.SendX,
                    SendY: session.SendY,
                    HasSendButton: session.HasSendButton,
                    LastSentUtc: DateTimeOffset.UtcNow);
            }
        }

        private static void ClearRecentActiveSession()
        {
            lock (RecentSessionLock)
            {
                _recentActiveSession = null;
            }
        }

        /// <summary>
        /// Phase 1 (can run in parallel with LLM generation!):
        /// Ensures WeChat is foreground, checks already-in-group fast path, otherwise searches &amp; confirms dropdown
        /// &amp; clicks into the target group (up to 3 rounds), and locates the Send button + message input box.
        /// </summary>
        public async Task<PreparedGroupSession> PrepareGroupChatAsync(
            string groupName,
            AppSettingsData config,
            CancellationToken ct = default,
            string? verifySessionKey = null)
        {
            var sw = Stopwatch.StartNew();
            string cleanGroup = (groupName ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(cleanGroup))
            {
                return PrepareFail(cleanGroup, "群名称为空，无法定位微信群聊。", sw);
            }
            if (!AppServices.Ocr.RapidEngine.IsAvailable)
            {
                string note = AppServices.Ocr.RapidEngine.AvailabilityNote;
                AppServices.Logs.Error("AUTO", $"本地识别组件不可用：{note}");
                return PrepareFail(cleanGroup, $"本地图文识别组件不可用：{note}", sw);
            }

            var deskStatus = WindowsSessionGuard.CheckInteractiveStatus();
            if (!deskStatus.IsInteractive)
            {
                AppServices.Logs.Warn("AUTO", $"桌面不可交互({deskStatus.ReasonCode})：{deskStatus.Message}");
                return PrepareFail(cleanGroup, deskStatus.Message, sw);
            }

            int slowPad = config.RpaSlowStableMode ? 260 : 0;
            using var overlayScope = OcrRpaHelper.RpaOverlayScope.FromSettings(config);
            using var clipScope = new OcrRpaHelper.ClipboardBackupScope(config.RpaRestoreClipboardAfterSend);

            try
            {
                if (Win32WindowHelper.IsEscapePressed())
                {
                    return PrepareCancelled(cleanGroup, sw);
                }

                // Step 0 (0.05ms Zero-OCR Standalone Pop-Out Fast-Path): If this group is ALREADY popped out into
                // a standalone chat window, activate it directly with zero main-window switching or top-bar OCR!
                var standaloneGrp = await TryAcquireStandaloneChatWindowAsync(cleanGroup, isGroup: true, verifySessionKey, slowPad, ct);
                if (standaloneGrp is not null)
                {
                    sw.Stop();
                    return new PreparedGroupSession
                    {
                        Success = true,
                        UsedFastPathAlreadyInGroup = true,
                        IsStandaloneWindow = true,
                        GroupName = standaloneGrp.GroupName,
                        DetectedHeader = standaloneGrp.DetectedHeader,
                        Hwnd = standaloneGrp.Hwnd,
                        WindowLeft = standaloneGrp.WindowLeft,
                        WindowTop = standaloneGrp.WindowTop,
                        WindowWidth = standaloneGrp.WindowWidth,
                        WindowHeight = standaloneGrp.WindowHeight,
                        InputX = standaloneGrp.InputX,
                        InputY = standaloneGrp.InputY,
                        SendX = standaloneGrp.SendX,
                        SendY = standaloneGrp.SendY,
                        HasSendButton = standaloneGrp.HasSendButton,
                        ElapsedMs = sw.ElapsedMilliseconds,
                        Message = standaloneGrp.Message
                    };
                }

                // Step 1: Ensure WeChat window is visible & foreground
                var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeChatWindowReadyAsync(slowPad, ct);
                if (!readyOk)
                {
                    return PrepareFail(cleanGroup, readyErr, sw);
                }

                if (Win32WindowHelper.IsEscapePressed()) return PrepareCancelled(cleanGroup, sw);

                // Step 2a (UIA-First Fast-Path, ~5ms, 0 OCR): Check exact Unicode right-pane chat title via COM IUIAutomation
                var uiaVisRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: true);
                if (UiAutomationHelper.TryConfirmAlreadyInTargetChat(
                        hwnd, uiaVisRect, cleanGroup, isGroup: true, requireGroupHint: true, out string uiaHeader))
                {
                    AppServices.Logs.Success("AUTO", $"UIA 免 OCR 命中当前群聊「{uiaHeader}」（目标=「{cleanGroup}」）。");
                    var (inX, inY, sX, sY, hasSend) = await LocateInputAndSendBoxAsync(hwnd, rawRect, scale, ct);
                    sw.Stop();
                    return new PreparedGroupSession
                    {
                        Success = true,
                        UsedFastPathAlreadyInGroup = true,
                        GroupName = cleanGroup,
                        DetectedHeader = uiaHeader,
                        Hwnd = hwnd,
                        WindowLeft = rawRect.Left,
                        WindowTop = rawRect.Top,
                        WindowWidth = rawRect.Width,
                        WindowHeight = rawRect.Height,
                        InputX = inX,
                        InputY = inY,
                        SendX = sX,
                        SendY = sY,
                        HasSendButton = hasSend,
                        ElapsedMs = sw.ElapsedMilliseconds,
                        Message = $"微信已处于目标群「{uiaHeader}」（UIA 快检）。"
                    };
                }

                // Step 2b (RapidOCR Fallback): Generous upper-zone ROI OCR (~60ms, 17.5% height with pixel-detected horizontal/vertical
                // partition dividers so titles are NEVER clipped and message bubbles/chat list are logically excluded!)
                var topCapture = await CaptureTopBarRoiAsync(hwnd, rawRect, "顶部宽裕快检", ct);
                if (topCapture is null)
                {
                    return PrepareFail(cleanGroup, "截取微信顶部栏画面失败，请确认微信窗口未被最小化。", sw);
                }

                var (alreadyInGroup, topBar, detectedHeader, matchedTitleBounds) = await TryVerifyAlreadyInTargetFastPathAsync(
                    hwnd, rawRect, topCapture, cleanGroup, isGroup: true, requireGroupHint: true, slowPad, ct);

                if (alreadyInGroup)
                {
                    ShowTopBarVerdict(
                        topBar, "顶部宽裕快检",
                        verdictText: $"✓ 已在目标群：{detectedHeader}",
                        tone: OcrVisualTone.Success,
                        matchedBounds: matchedTitleBounds,
                        matchedTag: "当前群聊");
                    var (inX, inY, sX, sY, hasSend) = await LocateInputAndSendBoxAsync(hwnd, rawRect, scale, ct);
                    sw.Stop();
                    return new PreparedGroupSession
                    {
                        Success = true,
                        UsedFastPathAlreadyInGroup = true,
                        GroupName = cleanGroup,
                        DetectedHeader = detectedHeader,
                        Hwnd = hwnd,
                        WindowLeft = rawRect.Left,
                        WindowTop = rawRect.Top,
                        WindowWidth = rawRect.Width,
                        WindowHeight = rawRect.Height,
                        InputX = inX,
                        InputY = inY,
                        SendX = sX,
                        SendY = sY,
                        HasSendButton = hasSend,
                        ElapsedMs = sw.ElapsedMilliseconds,
                        Message = $"微信已处于目标群「{detectedHeader}」。"
                    };
                }

                OcrVisualOverlay.AnnotateLastResult(
                    $"当前「{detectedHeader}」→ 切换群「{cleanGroup}」",
                    OcrVisualTone.Scan);

                int searchX, searchY, searchBottomScreenY;
                (topBar, searchX, searchY, searchBottomScreenY) = await EnsureCleanTopBarAndSearchBoxAsync(
                    hwnd, rawRect, scale, topBar, slowPad, ct);

                // Step 2.5 (Zero-Search Fast-Path): When SessionTable shows this group is already in the top ~7 active
                // left-sidebar sessions (with no colliding names), scan the visible left list ONCE and click (or double-click
                // to auto-popout into the LRU standalone pool) directly!
                bool switchedOk = false;
                string lastHeaderSeen = detectedHeader;
                bool wantAutoPopout = config.RpaAutoPopoutActiveChats && config.RpaMaxPopoutWindows > 0;
                if (AppServices.WeChat4Sync.IsSessionInTopVisibleList(verifySessionKey, cleanGroup, isGroup: true, topN: 7))
                {
                    var (directOk, directHeader, poppedHwnd) = await TryLocateGroupInSessionListAsync(
                        hwnd, rawRect, cleanGroup, isGroup: true, verifyTitle: true, topBar.DividerX, slowPad, ct,
                        maxPasses: 1, minMatchScore: 0.84, tryAutoPopout: wantAutoPopout);
                    if (directOk)
                    {
                        if (poppedHwnd != nint.Zero)
                        {
                            var poppedSession = await BuildStandaloneSessionFromHwndAsync(
                                poppedHwnd, cleanGroup, directHeader, Win32WindowHelper.GetWindowClassName(poppedHwnd),
                                verifySessionKey, openedByUs: true, slowPad, ct);
                            if (poppedSession is not null)
                            {
                                sw.Stop();
                                return new PreparedGroupSession
                                {
                                    Success = true,
                                    UsedFastPathAlreadyInGroup = false,
                                    IsStandaloneWindow = true,
                                    GroupName = poppedSession.GroupName,
                                    DetectedHeader = poppedSession.DetectedHeader,
                                    Hwnd = poppedSession.Hwnd,
                                    WindowLeft = poppedSession.WindowLeft,
                                    WindowTop = poppedSession.WindowTop,
                                    WindowWidth = poppedSession.WindowWidth,
                                    WindowHeight = poppedSession.WindowHeight,
                                    InputX = poppedSession.InputX,
                                    InputY = poppedSession.InputY,
                                    SendX = poppedSession.SendX,
                                    SendY = poppedSession.SendY,
                                    HasSendButton = poppedSession.HasSendButton,
                                    ElapsedMs = sw.ElapsedMilliseconds,
                                    Message = $"已通过左侧会话双击弹出独立窗「{poppedSession.DetectedHeader}」。"
                                };
                            }
                        }

                        switchedOk = true;
                        detectedHeader = directHeader;
                        AppServices.Logs.Success("AUTO",
                            $"免搜索直达：目标群「{cleanGroup}」位于最近活跃会话前排，已通过左侧列表直点切入「{detectedHeader}」。");
                    }
                }

                // Step 3: Search group -> confirm floating dropdown rendered -> click with up to 3 retry rounds
                // Round 1 uses exact group name; if group name has weird spaces/emojis/brackets, later rounds try
                // clean normalized/segment keywords (strict full-title verification still guards every match!).
                const int maxSwitchRounds = 3;
                var groupFallbackQueries = OcrTextMatcher.BuildSearchFallbackKeywords(cleanGroup);

                (int Dx, int Dy)[] clickOffsets =
                [
                    (0, 0),
                    (-22, 0),
                    (24, 2)
                ];

                for (int round = 1; !switchedOk && round <= maxSwitchRounds; round++)
                {
                    if (Win32WindowHelper.IsEscapePressed()) return PrepareCancelled(cleanGroup, sw);

                    string roundQuery = round == 1
                        ? cleanGroup
                        : (round - 2 < groupFallbackQueries.Count ? groupFallbackQueries[round - 2] : cleanGroup);

                    rawRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: false);
                    var leftDropRect = ComputeLeftDropdownScreenRect(hwnd, rawRect, topBar.DividerX);
                    bool searchAlreadyEmpty = round == 1 && HasIdleSearchPlaceholder(topBar);

                    Win32WindowHelper.LeftClickAt(searchX, searchY, hwnd, $"点击微信搜索栏(第{round}轮)", skipReactivate: true);
                    await Task.Delay(120 + slowPad, ct);

                    if (Win32WindowHelper.IsEscapePressed()) return PrepareCancelled(cleanGroup, sw);

                    // Snapshot left dropdown pixels RIGHT BEFORE pasting keyword so WaitForTargetInDropdownAsync
                    // reacts dynamically the instant WeChat renders the search results (no fixed long wait!)
                    byte[]? beforeSearchBgra = Win32WindowHelper.CaptureScreenRectBgra(
                        leftDropRect.Left, leftDropRect.Top, leftDropRect.Width, leftDropRect.Height);

                    clipScope.MarkTouched();
                    if (!string.Equals(roundQuery, cleanGroup, StringComparison.Ordinal))
                    {
                        AppServices.Logs.Info("AUTO", $"第 {round} 轮使用去空格/符号关键词「{roundQuery}」检索群聊「{cleanGroup}」...");
                    }
                    await InputSearchKeywordAsync(roundQuery, ct, alreadyEmpty: searchAlreadyEmpty);

                    var (dropdownOcr, dropdownRect, matchedGroup) = await WaitForTargetInDropdownAsync(
                        hwnd, rawRect, roundQuery, cleanGroup, isGroup: true, searchBottomScreenY, topBar.DividerX, slowPad, ct,
                        beforeSearchLeftBgra: beforeSearchBgra);

                    if (Win32WindowHelper.IsEscapePressed())
                    {
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                        return PrepareCancelled(cleanGroup, sw);
                    }

                    if (dropdownOcr is null || matchedGroup is null)
                    {
                        AppServices.Logs.Warn("AUTO", $"第 {round}/{maxSwitchRounds} 轮未在搜索下拉框中确认到群聊「{cleanGroup}」，关闭搜索框准备重试...");
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                        await Task.Delay(150 + slowPad, ct);
                        continue;
                    }

                    var (dx, dy) = clickOffsets[Math.Min(round - 1, clickOffsets.Length - 1)];
                    double targetImgX = matchedGroup.Bounds.X + matchedGroup.Bounds.Width * 0.5 + dx * scale;
                    double targetImgY = matchedGroup.Bounds.Y + matchedGroup.Bounds.Height * 0.5 + dy * scale;
                    var (grpClickX, grpClickY) = OcrRpaHelper.ImageToScreen(dropdownRect, dropdownOcr, targetImgX, targetImgY);

                    var (dropdownClosed, afterClickTop) = await ClickDropdownResultAndConfirmClosedAsync(
                        hwnd, rawRect, dropdownRect, grpClickX, grpClickY,
                        searchBottomScreenY, topBar.DividerX, slowPad,
                        clickLabel: $"点击群聊搜索结果「{cleanGroup}」#{round}",
                        confirmStageLabel: $"确认切群完成(第{round}轮)",
                        enterLogContext: $"第 {round} 轮进入群「{cleanGroup}」",
                        ct: ct);
                    if (Win32WindowHelper.IsEscapePressed()) return PrepareCancelled(cleanGroup, sw);

                    if (dropdownClosed)
                    {
                        detectedHeader = matchedGroup.Text;
                        if (afterClickTop is not null)
                        {
                            ShowTopBarVerdict(
                                afterClickTop, $"已点击切群(第{round}轮)",
                                verdictText: $"✓ 已切换至群：{cleanGroup}",
                                tone: OcrVisualTone.Success);
                        }
                        switchedOk = true;
                        AppServices.Logs.Success("AUTO",
                            $"第 {round} 轮已点击搜索结果「{matchedGroup.Text}」并确认切入群「{cleanGroup}」。");
                        break;
                    }

                    AppServices.Logs.Warn("AUTO",
                        $"第 {round}/{maxSwitchRounds} 轮点击后搜索下拉框仍未关闭（目标群「{cleanGroup}」），收起搜索框准备重试...");
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await Task.Delay(180 + slowPad, ct);
                }

                if (!switchedOk)
                {
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await Task.Delay(240 + slowPad, ct);

                    // Fallback #2 (crucial for unnamed / WeCom external @im.chatroom groups):
                    // Scan the visible left chat session list pane directly!
                    var (listOk, listHeader, listPoppedHwnd) = await TryLocateGroupInSessionListAsync(
                        hwnd, rawRect, cleanGroup, isGroup: true, verifyTitle: false, topBar.DividerX, slowPad, ct,
                        tryAutoPopout: wantAutoPopout);
                    if (listOk)
                    {
                        if (listPoppedHwnd != nint.Zero)
                        {
                            var poppedSession = await BuildStandaloneSessionFromHwndAsync(
                                listPoppedHwnd, cleanGroup, listHeader, Win32WindowHelper.GetWindowClassName(listPoppedHwnd),
                                verifySessionKey, openedByUs: true, slowPad, ct);
                            if (poppedSession is not null)
                            {
                                sw.Stop();
                                return new PreparedGroupSession
                                {
                                    Success = true,
                                    UsedFastPathAlreadyInGroup = false,
                                    IsStandaloneWindow = true,
                                    GroupName = poppedSession.GroupName,
                                    DetectedHeader = poppedSession.DetectedHeader,
                                    Hwnd = poppedSession.Hwnd,
                                    WindowLeft = poppedSession.WindowLeft,
                                    WindowTop = poppedSession.WindowTop,
                                    WindowWidth = poppedSession.WindowWidth,
                                    WindowHeight = poppedSession.WindowHeight,
                                    InputX = poppedSession.InputX,
                                    InputY = poppedSession.InputY,
                                    SendX = poppedSession.SendX,
                                    SendY = poppedSession.SendY,
                                    HasSendButton = poppedSession.HasSendButton,
                                    ElapsedMs = sw.ElapsedMilliseconds,
                                    Message = $"已通过左侧列表双击弹出独立窗「{poppedSession.DetectedHeader}」。"
                                };
                            }
                        }

                        switchedOk = true;
                        detectedHeader = listHeader;
                        AppServices.Logs.Success("AUTO",
                            $"通过左侧会话列表兜底定位成功进入群「{detectedHeader}」（目标=「{cleanGroup}」）。");
                    }
                }

                if (!switchedOk)
                {
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    string reason = string.IsNullOrWhiteSpace(lastHeaderSeen)
                        ? $"连续 {maxSwitchRounds} 次搜索及左侧会话列表兜底均未确认到群聊「{cleanGroup}」（卡在找不到群，已安全中止，未误发消息）。"
                        : $"连续 {maxSwitchRounds} 次尝试进入群「{cleanGroup}」未成功（当前聊天标题仍为「{lastHeaderSeen}」，已安全中止发送）。";
                    AppServices.Logs.Warn("AUTO", reason);
                    return PrepareFail(cleanGroup, reason, sw);
                }

                // Step 4: Locate Send button & message input box via tiny bottom-right ROI (~70ms)
                var (inputX, inputY, sendX, sendY, hasSendBtn) = await LocateInputAndSendBoxAsync(hwnd, rawRect, scale, ct);
                sw.Stop();
                return new PreparedGroupSession
                {
                    Success = true,
                    UsedFastPathAlreadyInGroup = false,
                    GroupName = cleanGroup,
                    DetectedHeader = detectedHeader,
                    Hwnd = hwnd,
                    WindowLeft = rawRect.Left,
                    WindowTop = rawRect.Top,
                    WindowWidth = rawRect.Width,
                    WindowHeight = rawRect.Height,
                    InputX = inputX,
                    InputY = inputY,
                    SendX = sendX,
                    SendY = sendY,
                    HasSendButton = hasSendBtn,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Message = $"已进入目标群「{detectedHeader}」。"
                };
            }
            catch (OperationCanceledException)
            {
                return PrepareCancelled(cleanGroup, sw);
            }
            catch (Exception ex)
            {
                AppServices.Logs.Error("AUTO", $"准备微信群「{cleanGroup}」界面异常：{ex.Message}");
                return PrepareFail(cleanGroup, $"定位微信群异常：{ex.Message}", sw);
            }
        }

        /// <summary>
        /// Single canonical outbound OCR+RPA delivery pipeline for personal WeChat (4.x &amp; 3.x).
        /// Handles private chats &amp; groups, pre-opened session fast-path, dynamic pixel-driven dropdown &amp; paste guards,
        /// files/images (CF_HDROP), atomic plain-text @mention prefixing,
        /// WeChat 4.x native voice bubbles via virtual sound card (with automatic audio-file fallback),
        /// ESC abort, clipboard restoration, and WAL delivery confirmation.
        /// Used uniformly by Zhimei IM downlink, auto-reply, and workbench UI via ImOutboundService.
        /// </summary>
        public async Task<AutoReplyAutomationResult> SendMessageAsync(
            string searchKey,
            string expectedDisplayName,
            bool isGroup,
            string? text = null,
            IReadOnlyList<string>? filePaths = null,
            string? voiceAudioPath = null,
            IReadOnlyList<string>? atDisplayNames = null,
            string? verifySessionKey = null,
            PreparedGroupSession? preparedSession = null,
            bool autoSend = true,
            bool verifyWal = true,
            string? fallbackSearchKey = null,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            var config = AppServices.Settings.Current;
            string cleanKey = (searchKey ?? string.Empty).Trim();
            string cleanTarget = string.IsNullOrWhiteSpace(expectedDisplayName) ? cleanKey : expectedDisplayName.Trim();
            string cleanReply = (text ?? string.Empty).Trim();
            if (isGroup && !string.IsNullOrWhiteSpace(cleanReply) && atDisplayNames is { Count: > 0 })
            {
                cleanReply = OcrTextMatcher.PrependAtMentionText(cleanReply, atDisplayNames);
            }

            var validFiles = (filePaths ?? [])
                .Where(fp => !string.IsNullOrWhiteSpace(fp) && File.Exists(fp))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            bool hasAudio = !string.IsNullOrWhiteSpace(voiceAudioPath) && File.Exists(voiceAudioPath);

            if (string.IsNullOrWhiteSpace(cleanKey))
            {
                return Fail("目标联系人或群名称为空，无法定位微信会话。", sw);
            }
            if (string.IsNullOrWhiteSpace(cleanReply) && validFiles.Count == 0 && !hasAudio)
            {
                return Fail("待发送的文本、文件与语音内容均为空。", sw);
            }

            var deskStatus = WindowsSessionGuard.CheckInteractiveStatus();
            if (!deskStatus.IsInteractive)
            {
                return Fail(deskStatus.Message, sw);
            }

            int slowPad = config.RpaSlowStableMode ? 250 : 0;
            using var overlayScope = OcrRpaHelper.RpaOverlayScope.FromSettings(config);
            using var clipScope = new OcrRpaHelper.ClipboardBackupScope(config.RpaRestoreClipboardAfterSend);

            AppServices.Logs.Info("AUTO",
                $"开始执行微信统一发送：目标=「{cleanTarget}」({(isGroup ? "群聊" : "私聊")})，预开复用={(preparedSession?.Success == true ? "是" : "否")}，文本={cleanReply.Length}字，文件={validFiles.Count}，语音={(hasAudio ? "有" : "无")}，自动发送={(autoSend ? "是" : "仅粘贴")}");

            try
            {
                if (CheckEscAborted(out var escRes, sw)) return escRes;

                PreparedGroupSession? session = TryReuseRecentActiveSession(cleanTarget, isGroup, verifySessionKey);
                if (session is not null)
                {
                    AppServices.Logs.Info("AUTO",
                        $"同会话连发直复用：「{cleanTarget}」仍在当前前台{(session.IsStandaloneWindow ? "独立" : "主")}窗口，跳过切窗与按钮定位直接发送。");
                }
                else
                {
                    // Priority 1 (0.05ms Zero-OCR Standalone Pop-Out Fast-Path): works for BOTH groups & private chats!
                    session = await TryAcquireStandaloneChatWindowAsync(cleanTarget, isGroup, verifySessionKey, slowPad, ct);
                }

                if (session is not null)
                {
                    // Ready via recent active session or standalone pop-out window
                }
                else if (isGroup)
                {
                    // Reuse pre-opened group session if valid & still on target group
                    if (preparedSession is { Success: true } &&
                        string.Equals(preparedSession.GroupName, cleanTarget, StringComparison.OrdinalIgnoreCase) &&
                        preparedSession.Hwnd != nint.Zero &&
                        Win32WindowHelper.IsWindow(preparedSession.Hwnd))
                    {
                        bool alreadyFg = Win32WindowHelper.GetForegroundWindow() == preparedSession.Hwnd;
                        if (!alreadyFg)
                        {
                            _ = Win32WindowHelper.EnsureWindowTrulyActive(preparedSession.Hwnd);
                            await Task.Delay(140 + slowPad, ct);
                        }

                        if (!preparedSession.IsStandaloneWindow &&
                            Win32WindowHelper.EnsureFixedOcrWindowLayout(
                                preparedSession.Hwnd,
                                Win32WindowHelper.StandardOcrWeChatLogicalWidth,
                                Win32WindowHelper.StandardOcrWeChatLogicalHeight))
                        {
                            await Task.Delay(180 + slowPad, ct);
                        }

                        if (Win32WindowHelper.GetWindowRect(preparedSession.Hwnd, out var curRect) &&
                            curRect.Width >= 300 && curRect.Height >= 250)
                        {
                            bool stillTarget;
                            if (preparedSession.IsStandaloneWindow)
                            {
                                string liveStandTitle = Win32WindowHelper.GetWindowTitleText(preparedSession.Hwnd).Trim();
                                stillTarget = !string.IsNullOrWhiteSpace(liveStandTitle) &&
                                              OcrTextMatcher.ComputeStrictChatTitleSimilarity(cleanTarget, liveStandTitle) >= 0.85;
                            }
                            else
                            {
                                var curVisRect = OcrRpaHelper.GetEffectiveWindowRect(preparedSession.Hwnd, curRect, preferVisibleBounds: true);
                                stillTarget = UiAutomationHelper.TryConfirmAlreadyInTargetChat(
                                    preparedSession.Hwnd, curVisRect, cleanTarget, isGroup: true, requireGroupHint: false, out _);
                                if (!stillTarget)
                                {
                                    var topCheck = await CaptureTopBarRoiAsync(preparedSession.Hwnd, curRect, "发送前复核群标题", ct);
                                    stillTarget = topCheck is not null &&
                                                  (await VerifyOpenedChatTitleWithPrecisionZoomAsync(topCheck, cleanTarget, isGroup: true, requireGroupHint: false, ct)).Ok &&
                                                  HasIdleSearchPlaceholder(topCheck);
                                }
                            }

                            if (stillTarget)
                            {
                                bool moved = Math.Abs(curRect.Left - preparedSession.WindowLeft) > 4 ||
                                             Math.Abs(curRect.Top - preparedSession.WindowTop) > 4 ||
                                             Math.Abs(curRect.Width - preparedSession.WindowWidth) > 4 ||
                                             Math.Abs(curRect.Height - preparedSession.WindowHeight) > 4;
                                if (moved)
                                {
                                    uint dpiM = Win32WindowHelper.GetDpiForWindow(preparedSession.Hwnd);
                                    double scaleM = dpiM > 0 ? dpiM / 96.0 : 1.0;
                                    var (inX, inY, sX, sY, hasSend) = await LocateInputAndSendBoxAsync(
                                        preparedSession.Hwnd, curRect, scaleM, ct, isStandalone: preparedSession.IsStandaloneWindow);
                                    session = new PreparedGroupSession
                                    {
                                        Success = true,
                                        IsStandaloneWindow = preparedSession.IsStandaloneWindow,
                                        GroupName = cleanTarget,
                                        DetectedHeader = preparedSession.DetectedHeader,
                                        Hwnd = preparedSession.Hwnd,
                                        WindowLeft = curRect.Left,
                                        WindowTop = curRect.Top,
                                        WindowWidth = curRect.Width,
                                        WindowHeight = curRect.Height,
                                        InputX = inX,
                                        InputY = inY,
                                        SendX = sX,
                                        SendY = sY,
                                        HasSendButton = hasSend
                                    };
                                }
                                else
                                {
                                    session = preparedSession;
                                }
                            }
                            else
                            {
                                AppServices.Logs.Warn("AUTO", $"等待期间微信会话已变动，重新定位群「{cleanTarget}」...");
                            }
                        }
                    }

                    if (session is null)
                    {
                        session = await PrepareGroupChatAsync(cleanTarget, config, ct, verifySessionKey);
                        if (session.WasCancelledByEsc)
                        {
                            sw.Stop();
                            return new AutoReplyAutomationResult
                            {
                                Success = false,
                                WasCancelledByEsc = true,
                                Message = session.Message,
                                ElapsedMs = sw.ElapsedMilliseconds
                            };
                        }
                        if (!session.Success)
                        {
                            return Fail(session.Message, sw);
                        }
                    }
                }
                else
                {
                    var (openOk, openMsg, hwnd, rawRect, scale, isStandaloneWin) = await OpenPrivateChatCoreAsync(
                        cleanKey, cleanTarget, fallbackSearchKey, slowPad, ct, verifySessionKey);
                    if (!openOk) return Fail(openMsg, sw);

                    var (inX, inY, sX, sY, hasSend) = await LocateInputAndSendBoxAsync(hwnd, rawRect, scale, ct, isStandalone: isStandaloneWin);
                    session = new PreparedGroupSession
                    {
                        Success = true,
                        IsStandaloneWindow = isStandaloneWin,
                        GroupName = cleanTarget,
                        Hwnd = hwnd,
                        WindowLeft = rawRect.Left,
                        WindowTop = rawRect.Top,
                        WindowWidth = rawRect.Width,
                        WindowHeight = rawRect.Height,
                        InputX = inX,
                        InputY = inY,
                        SendX = sX,
                        SendY = sY,
                        HasSendButton = hasSend
                    };
                }

                if (CheckEscAborted(out escRes, sw)) return escRes;

                uint winDpi = Win32WindowHelper.GetDpiForWindow(session.Hwnd);
                double winScale = winDpi > 0 ? winDpi / 96.0 : 1.0;
                var sessionRect = new Win32WindowHelper.RECT
                {
                    Left = session.WindowLeft,
                    Top = session.WindowTop,
                    Right = session.WindowLeft + session.WindowWidth,
                    Bottom = session.WindowTop + session.WindowHeight
                };

                // Lightweight pre-send sanity check: verify WeChat window is still alive/visible and no search dropdown
                // is obstructing the composer (no secondary header-text rejection since search click already confirmed switching).
                if (session.Hwnd == nint.Zero || !Win32WindowHelper.IsWindow(session.Hwnd) || !Win32WindowHelper.IsWindowVisible(session.Hwnd))
                {
                    return Fail($"发送前检测到微信窗口已关闭或隐藏（目标=「{cleanTarget}」），已中止发送。", sw);
                }

                // Capture pre-send local DB watermark & FSW change generation BEFORE sending so post-send confirmation
                // strictly verifies a brand-new outgoing row (zero false positives from earlier identical messages!).
                bool needWalVerify = autoSend && verifyWal && !string.IsNullOrWhiteSpace(verifySessionKey);
                WeChat4Db.WeChat4Reader.WeChat4DeliveryWatermark preSendWatermark = default;
                long preSendDbGen = AppServices.WeChat4Sync.CurrentMessageDbChangeGen;
                if (needWalVerify)
                {
                    (preSendWatermark, preSendDbGen) = await AppServices.WeChat4Sync.CaptureDeliveryWatermarkAsync(verifySessionKey!, ct);
                }

                DateTimeOffset sentWindowStartUtc = DateTimeOffset.UtcNow;
                var deliveredNotes = new List<string>(4);
                bool usedNativeVoice = false;
                byte[]? prePasteCleanInputStrip = null;
                Win32WindowHelper.RECT textVisRect = default;
                double textEffScale = winScale;

                // Step A: Files / images / videos via CF_HDROP paste (pixel-change settle + single send trigger)
                double inputLeftFraction = session.IsStandaloneWindow ? 0.06 : 0.30;
                if (validFiles.Count > 0)
                {
                    var mediaVisRect = OcrRpaHelper.GetEffectiveWindowRect(session.Hwnd, sessionRect, preferVisibleBounds: true);
                    var mediaPreviewRect = new Win32WindowHelper.RECT
                    {
                        Left = mediaVisRect.Left + (int)Math.Round(mediaVisRect.Width * (session.IsStandaloneWindow ? 0.04 : 0.28)),
                        Top = mediaVisRect.Top + (int)Math.Round(mediaVisRect.Height * 0.65),
                        Right = mediaVisRect.Right - 12,
                        Bottom = mediaVisRect.Bottom - 12
                    };

                    foreach (string fp in validFiles)
                    {
                        Win32WindowHelper.LeftClickAt(session.InputX, session.InputY, session.Hwnd, "点击微信输入框(媒体)", skipReactivate: true);
                        await Task.Delay(90 + slowPad, ct);
                        if (CheckEscAborted(out escRes, sw)) return escRes;

                        byte[]? beforePasteBgra = Win32WindowHelper.CaptureScreenRectBgra(
                            mediaPreviewRect.Left, mediaPreviewRect.Top, mediaPreviewRect.Width, mediaPreviewRect.Height);

                        clipScope.MarkTouched();
                        if (!Win32WindowHelper.SetClipboardFileDropList(fp))
                        {
                            return Fail($"将文件写入剪贴板失败：{fp}", sw);
                        }
                        await Task.Delay(45, ct);
                        Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                        _ = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                            mediaPreviewRect, beforePasteBgra,
                            minDiffPixels: 60, maxWaitMs: 380 + slowPad, pollIntervalMs: 35, settleMs: 50, pixelStep: 2, ct: ct);

                        if (autoSend)
                        {
                            byte[]? beforeSendBgra = Win32WindowHelper.CaptureScreenRectBgra(
                                mediaPreviewRect.Left, mediaPreviewRect.Top, mediaPreviewRect.Width, mediaPreviewRect.Height);
                            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                            var (sentByEnter, _, _) = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                                mediaPreviewRect, beforeSendBgra,
                                minDiffPixels: 40, maxWaitMs: 260 + slowPad, pollIntervalMs: 35, settleMs: 40, pixelStep: 2, ct: ct);
                            if (!sentByEnter && session.HasSendButton)
                            {
                                Win32WindowHelper.LeftClickAt(session.SendX, session.SendY, session.Hwnd, "回车未发出补点微信发送(媒体)", skipReactivate: true);
                                await Task.Delay(140 + slowPad, ct);
                            }
                            deliveredNotes.Add("媒体已发送");
                        }
                        else
                        {
                            deliveredNotes.Add("媒体已粘贴待确认");
                        }
                    }
                }

                // Step B: Text (any group @mention nicknames have already been prepended into cleanReply as plain text
                // so the full message pastes atomically in one Ctrl+V with zero @-popup interference)
                if (!string.IsNullOrWhiteSpace(cleanReply))
                {
                    textVisRect = OcrRpaHelper.GetEffectiveWindowRect(session.Hwnd, sessionRect, preferVisibleBounds: true);
                    textEffScale = Math.Max(winScale, Math.Min(textVisRect.Width / 1040.0, textVisRect.Height / 720.0));
                    _ = Win32WindowHelper.EnsureWindowTrulyActive(session.Hwnd);

                    Win32WindowHelper.LeftClickAt(session.InputX, session.InputY, session.Hwnd, "点击微信消息输入框", skipReactivate: true);
                    await Task.Delay(110 + slowPad, ct);
                    if (CheckEscAborted(out escRes, sw)) return escRes;

                    // Pre-paste leftover guard: if unsent text is ALREADY sitting in this chat's input box
                    // (e.g. from an earlier stalled send), click Send ONCE to flush it cleanly before pasting the new text!
                    if (autoSend && IsWeChatInputNonEmpty(textVisRect, session, textEffScale))
                    {
                        AppServices.Logs.Warn("AUTO", $"检测到「{cleanTarget}」微信输入框已有残留未发文字，先补点一次发送清空后再粘贴本次消息...");
                        TriggerWeChatSendAction(session, "清空残留文字点击微信发送");

                        var flushSw = Stopwatch.StartNew();
                        int flushMaxMs = 320 + slowPad;
                        while (flushSw.ElapsedMilliseconds < flushMaxMs)
                        {
                            await Task.Delay(35, ct);
                            if (CheckEscAborted(out escRes, sw)) return escRes;
                            if (!IsWeChatInputNonEmpty(textVisRect, session, textEffScale)) break;
                        }

                        await Task.Delay(110, ct);
                        Win32WindowHelper.LeftClickAt(session.InputX, session.InputY, session.Hwnd, "清空残留后重聚微信输入框", skipReactivate: true);
                        await Task.Delay(80 + slowPad, ct);

                        // Refresh pre-send DB watermark after flushing leftover text so the flushed draft can never be mistaken for the new reply!
                        if (needWalVerify)
                        {
                            (preSendWatermark, preSendDbGen) = await AppServices.WeChat4Sync.CaptureDeliveryWatermarkAsync(verifySessionKey!, ct);
                        }
                        sentWindowStartUtc = DateTimeOffset.UtcNow;
                    }

                    // Snapshot clean empty input box pixels right before pasting (<5ms) starting from the left edge of the
                    // composer (~30% width on main window, ~6% on standalone window) so even short replies trigger pixel-diff cleanly
                    prePasteCleanInputStrip = OcrRpaHelper.TryCaptureInputStripBgra(textVisRect, session.InputY, textEffScale, leftFraction: inputLeftFraction);

                    clipScope.MarkTouched();
                    await PasteOrTypeUnicodeTextAsync(cleanReply, pasteDelayMs: 45, ct);

                    // Dynamic paste guard: polls every 35ms until text visibly renders in the input box (typically 45~80ms
                    // instead of blind 280ms sleep); if unchanged after 320ms, refocuses and retries pasting once!
                    bool pasteRendered = await OcrRpaHelper.WaitForInputStripChangeAsync(
                        textVisRect, session.InputY, textEffScale, prePasteCleanInputStrip,
                        leftFraction: inputLeftFraction, minDiffPixels: 10, maxWaitMs: 320 + slowPad, ct: ct);
                    if (!pasteRendered)
                    {
                        AppServices.Logs.Warn("AUTO", "首次粘贴后检测到微信输入框画面无变化，重新聚焦输入框并重试粘贴...");
                        _ = Win32WindowHelper.EnsureWindowTrulyActive(session.Hwnd);
                        int retryX = textVisRect.Left + (int)Math.Round(textVisRect.Width * (session.IsStandaloneWindow ? 0.38 : 0.52));
                        int retryY = textVisRect.Top + (int)Math.Round(textVisRect.Height * 0.895);
                        Win32WindowHelper.LeftClickAt(retryX, retryY, session.Hwnd, "重试聚焦微信输入框", skipReactivate: true);
                        await Task.Delay(180 + slowPad, ct);
                        byte[]? retryBefore = OcrRpaHelper.TryCaptureInputStripBgra(textVisRect, retryY, textEffScale, leftFraction: inputLeftFraction);
                        prePasteCleanInputStrip = retryBefore ?? prePasteCleanInputStrip;
                        await PasteOrTypeUnicodeTextAsync(cleanReply, pasteDelayMs: 50, ct);
                        _ = await OcrRpaHelper.WaitForInputStripChangeAsync(
                            textVisRect, retryY, textEffScale, retryBefore,
                            leftFraction: inputLeftFraction, minDiffPixels: 10, maxWaitMs: 340 + slowPad, ct: ct);
                    }

                    if (autoSend)
                    {
                        if (CheckEscAborted(out escRes, sw)) return escRes;
                        preSendDbGen = AppServices.WeChat4Sync.CurrentMessageDbChangeGen;
                        sentWindowStartUtc = DateTimeOffset.UtcNow;
                        TriggerWeChatSendAction(session, "点击微信发送按钮");
                        if (!needWalVerify)
                        {
                            await Task.Delay(160 + slowPad, ct);
                        }
                        deliveredNotes.Add("文本已发送");
                    }
                    else
                    {
                        deliveredNotes.Add("文本已粘贴待确认");
                    }
                }

                // Step C: Voice (WeChat 4.x native green voice bubble via virtual cable, or file fallback)
                if (hasAudio && voiceAudioPath is not null)
                {
                    if (!autoSend)
                    {
                        deliveredNotes.Add("语音已就绪（仅粘贴模式未触发录音发送）");
                    }
                    else
                    {
                        if (CheckEscAborted(out escRes, sw)) return escRes;
                        var voiceRes = await SendVoiceInCurrentWindowAsync(
                            session.Hwnd, sessionRect, winScale,
                            session.InputX, session.InputY, session.SendX, session.SendY, session.HasSendButton,
                            voiceAudioPath, slowPad, ct);
                        if (voiceRes.Ok)
                        {
                            usedNativeVoice = voiceRes.UsedNativeBubble;
                            deliveredNotes.Add(voiceRes.UsedNativeBubble ? "原生语音条已发送" : "语音文件已发送");
                        }
                        else
                        {
                            AppServices.Logs.Warn("VOICE", $"会话「{cleanTarget}」语音发送失败：{voiceRes.Message}");
                            if (deliveredNotes.Count == 0) return Fail(voiceRes.Message, sw);
                            deliveredNotes.Add($"语音失败({voiceRes.Message})");
                        }
                    }
                }

                // Step D: Unified event-driven local DB/WAL confirmation gate (wakes immediately on FileSystemWatcher
                // message_*.db-wal write, retries Send ONCE if unsent text is still sitting in input box, and rejects
                // fake "sent" receipts if the message never persists into local chat history!).
                bool walConfirmed = false;
                string walNote = string.Empty;
                if (needWalVerify)
                {
                    int expectedMediaBaseType = 0;
                    if (string.IsNullOrWhiteSpace(cleanReply))
                    {
                        if (usedNativeVoice)
                        {
                            expectedMediaBaseType = 34; // Native WeChat voice bubble
                        }
                        else if (validFiles.Count > 0)
                        {
                            string ext = Path.GetExtension(validFiles[0]).ToLowerInvariant();
                            expectedMediaBaseType = ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp"
                                ? 3
                                : ext is ".mp4" or ".mov" or ".avi" or ".webm"
                                    ? 43
                                    : 49;
                        }
                        else if (hasAudio)
                        {
                            expectedMediaBaseType = -1; // Audio fallback file or voice
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(cleanReply) || expectedMediaBaseType != 0)
                    {
                        Func<Task<bool>>? tryResendIfStuckAsync = null;
                        if (!string.IsNullOrWhiteSpace(cleanReply))
                        {
                            tryResendIfStuckAsync = async () =>
                            {
                                if (session.Hwnd == nint.Zero || !Win32WindowHelper.IsWindow(session.Hwnd) || !Win32WindowHelper.IsWindowVisible(session.Hwnd))
                                {
                                    return false;
                                }
                                bool stillHasUnsent = IsWeChatInputNonEmpty(textVisRect, session, textEffScale);
                                if (!stillHasUnsent && prePasteCleanInputStrip is not null)
                                {
                                    byte[]? curStrip = OcrRpaHelper.TryCaptureInputStripBgra(textVisRect, session.InputY, textEffScale, leftFraction: inputLeftFraction);
                                    if (curStrip is not null &&
                                        OcrRpaHelper.CountDifferingPixels(prePasteCleanInputStrip, curStrip, threshold: 36, stopAt: 12) >= 12)
                                    {
                                        stillHasUnsent = true;
                                    }
                                }
                                if (!stillHasUnsent) return false;

                                AppServices.Logs.Warn("AUTO", $"首次发送后未检测到「{cleanTarget}」本地 DB 落库且输入框仍有未发文字，自动补点一次发送...");
                                _ = Win32WindowHelper.EnsureWindowTrulyActive(session.Hwnd);
                                await Task.Delay(50, ct);
                                TriggerWeChatSendAction(session, "未落库补点微信发送按钮");
                                return true;
                            };
                        }

                        var (okWal, _, detailWal) = await AppServices.WeChat4Sync.VerifyOutgoingMessageDeliveredAsync(
                            verifySessionKey!,
                            cleanReply,
                            expectedMediaBaseType,
                            sentWindowStartUtc,
                            watermark: preSendWatermark,
                            initialDbChangeGen: preSendDbGen,
                            tryResendIfStuckAsync: tryResendIfStuckAsync,
                            maxWaitMs: 5000 + slowPad * 4,
                            ct: ct);
                        walConfirmed = okWal;
                        if (!string.IsNullOrWhiteSpace(detailWal)) walNote = " " + detailWal;

                        if (!walConfirmed)
                        {
                            ClearRecentActiveSession();
                            sw.Stop();
                            AppServices.Logs.Warn("AUTO",
                                $"微信发送未通过本地聊天记录确权（目标=「{cleanTarget}」，耗时 {sw.ElapsedMilliseconds} ms）：{detailWal}");
                            return new AutoReplyAutomationResult
                            {
                                Success = false,
                                WasSent = false,
                                VerifiedWal = false,
                                UsedNativeVoiceBubble = usedNativeVoice,
                                Message = $"向「{cleanTarget}」发送未确权：{detailWal}",
                                ElapsedMs = sw.ElapsedMilliseconds,
                                Session = isGroup ? session : null
                            };
                        }
                    }
                }

                sw.Stop();
                string summary = deliveredNotes.Count > 0 ? string.Join("，", deliveredNotes) : (autoSend ? "已发送" : "已粘贴待确认");
                if (!autoSend)
                {
                    AppServices.Logs.Success("AUTO", $"微信内容已粘贴至「{cleanTarget}」（{summary}，耗时 {sw.ElapsedMilliseconds} ms）。");
                    return new AutoReplyAutomationResult
                    {
                        Success = true,
                        WasSent = false,
                        Message = $"已打开「{cleanTarget}」（{summary}）。",
                        ElapsedMs = sw.ElapsedMilliseconds,
                        Session = isGroup ? session : null
                    };
                }

                RecordRecentActiveSession(session, cleanTarget, isGroup, verifySessionKey);
                AppServices.Logs.Success("AUTO", $"微信发送完成：目标=「{cleanTarget}」，{summary}，耗时 {sw.ElapsedMilliseconds} ms，WAL={(walConfirmed ? "本地DB已确权" : "免确权")}。");
                return new AutoReplyAutomationResult
                {
                    Success = true,
                    WasSent = true,
                    VerifiedWal = walConfirmed,
                    UsedNativeVoiceBubble = usedNativeVoice,
                    Message = $"已向「{cleanTarget}」完成发送（{summary}）。{walNote}".Trim(),
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Session = isGroup ? session : null
                };
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                AppServices.Logs.Warn("AUTO", $"「{cleanTarget}」微信发送流程被取消（耗时 {sw.ElapsedMilliseconds} ms）。");
                return new AutoReplyAutomationResult
                {
                    Success = false,
                    WasCancelledByEsc = true,
                    Message = "微信发送操作已取消。",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                AppServices.Logs.Error("AUTO", $"「{cleanTarget}」微信界面自动操控异常：{ex.Message}");
                return Fail($"微信自动操作异常：{ex.Message}", sw);
            }
            finally
            {
                await clipScope.RestoreAsync(delayMs: 100);
            }
        }

        /// <summary>
        /// Opens a specific customer (private chat) or group chat directly inside the running desktop WeChat window.
        /// For private chats, prefers searching by unique WeChat alias (微信号) to avoid homonym/emoji collisions,
        /// then clicks the matching result in the "联系人" section; for groups, reuses the battle-tested group switcher.
        /// </summary>
        /// <summary>
        /// Pre-warms a personal WeChat conversation (group OR private) in the background while an upstream LLM
        /// is still generating its reply, recording the ready window coordinates in the RecentActiveSession cache
        /// so the upcoming SendMessageAsync executes with near-zero switching latency!
        /// </summary>
        public async Task<bool> PreWarmChatSessionAsync(
            string searchKey,
            string expectedDisplayName,
            bool isGroup,
            string? verifySessionKey = null,
            string? fallbackSearchKey = null,
            CancellationToken ct = default)
        {
            var cfg = AppServices.Settings.Current;
            string cleanKey = (searchKey ?? string.Empty).Trim();
            string cleanTitle = string.IsNullOrWhiteSpace(expectedDisplayName) ? cleanKey : expectedDisplayName.Trim();
            if (string.IsNullOrWhiteSpace(cleanTitle)) return false;

            if (IsTargetAlreadyReadyZeroCost(cleanTitle, isGroup, verifySessionKey))
            {
                return true;
            }

            if (isGroup)
            {
                var prep = await PrepareGroupChatAsync(cleanTitle, cfg, ct, verifySessionKey);
                if (prep.Success)
                {
                    RecordRecentActiveSession(prep, cleanTitle, isGroup: true, verifySessionKey);
                    return true;
                }
                return false;
            }

            int slowPad = cfg.RpaSlowStableMode ? 240 : 0;
            var (ok, _, hwnd, rawRect, scale, isStandalone) = await OpenPrivateChatCoreAsync(
                cleanKey, cleanTitle, fallbackSearchKey, slowPad, ct, verifySessionKey);
            if (!ok || hwnd == nint.Zero) return false;

            var (inX, inY, sX, sY, hasSend) = await LocateInputAndSendBoxAsync(hwnd, rawRect, scale, ct, isStandalone: isStandalone);
            var prepped = new PreparedGroupSession
            {
                Success = true,
                IsStandaloneWindow = isStandalone,
                GroupName = cleanTitle,
                DetectedHeader = cleanTitle,
                Hwnd = hwnd,
                WindowLeft = rawRect.Left,
                WindowTop = rawRect.Top,
                WindowWidth = rawRect.Width,
                WindowHeight = rawRect.Height,
                InputX = inX,
                InputY = inY,
                SendX = sX,
                SendY = sY,
                HasSendButton = hasSend
            };
            RecordRecentActiveSession(prepped, cleanTitle, isGroup: false, verifySessionKey);
            return true;
        }

        public async Task<(bool Success, string Message)> OpenChatSessionInWeChatAsync(
            string searchKey,
            string expectedDisplayName,
            bool isGroup,
            string? fallbackSearchKey = null,
            CancellationToken ct = default)
        {
            var cfg = AppServices.Settings.Current;
            string cleanKey = (searchKey ?? string.Empty).Trim();
            string cleanTitle = string.IsNullOrWhiteSpace(expectedDisplayName) ? cleanKey : expectedDisplayName.Trim();
            if (string.IsNullOrWhiteSpace(cleanKey))
            {
                return (false, "缺少可用于定位的微信号或名称。");
            }

            if (isGroup)
            {
                var prep = await PrepareGroupChatAsync(cleanTitle, cfg, ct);
                return (prep.Success, prep.Message);
            }

            int slowPad = cfg.RpaSlowStableMode ? 240 : 0;
            var (ok, msg, _, _, _, _) = await OpenPrivateChatCoreAsync(cleanKey, cleanTitle, fallbackSearchKey, slowPad, ct);
            return (ok, msg);
        }

        private async Task<(bool Success, string Message, nint Hwnd, Win32WindowHelper.RECT RawRect, double Scale, bool IsStandalone)> OpenPrivateChatCoreAsync(
            string cleanKey,
            string cleanTitle,
            string? fallbackSearchKey,
            int slowPad,
            CancellationToken ct,
            string? verifySessionKey = null)
        {
            var cfg = AppServices.Settings.Current;
            if (!AppServices.Ocr.RapidEngine.IsAvailable)
            {
                return (false, $"本地图文识别组件不可用：{AppServices.Ocr.RapidEngine.AvailabilityNote}", 0, default, 1.0, false);
            }

            using var overlayScope = OcrRpaHelper.RpaOverlayScope.FromSettings(cfg);
            using var clipScope = new OcrRpaHelper.ClipboardBackupScope(cfg.RpaRestoreClipboardAfterSend);

            try
            {
                // Step 0 (0.05ms Zero-OCR Standalone Pop-Out Fast-Path)
                var standalonePriv = await TryAcquireStandaloneChatWindowAsync(cleanTitle, isGroup: false, verifySessionKey, slowPad, ct);
                if (standalonePriv is not null)
                {
                    var sRect = new Win32WindowHelper.RECT
                    {
                        Left = standalonePriv.WindowLeft,
                        Top = standalonePriv.WindowTop,
                        Right = standalonePriv.WindowLeft + standalonePriv.WindowWidth,
                        Bottom = standalonePriv.WindowTop + standalonePriv.WindowHeight
                    };
                    uint sDpi = Win32WindowHelper.GetDpiForWindow(standalonePriv.Hwnd);
                    double sScale = sDpi > 0 ? sDpi / 96.0 : 1.0;
                    return (true, standalonePriv.Message, standalonePriv.Hwnd, sRect, sScale, true);
                }

                var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeChatWindowReadyAsync(slowPad, ct);
                if (!readyOk) return (false, readyErr, 0, default, 1.0, false);

                // UIA-First Fast-Path (~5ms, 0 OCR): Confirm right-pane header already matches private target
                var uiaVisRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: true);
                if (UiAutomationHelper.TryConfirmAlreadyInTargetChat(
                        hwnd, uiaVisRect, cleanTitle, isGroup: false, requireGroupHint: false, out string uiaPrivateHeader))
                {
                    AppServices.Logs.Success("AUTO", $"UIA 免 OCR 命中当前私聊「{uiaPrivateHeader}」（目标=「{cleanTitle}」）。");
                    return (true, $"微信已处于「{uiaPrivateHeader}」私聊窗口（UIA 快检）。", hwnd, rawRect, scale, false);
                }

                var topCapture = await CaptureTopBarRoiAsync(hwnd, rawRect, "跳转私聊顶部宽裕快检", ct);
                if (topCapture is null) return (false, "截取微信顶部栏失败，请确认微信窗口未最小化。", hwnd, rawRect, scale, false);

                var (alreadyOpen, topBar, detectedHeader, matchedTitleBounds) = await TryVerifyAlreadyInTargetFastPathAsync(
                    hwnd, rawRect, topCapture, cleanTitle, isGroup: false, requireGroupHint: false, slowPad, ct);

                if (alreadyOpen)
                {
                    ShowTopBarVerdict(
                        topBar, "跳转私聊顶部宽裕快检",
                        verdictText: $"✓ 已在私聊：{detectedHeader}",
                        tone: OcrVisualTone.Success,
                        matchedBounds: matchedTitleBounds,
                        matchedTag: "当前私聊");
                    return (true, $"微信已处于「{detectedHeader}」私聊窗口。", hwnd, rawRect, scale, false);
                }

                OcrVisualOverlay.AnnotateLastResult(
                    $"当前「{detectedHeader}」→ 切换私聊「{cleanTitle}」",
                    OcrVisualTone.Scan);

                int searchX, searchY, searchBottomY;
                (topBar, searchX, searchY, searchBottomY) = await EnsureCleanTopBarAndSearchBoxAsync(
                    hwnd, rawRect, scale, topBar, slowPad, ct);

                // Zero-Search Fast-Path: when SessionTable confirms this private contact is already in the top ~7 active
                // left-sidebar rows (with no colliding titles), scan the visible left list ONCE and click (or double-click
                // to auto-popout into the LRU standalone pool) directly!
                bool wantAutoPopout = cfg.RpaAutoPopoutActiveChats && cfg.RpaMaxPopoutWindows > 0;
                if (AppServices.WeChat4Sync.IsSessionInTopVisibleList(verifySessionKey, cleanTitle, isGroup: false, topN: 7))
                {
                    var (directOk, directHeader, poppedHwnd) = await TryLocateGroupInSessionListAsync(
                        hwnd, rawRect, cleanTitle, isGroup: false, verifyTitle: true, topBar.DividerX, slowPad, ct,
                        maxPasses: 1, minMatchScore: 0.84, tryAutoPopout: wantAutoPopout);
                    if (directOk)
                    {
                        if (poppedHwnd != nint.Zero)
                        {
                            var poppedSession = await BuildStandaloneSessionFromHwndAsync(
                                poppedHwnd, cleanTitle, directHeader, Win32WindowHelper.GetWindowClassName(poppedHwnd),
                                verifySessionKey, openedByUs: true, slowPad, ct);
                            if (poppedSession is not null)
                            {
                                var pRect = new Win32WindowHelper.RECT
                                {
                                    Left = poppedSession.WindowLeft,
                                    Top = poppedSession.WindowTop,
                                    Right = poppedSession.WindowLeft + poppedSession.WindowWidth,
                                    Bottom = poppedSession.WindowTop + poppedSession.WindowHeight
                                };
                                uint pDpi = Win32WindowHelper.GetDpiForWindow(poppedSession.Hwnd);
                                double pScale = pDpi > 0 ? pDpi / 96.0 : 1.0;
                                return (true, poppedSession.Message, poppedSession.Hwnd, pRect, pScale, true);
                            }
                        }

                        AppServices.Logs.Success("AUTO",
                            $"免搜索直达：目标好友「{cleanTitle}」位于最近活跃会话前排，已通过左侧列表直点切入「{directHeader}」。");
                        return (true, $"已在微信中打开「{directHeader}」。", hwnd, rawRect, scale, false);
                    }
                }

                var keysToTry = new List<string>(4);
                void AddUniqueKey(string? k)
                {
                    string v = (k ?? string.Empty).Trim();
                    if (!OcrTextMatcher.IsUnsearchableRawWeChatId(v) &&
                        !keysToTry.Any(x => x.Equals(v, StringComparison.OrdinalIgnoreCase)))
                    {
                        keysToTry.Add(v);
                    }
                }
                AddUniqueKey(cleanKey);
                AddUniqueKey(fallbackSearchKey);
                AddUniqueKey(cleanTitle);
                foreach (string fb in OcrTextMatcher.BuildSearchFallbackKeywords(cleanTitle))
                {
                    if (keysToTry.Count >= 4) break;
                    AddUniqueKey(fb);
                }

                string secondaryMatchKey = !string.IsNullOrWhiteSpace(fallbackSearchKey) &&
                                           !OcrTextMatcher.IsUnsearchableRawWeChatId(fallbackSearchKey)
                    ? fallbackSearchKey.Trim()
                    : cleanKey;

                if (keysToTry.Count == 0)
                {
                    return (false, $"目标联系人缺少可搜索的昵称或微信号（{cleanTitle}），已拒绝用原始 ID 搜索防误发。", hwnd, rawRect, scale, false);
                }

                bool firstRound = true;
                foreach (string query in keysToTry)
                {
                    if (Win32WindowHelper.IsEscapePressed()) return (false, "已按 ESC 取消跳转。", hwnd, rawRect, scale, false);

                    var leftDropRect = ComputeLeftDropdownScreenRect(hwnd, rawRect, topBar.DividerX);
                    bool searchAlreadyEmpty = firstRound && HasIdleSearchPlaceholder(topBar);
                    firstRound = false;

                    AppServices.Logs.Info("AUTO", $"正在微信中精准定位好友：搜索「{query}」（目标显示名=「{cleanTitle}」）");
                    Win32WindowHelper.LeftClickAt(searchX, searchY, hwnd, "点击微信搜索栏(跳转好友)", skipReactivate: true);
                    await Task.Delay(120 + slowPad, ct);

                    byte[]? beforeSearchBgra = Win32WindowHelper.CaptureScreenRectBgra(
                        leftDropRect.Left, leftDropRect.Top, leftDropRect.Width, leftDropRect.Height);

                    clipScope.MarkTouched();
                    await InputSearchKeywordAsync(query, ct, alreadyEmpty: searchAlreadyEmpty);

                    var (dropOcr, dropRect, matched) = await WaitForTargetInDropdownAsync(
                        hwnd, rawRect, query, cleanTitle, isGroup: false, searchBottomY, topBar.DividerX, slowPad, ct,
                        secondaryKey: secondaryMatchKey, beforeSearchLeftBgra: beforeSearchBgra);

                    if (dropOcr is null || matched is null)
                    {
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                        await Task.Delay(140 + slowPad, ct);
                        continue;
                    }

                    var (clickX, clickY) = OcrRpaHelper.ImageCenterToScreen(dropRect, dropOcr, matched.Bounds);
                    var (dropdownClosed, afterClickTop) = await ClickDropdownResultAndConfirmClosedAsync(
                        hwnd, rawRect, dropRect, clickX, clickY,
                        searchBottomY, topBar.DividerX, slowPad,
                        clickLabel: $"点击联系人「{cleanTitle}」",
                        confirmStageLabel: "确认进入私聊窗口",
                        enterLogContext: $"点击联系人(搜索键=「{query}」)",
                        ct: ct);

                    if (dropdownClosed)
                    {
                        if (afterClickTop is not null)
                        {
                            ShowTopBarVerdict(
                                afterClickTop, "已切入私聊窗口",
                                verdictText: $"✓ 已切换至私聊：{cleanTitle}",
                                tone: OcrVisualTone.Success);
                        }
                        AppServices.Logs.Success("AUTO", $"已在微信中点击搜索结果「{matched.Text}」并进入私聊「{cleanTitle}」（搜索键=「{query}」）。");
                        return (true, $"已在微信中打开「{cleanTitle}」。", hwnd, rawRect, scale, false);
                    }

                    AppServices.Logs.Warn("AUTO", $"点击联系人结果后搜索下拉框仍未关闭（搜索键=「{query}」），收起搜索框准备尝试下一搜索键...");
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await Task.Delay(180 + slowPad, ct);
                }

                // Fallback: newly-added / active private friends are right at the top of the left recent chat list!
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                await Task.Delay(150 + slowPad, ct);
                var (listOk, listHeader, listPoppedHwnd) = await TryLocateGroupInSessionListAsync(
                    hwnd, rawRect, cleanTitle, isGroup: false, verifyTitle: false, topBar.DividerX, slowPad, ct,
                    tryAutoPopout: wantAutoPopout);
                if (listOk)
                {
                    if (listPoppedHwnd != nint.Zero)
                    {
                        var poppedSession = await BuildStandaloneSessionFromHwndAsync(
                            listPoppedHwnd, cleanTitle, listHeader, Win32WindowHelper.GetWindowClassName(listPoppedHwnd),
                            verifySessionKey, openedByUs: true, slowPad, ct);
                        if (poppedSession is not null)
                        {
                            var pRect = new Win32WindowHelper.RECT
                            {
                                Left = poppedSession.WindowLeft,
                                Top = poppedSession.WindowTop,
                                Right = poppedSession.WindowLeft + poppedSession.WindowWidth,
                                Bottom = poppedSession.WindowTop + poppedSession.WindowHeight
                            };
                            uint pDpi = Win32WindowHelper.GetDpiForWindow(poppedSession.Hwnd);
                            double pScale = pDpi > 0 ? pDpi / 96.0 : 1.0;
                            return (true, poppedSession.Message, poppedSession.Hwnd, pRect, pScale, true);
                        }
                    }

                    AppServices.Logs.Success("AUTO", $"已通过左侧最近会话列表打开私聊「{cleanTitle}」。");
                    return (true, $"已在微信中打开「{cleanTitle}」。", hwnd, rawRect, scale, false);
                }

                return (false, $"未能在微信搜索下拉框中找到「{cleanTitle}」（搜索键：{string.Join(" / ", keysToTry)}），已中止发送防止误发。", hwnd, rawRect, scale, false);
            }
            catch (OperationCanceledException)
            {
                return (false, "已取消打开微信窗口。", 0, default, 1.0, false);
            }
            catch (Exception ex)
            {
                return (false, $"打开微信聊天窗口异常：{ex.Message}", 0, default, 1.0, false);
            }
        }

        /// <summary>
        /// Shared fast-path check for both group and private chats: if the right-pane header already matches
        /// <paramref name="targetTitle"/>, ensures any stale search text/dropdown is dismissed with a single ESC
        /// before returning <c>AlreadyInTarget = true</c>.
        /// </summary>
        private static async Task<(bool AlreadyInTarget, TopBarCaptureResult TopBar, string DetectedHeader, PixelRect? MatchedBounds)> TryVerifyAlreadyInTargetFastPathAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            TopBarCaptureResult initialTopBar,
            string targetTitle,
            bool isGroup,
            bool requireGroupHint,
            int slowPad,
            CancellationToken ct)
        {
            var topBar = initialTopBar;
            var (alreadyIn, detectedHeader, matchedBounds) = await VerifyOpenedChatTitleWithPrecisionZoomAsync(
                topBar, targetTitle, isGroup, requireGroupHint, ct);
            bool searchIdle = HasIdleSearchPlaceholder(topBar);

            if (alreadyIn && !searchIdle)
            {
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                await Task.Delay((isGroup ? 170 : 140) + slowPad, ct);
                var afterEsc = await CaptureTopBarRoiAsync(hwnd, rawRect, isGroup ? "收起搜索框后快检" : "收起搜索框后私聊快检", ct);
                if (afterEsc is not null)
                {
                    topBar = afterEsc;
                    (alreadyIn, detectedHeader, matchedBounds) = await VerifyOpenedChatTitleWithPrecisionZoomAsync(
                        topBar, targetTitle, isGroup, requireGroupHint, ct);
                    searchIdle = HasIdleSearchPlaceholder(topBar);
                    if (alreadyIn && !searchIdle)
                    {
                        var dropProbe = await CaptureLeftDropdownRoiAsync(hwnd, rawRect, topBar.DividerX, "确认下拉框已收起", ct);
                        bool stillOpen = dropProbe is not null &&
                                         IsSearchDropdownStillOpen(dropProbe.Value.Ocr, dropProbe.Value.CropRect, topBar.CropRect.Top + topBar.HeaderBottomY);
                        if (!stillOpen) searchIdle = true;
                    }
                }
            }

            return (alreadyIn && searchIdle, topBar, detectedHeader, matchedBounds);
        }

        /// <summary>
        /// Shared dropdown-click confirmation for both group and private search flows:
        /// snapshots dropdown pixels before clicking, waits dynamically for visual closure, and only falls back
        /// to top-bar OCR / dropdown OCR / Enter key if the dropdown did not close cleanly.
        /// </summary>
        private static async Task<(bool DropdownClosed, TopBarCaptureResult? AfterClickTop)> ClickDropdownResultAndConfirmClosedAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            Win32WindowHelper.RECT dropdownRect,
            int clickX,
            int clickY,
            int searchBottomScreenY,
            int detectedDividerX,
            int slowPad,
            string clickLabel,
            string confirmStageLabel,
            string enterLogContext,
            CancellationToken ct)
        {
            byte[]? beforeClickDropBgra = Win32WindowHelper.CaptureScreenRectBgra(
                dropdownRect.Left, dropdownRect.Top, dropdownRect.Width, dropdownRect.Height);

            var clickDiag = Win32WindowHelper.LeftClickAt(clickX, clickY, hwnd, clickLabel, skipReactivate: true);

            var (dropChangedAfterClick, _, _) = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                dropdownRect, beforeClickDropBgra,
                minDiffPixels: 90, maxWaitMs: 480 + slowPad, pollIntervalMs: 35, settleMs: 45, pixelStep: 2, ct: ct);
            if (Win32WindowHelper.IsEscapePressed()) return (false, null);

            bool dropdownClosed = dropChangedAfterClick;
            TopBarCaptureResult? afterClickTop = null;
            if (!dropdownClosed)
            {
                afterClickTop = await CaptureTopBarRoiAsync(hwnd, rawRect, confirmStageLabel, ct);
                dropdownClosed = afterClickTop is not null && HasIdleSearchPlaceholder(afterClickTop);
            }

            if (!dropdownClosed)
            {
                var dropCheck = await CaptureLeftDropdownRoiAsync(hwnd, rawRect, detectedDividerX, "检测下拉框关闭状态", ct);
                bool stillOpen = dropCheck is not null &&
                                 IsSearchDropdownStillOpen(dropCheck.Value.Ocr, dropCheck.Value.CropRect, searchBottomScreenY);
                if (stillOpen)
                {
                    AppServices.Logs.Info("AUTO",
                        $"{enterLogContext}点击后下拉框仍未关闭（命中窗口={clickDiag.HitWindowClass}），补发回车确认进入...");
                    byte[]? beforeEnterBgra = Win32WindowHelper.CaptureScreenRectBgra(
                        dropdownRect.Left, dropdownRect.Top, dropdownRect.Width, dropdownRect.Height);
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                    var (enterChanged, _, _) = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                        dropdownRect, beforeEnterBgra,
                        minDiffPixels: 90, maxWaitMs: 450 + slowPad, pollIntervalMs: 35, settleMs: 45, pixelStep: 2, ct: ct);

                    if (enterChanged)
                    {
                        dropdownClosed = true;
                    }
                    else
                    {
                        var afterEnterDrop = await CaptureLeftDropdownRoiAsync(hwnd, rawRect, detectedDividerX, "回车后确认下拉框关闭", ct);
                        dropdownClosed = afterEnterDrop is null ||
                                         !IsSearchDropdownStillOpen(afterEnterDrop.Value.Ocr, afterEnterDrop.Value.CropRect, searchBottomScreenY);
                    }
                }
                else
                {
                    dropdownClosed = true;
                }
            }

            return (dropdownClosed, afterClickTop);
        }

        private static bool IsWeChatInputNonEmpty(Win32WindowHelper.RECT visRect, PreparedGroupSession session, double effScale)
        {
            // UIA-First: if ValuePattern exposes non-empty text inside the composer Edit control, trust it immediately!
            if (UiAutomationHelper.TryReadInputBoxText(session.Hwnd, visRect, out string uiaInputText) &&
                !string.IsNullOrWhiteSpace(uiaInputText))
            {
                return true;
            }
            if (session.HasSendButton)
            {
                return OcrRpaHelper.IsWeChatSendButtonActiveGreen(session.SendX, session.SendY);
            }
            return OcrRpaHelper.HasVisibleInkInInputBox(
                visRect, session.InputY, effScale, leftFraction: session.IsStandaloneWindow ? 0.06 : 0.30);
        }

        private static void TriggerWeChatSendAction(PreparedGroupSession session, string label)
        {
            if (session.HasSendButton)
            {
                Win32WindowHelper.LeftClickAt(session.SendX, session.SendY, session.Hwnd, label, skipReactivate: true);
            }
            else
            {
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
            }
        }

        private static async Task PasteOrTypeUnicodeTextAsync(string text, int pasteDelayMs, CancellationToken ct)
        {
            if (Win32WindowHelper.SetClipboardUnicodeText(text))
            {
                await Task.Delay(pasteDelayMs, ct);
                Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
            }
            else
            {
                Win32WindowHelper.SendUnicodeText(text);
            }
        }

        private static async Task<(bool Ok, nint Hwnd, Win32WindowHelper.RECT Rect, double Scale, string Error)> EnsureWeChatWindowReadyAsync(
            int slowPad,
            CancellationToken ct)
        {
            var ensure = await AppServices.WeChatWindows.EnsurePersonalWeChatWindowReadyAsync(
                autoLaunchIfClosed: false,
                allowLoginPageSuccess: false,
                ct: ct);
            if (!ensure.Success || ensure.Window is null)
            {
                AppServices.Logs.Warn("AUTO", $"未能唤起微信主窗口：{ensure.Message}");
                return (false, 0, default, 1.0, $"未能唤起微信主窗口：{ensure.Message}");
            }

            nint hwnd = ensure.Window.Hwnd;
            string? uipiErr = Win32WindowHelper.GetPrivilegeMismatchDetail(hwnd);
            if (!string.IsNullOrWhiteSpace(uipiErr))
            {
                AppServices.Logs.Error("AUTO", uipiErr);
                return (false, 0, default, 1.0, uipiErr);
            }

            bool alreadyForeground = Win32WindowHelper.GetForegroundWindow() == hwnd;
            bool activated = alreadyForeground || Win32WindowHelper.EnsureWindowTrulyActive(hwnd);
            bool normalized = Win32WindowHelper.EnsureFixedOcrWindowLayout(
                hwnd,
                Win32WindowHelper.StandardOcrWeChatLogicalWidth,
                Win32WindowHelper.StandardOcrWeChatLogicalHeight);
            if (normalized)
            {
                activated = Win32WindowHelper.EnsureWindowTrulyActive(hwnd);
                await Task.Delay(180 + slowPad, ct);
            }
            else
            {
                await Task.Delay(alreadyForeground ? (45 + slowPad / 2) : (180 + slowPad), ct);
            }

            if (!Win32WindowHelper.GetWindowRect(hwnd, out var rawRect) || rawRect.Width < 300 || rawRect.Height < 250)
            {
                return (false, 0, default, 1.0, "无法获取有效的微信窗口坐标尺寸。");
            }
            if (rawRect.Width < 500 || rawRect.Height < 420 || rawRect.Height > rawRect.Width * 1.12)
            {
                return (false, 0, default, 1.0, $"微信当前窗口尺寸为 {rawRect.Width}x{rawRect.Height}（疑似处于扫码/确认登录界面），请确认微信已进入主界面后再试。");
            }

            uint dpi = Win32WindowHelper.GetDpiForWindow(hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            AppServices.Logs.Info("AUTO",
                $"微信主窗口已就绪：PID={ensure.Window.ProcessId}, 前台={(activated ? "是" : "否")}{(alreadyForeground ? "(已在前台)" : "")}{(normalized ? " · 已规整固定窗口" : "")}, 坐标=({rawRect.Left},{rawRect.Top}), 尺寸={rawRect.Width}x{rawRect.Height}, DPI={dpi}({scale:F2}x)");
            return (true, hwnd, rawRect, scale, string.Empty);
        }

        private static bool CheckEscAborted(out AutoReplyAutomationResult result, Stopwatch sw)
        {
            if (Win32WindowHelper.IsEscapePressed())
            {
                sw.Stop();
                AppServices.Logs.Warn("AUTO", "检测到用户按下 ESC 键，立即中止自动回复模拟操作。");
                result = new AutoReplyAutomationResult
                {
                    Success = false,
                    WasCancelledByEsc = true,
                    Message = "用户按下 ESC 紧急中止了自动回复操作。",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
                return true;
            }
            result = null!;
            return false;
        }

        private static AutoReplyAutomationResult Fail(string msg, Stopwatch sw)
        {
            sw.Stop();
            return new AutoReplyAutomationResult
            {
                Success = false,
                WasSent = false,
                Message = msg,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        private static PreparedGroupSession PrepareFail(string groupName, string msg, Stopwatch sw)
        {
            sw.Stop();
            return new PreparedGroupSession
            {
                Success = false,
                GroupName = groupName,
                Message = msg,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        private static PreparedGroupSession PrepareCancelled(string groupName, Stopwatch sw)
        {
            sw.Stop();
            AppServices.Logs.Warn("AUTO", $"检测到用户按下 ESC 键，中止预开群「{groupName}」。");
            return new PreparedGroupSession
            {
                Success = false,
                WasCancelledByEsc = true,
                GroupName = groupName,
                Message = "用户按下 ESC 紧急中止了自动回复操作。",
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
    }
}
