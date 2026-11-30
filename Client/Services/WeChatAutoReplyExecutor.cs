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
        /// <summary>
        /// Phase 1 (can run in parallel with LLM generation!):
        /// Ensures WeChat is foreground, checks already-in-group fast path, otherwise searches &amp; confirms dropdown
        /// &amp; clicks into the target group (up to 3 rounds), and locates the Send button + message input box.
        /// </summary>
        public async Task<PreparedGroupSession> PrepareGroupChatAsync(
            string groupName,
            AppSettingsData config,
            CancellationToken ct = default)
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

                // Step 1: Ensure WeChat window is visible & foreground
                var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeChatWindowReadyAsync(slowPad, ct);
                if (!readyOk)
                {
                    return PrepareFail(cleanGroup, readyErr, sw);
                }

                if (Win32WindowHelper.IsEscapePressed()) return PrepareCancelled(cleanGroup, sw);

                // Step 2: Generous upper-zone ROI OCR (~60ms, 17.5% height with pixel-detected horizontal/vertical
                // partition dividers so titles are NEVER clipped and message bubbles/chat list are logically excluded!)
                var topCapture = await CaptureTopBarRoiAsync(hwnd, rawRect, "顶部宽裕快检", ct);
                if (topCapture is null)
                {
                    return PrepareFail(cleanGroup, "截取微信顶部栏画面失败，请确认微信窗口未被最小化。", sw);
                }

                var topBar = topCapture;
                var (alreadyInGroup, detectedHeader, matchedTitleBounds) = await VerifyOpenedChatTitleWithPrecisionZoomAsync(
                    topBar, cleanGroup, isGroup: true, requireGroupHint: true, ct);
                bool searchBarIdle = HasIdleSearchPlaceholder(topBar);

                if (alreadyInGroup && !searchBarIdle)
                {
                    // Right header matches target group, but search box may have stale text/dropdown -> press ESC once & re-check
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await Task.Delay(180 + slowPad, ct);
                    var afterEsc = await CaptureTopBarRoiAsync(hwnd, rawRect, "收起搜索框后快检", ct);
                    if (afterEsc is not null)
                    {
                        topBar = afterEsc;
                        (alreadyInGroup, detectedHeader, matchedTitleBounds) = await VerifyOpenedChatTitleWithPrecisionZoomAsync(
                            topBar, cleanGroup, isGroup: true, requireGroupHint: true, ct);
                        searchBarIdle = HasIdleSearchPlaceholder(topBar);
                    }
                }

                if (alreadyInGroup && searchBarIdle)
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

                // Step 3: Search group -> confirm floating dropdown rendered -> click with up to 3 retry rounds
                // Round 1 uses exact group name; if group name has weird spaces/emojis/brackets, later rounds try
                // clean normalized/segment keywords (strict full-title verification still guards every match!).
                const int maxSwitchRounds = 3;
                var groupFallbackQueries = OcrTextMatcher.BuildSearchFallbackKeywords(cleanGroup);
                string lastHeaderSeen = detectedHeader;
                bool switchedOk = false;

                (int Dx, int Dy)[] clickOffsets =
                [
                    (0, 0),
                    (-22, 0),
                    (24, 2)
                ];

                for (int round = 1; round <= maxSwitchRounds; round++)
                {
                    if (Win32WindowHelper.IsEscapePressed()) return PrepareCancelled(cleanGroup, sw);

                    string roundQuery = round == 1
                        ? cleanGroup
                        : (round - 2 < groupFallbackQueries.Count ? groupFallbackQueries[round - 2] : cleanGroup);

                    rawRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: false);

                    Win32WindowHelper.LeftClickAt(searchX, searchY, hwnd, $"点击微信搜索栏(第{round}轮)");
                    await Task.Delay(220 + slowPad, ct);

                    if (Win32WindowHelper.IsEscapePressed()) return PrepareCancelled(cleanGroup, sw);

                    clipScope.MarkTouched();
                    if (!string.Equals(roundQuery, cleanGroup, StringComparison.Ordinal))
                    {
                        AppServices.Logs.Info("AUTO", $"第 {round} 轮使用去空格/符号关键词「{roundQuery}」检索群聊「{cleanGroup}」...");
                    }
                    await InputSearchKeywordAsync(roundQuery, ct);

                    var (dropdownOcr, dropdownRect, matchedGroup) = await WaitForTargetInDropdownAsync(
                        hwnd, rawRect, roundQuery, cleanGroup, isGroup: true, searchBottomScreenY, topBar.DividerX, slowPad, ct);

                    if (Win32WindowHelper.IsEscapePressed())
                    {
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                        return PrepareCancelled(cleanGroup, sw);
                    }

                    if (dropdownOcr is null || matchedGroup is null)
                    {
                        AppServices.Logs.Warn("AUTO", $"第 {round}/{maxSwitchRounds} 轮未在搜索下拉框中确认到群聊「{cleanGroup}」，关闭搜索框准备重试...");
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                        await Task.Delay(240 + slowPad, ct);
                        continue;
                    }

                    var (dx, dy) = clickOffsets[Math.Min(round - 1, clickOffsets.Length - 1)];
                    double targetImgX = matchedGroup.Bounds.X + matchedGroup.Bounds.Width * 0.5 + dx * scale;
                    double targetImgY = matchedGroup.Bounds.Y + matchedGroup.Bounds.Height * 0.5 + dy * scale;
                    var (grpClickX, grpClickY) = OcrRpaHelper.ImageToScreen(dropdownRect, dropdownOcr, targetImgX, targetImgY);

                    var clickDiag = Win32WindowHelper.LeftClickAt(
                        grpClickX,
                        grpClickY,
                        hwnd,
                        $"点击群聊搜索结果「{cleanGroup}」#{round}",
                        skipReactivate: true);

                    await Task.Delay(300 + slowPad, ct);
                    if (Win32WindowHelper.IsEscapePressed()) return PrepareCancelled(cleanGroup, sw);

                    var (verifyTop, titleOk, idleAfter, hdr, verifiedBounds) = await VerifyChatTitleWithSettleAndEscalationAsync(
                        hwnd, rawRect, cleanGroup, isGroup: true,
                        firstStageLabel: $"核对切群标题(第{round}轮)",
                        retryStageLabel: $"二次核对切群标题(第{round}轮)",
                        fullStageLabel: $"整窗全局核对群标题(第{round}轮)",
                        settleDelayMs: 220 + slowPad,
                        requireIdleBeforeSkipSettle: true,
                        ct);
                    detectedHeader = hdr;
                    if (!string.IsNullOrWhiteSpace(detectedHeader)) lastHeaderSeen = detectedHeader;

                    // If dropdown looks stuck open (search bar didn't return to idle placeholder), confirm via Left ROI & try Enter once
                    if (!idleAfter)
                    {
                        var dropCheck = await CaptureLeftDropdownRoiAsync(hwnd, rawRect, topBar.DividerX, $"检测下拉框状态(第{round}轮)", ct);
                        bool stillOpen = dropCheck is not null &&
                                         IsSearchDropdownStillOpen(dropCheck.Value.Ocr, dropCheck.Value.CropRect, searchBottomScreenY);
                        if (stillOpen)
                        {
                            AppServices.Logs.Warn("AUTO",
                                $"第 {round} 轮点击后下拉框仍未关闭（命中窗口={clickDiag.HitWindowClass}, 标题=「{detectedHeader}」），补发回车确认打开...");
                            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                            await Task.Delay(360 + slowPad, ct);

                            verifyTop = await CaptureTopBarRoiAsync(hwnd, rawRect, $"回车后核对标题(第{round}轮)", ct);
                            if (verifyTop is not null)
                            {
                                (titleOk, detectedHeader, verifiedBounds) = await VerifyOpenedChatTitleWithPrecisionZoomAsync(
                                    verifyTop, cleanGroup, isGroup: true, requireGroupHint: false, ct);
                                idleAfter = HasIdleSearchPlaceholder(verifyTop);
                                lastHeaderSeen = detectedHeader;
                            }
                        }
                        else
                        {
                            idleAfter = true;
                        }
                    }

                    if (idleAfter && titleOk)
                    {
                        if (verifyTop is not null)
                        {
                            ShowTopBarVerdict(
                                verifyTop, $"切群核验通过(第{round}轮)",
                                verdictText: $"✓ 群标题确认：{detectedHeader}",
                                tone: OcrVisualTone.Success,
                                matchedBounds: verifiedBounds,
                                matchedTag: "目标群");
                        }
                        switchedOk = true;
                        AppServices.Logs.Success("AUTO",
                            $"第 {round} 轮切群确认成功（目标=「{cleanGroup}」，当前聊天窗标题=「{detectedHeader}」）。");
                        break;
                    }

                    if (verifyTop is not null)
                    {
                        OcrVisualOverlay.AnnotateLastResult(
                            $"⚠ 期望群「{cleanGroup}」实际「{detectedHeader}」",
                            OcrVisualTone.Warning);
                    }
                    AppServices.Logs.Warn("AUTO",
                        $"第 {round}/{maxSwitchRounds} 轮点击后聊天窗标题仍为「{detectedHeader}」（目标「{cleanGroup}」），将自动重试...");
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await Task.Delay(240 + slowPad, ct);
                }

                if (!switchedOk)
                {
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await Task.Delay(240 + slowPad, ct);

                    // Fallback #2 (crucial for unnamed / WeCom external @im.chatroom groups):
                    // Scan the visible left chat session list pane directly!
                    var (listOk, listHeader) = await TryLocateGroupInSessionListAsync(
                        hwnd, rawRect, cleanGroup, isGroup: true, verifyTitle: true, topBar.DividerX, slowPad, ct);
                    if (listOk)
                    {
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
        /// Handles private chats &amp; groups, pre-opened session fast-path, mandatory final pre-send title gate
        /// (with full-window escalation), files/images (CF_HDROP), real OCR-verified @mentions, text paste &amp; send,
        /// WeChat 4.x native voice bubbles via virtual sound card (with automatic audio-file fallback),
        /// ESC abort, clipboard restoration, and WAL delivery confirmation.
        /// Used uniformly by Zhimei IM downlink, legacy bridge, auto-reply, and workbench UI via ImOutboundService.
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

                PreparedGroupSession? session = null;

                if (isGroup)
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

                        if (Win32WindowHelper.EnsureFixedOcrWindowLayout(
                                preparedSession.Hwnd,
                                Win32WindowHelper.StandardOcrWeChatLogicalWidth,
                                Win32WindowHelper.StandardOcrWeChatLogicalHeight))
                        {
                            await Task.Delay(180 + slowPad, ct);
                        }

                        if (Win32WindowHelper.GetWindowRect(preparedSession.Hwnd, out var curRect) &&
                            curRect.Width >= 300 && curRect.Height >= 250)
                        {
                            var topCheck = await CaptureTopBarRoiAsync(preparedSession.Hwnd, curRect, "发送前复核群标题", ct);
                            bool stillTarget = topCheck is not null &&
                                               (await VerifyOpenedChatTitleWithPrecisionZoomAsync(topCheck, cleanTarget, isGroup: true, requireGroupHint: false, ct)).Ok &&
                                               HasIdleSearchPlaceholder(topCheck);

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
                                    var (inX, inY, sX, sY, hasSend) = await LocateInputAndSendBoxAsync(preparedSession.Hwnd, curRect, scaleM, ct);
                                    session = new PreparedGroupSession
                                    {
                                        Success = true,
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
                        session = await PrepareGroupChatAsync(cleanTarget, config, ct);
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
                    var (openOk, openMsg) = await OpenChatSessionInWeChatAsync(
                        cleanKey, cleanTarget, isGroup: false, fallbackSearchKey: fallbackSearchKey, ct: ct);
                    if (!openOk) return Fail(openMsg, sw);

                    var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeChatWindowReadyAsync(slowPad, ct);
                    if (!readyOk) return Fail(readyErr, sw);

                    var (inX, inY, sX, sY, hasSend) = await LocateInputAndSendBoxAsync(hwnd, rawRect, scale, ct);
                    session = new PreparedGroupSession
                    {
                        Success = true,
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

                // MANDATORY FINAL PRE-SEND TITLE GATE:
                // Generous upper-zone check with pixel-detected horizontal/vertical dividers; if it ever fails or misses,
                // automatically escalates once to a FULL-WECHAT-WINDOW global OCR scan before deciding to abort!
                var finalHeaderCheck = await CaptureTopBarRoiAsync(session.Hwnd, sessionRect, "发送前最终标题复核", ct);
                if (finalHeaderCheck is not null && !HasIdleSearchPlaceholder(finalHeaderCheck))
                {
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await Task.Delay(140 + slowPad / 2, ct);
                    finalHeaderCheck = await CaptureTopBarRoiAsync(session.Hwnd, sessionRect, "收起搜索框后最终复核", ct);
                }

                if (finalHeaderCheck is null)
                {
                    finalHeaderCheck = await CaptureFullWeChatWindowRoiAsync(session.Hwnd, sessionRect, "整窗全局最终复核", ct);
                }

                if (finalHeaderCheck is null)
                {
                    return Fail($"发送前最终标题复核失败：无法截取微信顶部标题栏（目标=「{cleanTarget}」），已中止发送防误发。", sw);
                }

                var (finalTitleOk, finalDetectedHeader, finalTitleBounds) = await VerifyOpenedChatTitleWithPrecisionZoomAsync(
                    finalHeaderCheck, cleanTarget, isGroup, requireGroupHint: false, ct);

                if (!finalTitleOk && !finalHeaderCheck.IsFullWindow)
                {
                    var fullGate = await CaptureFullWeChatWindowRoiAsync(session.Hwnd, sessionRect, "整窗全局最终复核", ct);
                    if (fullGate is not null)
                    {
                        finalHeaderCheck = fullGate;
                        (finalTitleOk, finalDetectedHeader, finalTitleBounds) = await VerifyOpenedChatTitleWithPrecisionZoomAsync(
                            finalHeaderCheck, cleanTarget, isGroup, requireGroupHint: false, ct);
                    }
                }

                if (!finalTitleOk)
                {
                    ShowTopBarVerdict(
                        finalHeaderCheck,
                        finalHeaderCheck.IsFullWindow ? "整窗全局最终复核" : "发送前最终标题复核",
                        verdictText: $"✕ 拦截误发：实际「{finalDetectedHeader}」≠ 目标「{cleanTarget}」",
                        tone: OcrVisualTone.Error,
                        matchedBounds: finalTitleBounds,
                        matchedTag: "非目标会话",
                        matchedIsWarning: true,
                        holdMs: 3600);

                    string rawLinesDiag = string.Join(" | ", finalHeaderCheck.Ocr.Lines.Take(10)
                        .Select(l => $"{l.Text.Trim()}@({l.Bounds.X:F0},{l.Bounds.Y:F0})"));
                    AppServices.Logs.Error("AUTO",
                        $"发送前最终标题复核拦截误发！期望{(isGroup ? "群聊" : "私聊")}「{cleanTarget}」，实际当前打开「{finalDetectedHeader}」（divX={finalHeaderCheck.DividerX}, hdrY={finalHeaderCheck.HeaderBottomY}, 整窗={finalHeaderCheck.IsFullWindow}，识别项：{rawLinesDiag}）。");
                    return Fail(
                        $"发送前最终标题复核未通过：期望{(isGroup ? "群聊" : "私聊")}「{cleanTarget}」，实际当前聊天窗口为「{finalDetectedHeader}」，已安全拦截防止误发。",
                        sw);
                }

                ShowTopBarVerdict(
                    finalHeaderCheck,
                    finalHeaderCheck.IsFullWindow ? "整窗全局最终复核" : "发送前最终标题复核",
                    verdictText: $"✓ 标题锁死：{finalDetectedHeader}",
                    tone: OcrVisualTone.Success,
                    matchedBounds: finalTitleBounds,
                    matchedTag: isGroup ? "锁定群聊" : "锁定私聊",
                    holdMs: 1800);

                DateTimeOffset sentWindowStartUtc = DateTimeOffset.UtcNow;
                var deliveredNotes = new List<string>(4);
                bool usedNativeVoice = false;

                // Step A: Files / images / videos via CF_HDROP paste
                if (validFiles.Count > 0)
                {
                    foreach (string fp in validFiles)
                    {
                        Win32WindowHelper.LeftClickAt(session.InputX, session.InputY, session.Hwnd, "点击微信输入框(媒体)", skipReactivate: true);
                        await Task.Delay(120 + slowPad, ct);
                        if (CheckEscAborted(out escRes, sw)) return escRes;

                        clipScope.MarkTouched();
                        if (!Win32WindowHelper.SetClipboardFileDropList(fp))
                        {
                            return Fail($"将文件写入剪贴板失败：{fp}", sw);
                        }
                        await Task.Delay(60, ct);
                        Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                        await Task.Delay(420 + slowPad, ct);

                        if (autoSend)
                        {
                            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                            await Task.Delay(240 + slowPad, ct);
                            if (session.HasSendButton)
                            {
                                Win32WindowHelper.LeftClickAt(session.SendX, session.SendY, session.Hwnd, "点击微信发送(媒体)", skipReactivate: true);
                                await Task.Delay(180 + slowPad, ct);
                            }
                            deliveredNotes.Add("媒体已发送");
                        }
                        else
                        {
                            deliveredNotes.Add("媒体已粘贴待确认");
                        }
                    }
                }

                // Step B: Text (with optional real OCR-verified @mentions in group)
                if (!string.IsNullOrWhiteSpace(cleanReply))
                {
                    Win32WindowHelper.LeftClickAt(session.InputX, session.InputY, session.Hwnd, "点击微信消息输入框", skipReactivate: true);
                    await Task.Delay(130 + slowPad, ct);
                    if (CheckEscAborted(out escRes, sw)) return escRes;

                    if (isGroup && atDisplayNames is { Count: > 0 })
                    {
                        foreach (string rawAt in atDisplayNames)
                        {
                            string atName = (rawAt ?? string.Empty).Trim();
                            if (string.IsNullOrWhiteSpace(atName)) continue;
                            await OcrRpaHelper.TypeVerifiedAtMentionAsync(
                                session.Hwnd, sessionRect, session.InputX, session.InputY,
                                atName, slowPad, minLeftFraction: 0.28,
                                stageLabel: "群内 @ 候选弹窗识别", logTag: "BRIDGE-WX", ct);
                        }
                    }

                    clipScope.MarkTouched();
                    if (Win32WindowHelper.SetClipboardUnicodeText(cleanReply))
                    {
                        await Task.Delay(45, ct);
                        Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                    }
                    else
                    {
                        Win32WindowHelper.SendUnicodeText(cleanReply);
                    }
                    await Task.Delay(160 + slowPad, ct);

                    if (autoSend)
                    {
                        if (CheckEscAborted(out escRes, sw)) return escRes;
                        if (session.HasSendButton)
                        {
                            Win32WindowHelper.LeftClickAt(session.SendX, session.SendY, session.Hwnd, "点击微信发送按钮", skipReactivate: true);
                        }
                        else
                        {
                            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                        }
                        await Task.Delay(180 + slowPad, ct);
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

                // Step D: Post-send WAL verification (supports text AND standalone image/voice/video/file!)
                bool walConfirmed = false;
                string walNote = string.Empty;
                if (autoSend && verifyWal && !string.IsNullOrWhiteSpace(verifySessionKey))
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
                        var (okWal, detailWal) = await AppServices.WeChat4Sync.VerifyOutgoingMessageDeliveredAsync(
                            verifySessionKey, cleanReply, expectedMediaBaseType, sentWindowStartUtc, ct);
                        walConfirmed = okWal;
                        if (!string.IsNullOrWhiteSpace(detailWal)) walNote = " " + detailWal;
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

                AppServices.Logs.Success("AUTO", $"微信发送完成：目标=「{cleanTarget}」，{summary}，耗时 {sw.ElapsedMilliseconds} ms，WAL={(walConfirmed ? "已确权" : "已触发")}。");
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

            if (!AppServices.Ocr.RapidEngine.IsAvailable)
            {
                return (false, $"本地图文识别组件不可用：{AppServices.Ocr.RapidEngine.AvailabilityNote}");
            }

            int slowPad = cfg.RpaSlowStableMode ? 240 : 0;
            using var overlayScope = OcrRpaHelper.RpaOverlayScope.FromSettings(cfg);
            using var clipScope = new OcrRpaHelper.ClipboardBackupScope(cfg.RpaRestoreClipboardAfterSend);

            try
            {
                var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeChatWindowReadyAsync(slowPad, ct);
                if (!readyOk) return (false, readyErr);

                var topCapture = await CaptureTopBarRoiAsync(hwnd, rawRect, "跳转私聊顶部宽裕快检", ct);
                if (topCapture is null) return (false, "截取微信顶部栏失败，请确认微信窗口未最小化。");

                var topBar = topCapture;
                var (alreadyOpen, detectedHeader, matchedTitleBounds) = await VerifyOpenedChatTitleWithPrecisionZoomAsync(
                    topBar, cleanTitle, isGroup: false, requireGroupHint: false, ct);
                bool searchIdle = HasIdleSearchPlaceholder(topBar);
                if (alreadyOpen && searchIdle)
                {
                    ShowTopBarVerdict(
                        topBar, "跳转私聊顶部宽裕快检",
                        verdictText: $"✓ 已在私聊：{detectedHeader}",
                        tone: OcrVisualTone.Success,
                        matchedBounds: matchedTitleBounds,
                        matchedTag: "当前私聊");
                    return (true, $"微信已处于「{detectedHeader}」私聊窗口。");
                }

                OcrVisualOverlay.AnnotateLastResult(
                    $"当前「{detectedHeader}」→ 切换私聊「{cleanTitle}」",
                    OcrVisualTone.Scan);

                int searchX, searchY, searchBottomY;
                (topBar, searchX, searchY, searchBottomY) = await EnsureCleanTopBarAndSearchBoxAsync(
                    hwnd, rawRect, scale, topBar, slowPad, ct);

                // Never search raw wxid_ / @chatroom IDs in WeChat search box; try primary key (unique name or homonym alias),
                // secondary key (alias or name), and at most one clean space/emoji-normalized fallback keyword!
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
                    return (false, $"目标联系人缺少可搜索的昵称或微信号（{cleanTitle}），已拒绝用原始 ID 搜索防误发。");
                }

                string lastHeaderSeen = detectedHeader;
                foreach (string query in keysToTry)
                {
                    if (Win32WindowHelper.IsEscapePressed()) return (false, "已按 ESC 取消跳转。");

                    AppServices.Logs.Info("AUTO", $"正在微信中精准定位好友：搜索「{query}」（目标显示名=「{cleanTitle}」）");
                    Win32WindowHelper.LeftClickAt(searchX, searchY, hwnd, "点击微信搜索栏(跳转好友)");
                    await Task.Delay(220 + slowPad, ct);

                    clipScope.MarkTouched();
                    await InputSearchKeywordAsync(query, ct);

                    var (dropOcr, dropRect, matched) = await WaitForTargetInDropdownAsync(
                        hwnd, rawRect, query, cleanTitle, isGroup: false, searchBottomY, topBar.DividerX, slowPad, ct, secondaryKey: secondaryMatchKey);

                    if (dropOcr is null || matched is null)
                    {
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                        await Task.Delay(200 + slowPad, ct);
                        continue;
                    }

                    var (clickX, clickY) = OcrRpaHelper.ImageCenterToScreen(dropRect, dropOcr, matched.Bounds);
                    Win32WindowHelper.LeftClickAt(clickX, clickY, hwnd, $"点击联系人「{cleanTitle}」", skipReactivate: true);
                    await Task.Delay(350 + slowPad, ct);

                    // STRICT title verification: NEVER trust HasIdleSearchPlaceholder alone
                    var (verify, okTitle, _, header, hdrBounds) = await VerifyChatTitleWithSettleAndEscalationAsync(
                        hwnd, rawRect, cleanTitle, isGroup: false,
                        firstStageLabel: "核验打开好友窗口",
                        retryStageLabel: "二次核验好友标题",
                        fullStageLabel: "整窗全局核验好友标题",
                        settleDelayMs: 260 + slowPad,
                        requireIdleBeforeSkipSettle: false,
                        ct);
                    if (!string.IsNullOrWhiteSpace(header)) lastHeaderSeen = header;

                    if (okTitle && verify is not null)
                    {
                        ShowTopBarVerdict(
                            verify, verify.IsFullWindow ? "整窗全局核验好友标题" : "核验打开好友窗口",
                            verdictText: $"✓ 标题核验通过：{header}",
                            tone: OcrVisualTone.Success,
                            matchedBounds: hdrBounds,
                            matchedTag: "目标私聊");
                        AppServices.Logs.Success("AUTO", $"已在微信中打开私聊「{cleanTitle}」（搜索键=「{query}」，窗口标题=「{header}」）。");
                        return (true, $"已在微信中打开「{header}」。");
                    }

                    if (verify is not null)
                    {
                        string diagLines = string.Join(" | ", verify.Ocr.Lines.Take(8)
                            .Select(l => $"{l.Text.Trim()}@({l.Bounds.X:F0},{l.Bounds.Y:F0})"));
                        OcrVisualOverlay.AnnotateLastResult($"⚠ 期望「{cleanTitle}」，实际「{header}」", OcrVisualTone.Warning);
                        AppServices.Logs.Warn("AUTO",
                            $"点击搜索结果后窗口标题核验未通过：期望私聊「{cleanTitle}」，实际顶部=「{header}」(divX={verify.DividerX}, hdrY={verify.HeaderBottomY}，OCR={diagLines})，尝试 Enter 兜底并复核...");
                    }

                    // Enter fallback ONLY if dropdown is still open, followed by MANDATORY title re-verification!
                    if (verify is null || !HasIdleSearchPlaceholder(verify))
                    {
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                        await Task.Delay(360 + slowPad, ct);
                        var verifyAfterEnter = await CaptureTopBarRoiAsync(hwnd, rawRect, "Enter后核验好友标题", ct);
                        if (verifyAfterEnter is not null)
                        {
                            var (okTitle2, header2, hdrBounds2) = await VerifyOpenedChatTitleWithPrecisionZoomAsync(
                                verifyAfterEnter, cleanTitle, isGroup: false, requireGroupHint: false, ct);
                            if (!string.IsNullOrWhiteSpace(header2)) lastHeaderSeen = header2;
                            if (okTitle2)
                            {
                                ShowTopBarVerdict(
                                    verifyAfterEnter, "Enter后核验好友标题",
                                    verdictText: $"✓ 标题核验通过：{header2}",
                                    tone: OcrVisualTone.Success,
                                    matchedBounds: hdrBounds2,
                                    matchedTag: "目标私聊");
                                AppServices.Logs.Success("AUTO", $"已通过 Enter 打开私聊「{cleanTitle}」（窗口标题=「{header2}」）。");
                                return (true, $"已在微信中打开「{header2}」。");
                            }
                            AppServices.Logs.Warn("AUTO", $"Enter 兜底后标题仍不匹配：期望私聊「{cleanTitle}」，实际=「{header2}」，绝不误发。");
                        }
                    }

                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await Task.Delay(180 + slowPad, ct);
                }

                // Fallback: newly-added / active private friends are right at the top of the left recent chat list!
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                await Task.Delay(180 + slowPad, ct);
                var (listOk, listHeader) = await TryLocateGroupInSessionListAsync(
                    hwnd, rawRect, cleanTitle, isGroup: false, verifyTitle: true, topBar.DividerX, slowPad, ct);
                if (listOk)
                {
                    AppServices.Logs.Success("AUTO", $"已通过左侧最近会话列表打开私聊「{cleanTitle}」（窗口标题=「{listHeader}」）。");
                    return (true, $"已在微信中打开「{listHeader}」。");
                }
                if (!string.IsNullOrWhiteSpace(listHeader)) lastHeaderSeen = listHeader;

                return (false, $"未能核验打开「{cleanTitle}」私聊窗口（当前顶部识别=「{lastHeaderSeen}」，已阻止向当前其他会话/群聊误发）。");
            }
            catch (OperationCanceledException)
            {
                return (false, "已取消打开微信窗口。");
            }
            catch (Exception ex)
            {
                return (false, $"打开微信聊天窗口异常：{ex.Message}");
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
