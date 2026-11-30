using System.Diagnostics;
using System.Text.RegularExpressions;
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
    /// by DeliverPreparedReplyAsync for near-instant paste &amp; send.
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
    /// High-speed, high-stability visual OCR + Win32 hardware-input automation executor for WeChat PC (4.x &amp; 3.x):
    /// 1. Uses cropped ROI desktop BitBlt (SRCCOPY | CAPTUREBLT) — 3x~6x faster than full-window OCR while capturing
    ///    floating Qt search dropdown popups that PrintWindow cannot see
    /// 2. Already-in-target-group fast path: inspects ONLY the top bar strip (~100ms); if WeChat is already open on
    ///    the target group with no stale dropdown, skips searching completely and sends directly!
    /// 3. Two-phase Prepare + Deliver API: allows opening &amp; switching to the target group IN PARALLEL while LLM
    ///    generation is still running, then verifies title (~100ms) and pastes/sends immediately upon AI completion
    /// 4. Pre-click confirmation + 3-round adaptive retry (skipReactivate click + header check + Enter fallback)
    /// Pressing ESC at any step aborts immediately.
    /// </summary>
    public sealed partial class WeChatAutoReplyExecutor
    {
        private static readonly string[] GroupDropdownHeaders =
        [
            "群聊", "企业微信群", "企业联系人群聊", "外部群"
        ];

        private static readonly string[] NonGroupDropdownHeaders =
        [
            "搜索网络结果", "聊天记录", "联系人", "企业微信联系人", "公众号", "服务号", "视频号",
            "功能", "文章", "搜一搜", "小程序", "最常使用", "朋友圈"
        ];

        private static readonly string[] DropdownPresenceMarkers =
        [
            "群聊", "企业微信群", "企业联系人群聊", "外部群", "企业微信",
            "搜索网络结果", "聊天记录", "联系人", "最常使用", "搜一搜", "功能"
        ];

        private sealed record MatchedDropdownLine(
            string Text,
            PixelRect Bounds,
            double Score,
            bool ConfirmedDropdownVisible,
            bool InsideGroupSection);

        private sealed record TopBarCaptureResult(
            OcrRecognitionResult Ocr,
            Win32WindowHelper.RECT CropRect,
            int DividerX,
            int HeaderBottomY,
            bool IsFullWindow = false);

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
            bool prevOverlayEnabled = ClickVisualOverlay.IsEnabled;
            bool prevOcrOverlayEnabled = OcrVisualOverlay.IsEnabled;
            ClickVisualOverlay.IsEnabled = config.RpaShowClickOverlay;
            OcrVisualOverlay.IsEnabled = config.RpaShowOcrOverlay;
            string? savedSearchClipboard = config.RpaRestoreClipboardAfterSend
                ? Win32WindowHelper.TryGetClipboardUnicodeText()
                : null;
            bool touchedClipboard = false;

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
                var (alreadyInGroup, detectedHeader, matchedTitleBounds) = VerifyOpenedChatTitle(
                    topBar, cleanGroup, isGroup: true, requireGroupHint: true);
                bool searchBarIdle = HasIdleSearchPlaceholder(topBar.Ocr, topBar.DividerX);

                if (alreadyInGroup && !searchBarIdle)
                {
                    // Right header matches target group, but search box may have stale text/dropdown -> press ESC once & re-check
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await Task.Delay(180 + slowPad, ct);
                    var afterEsc = await CaptureTopBarRoiAsync(hwnd, rawRect, "收起搜索框后快检", ct);
                    if (afterEsc is not null)
                    {
                        topBar = afterEsc;
                        (alreadyInGroup, detectedHeader, matchedTitleBounds) = VerifyOpenedChatTitle(
                            topBar, cleanGroup, isGroup: true, requireGroupHint: true);
                        searchBarIdle = HasIdleSearchPlaceholder(topBar.Ocr, topBar.DividerX);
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
                    // FAST PATH: already in target group with clean UI -> zero search clicks needed!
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

                // Ensure we are on the main「聊天」tab before searching (17.5% top capture already sees「通讯录管理」/「全部收藏」!)
                topBar = await EnsureOnMainChatTabIfNeededAsync(hwnd, rawRect, scale, topBar, slowPad, ct);
                searchBarIdle = HasIdleSearchPlaceholder(topBar.Ocr, topBar.DividerX);

                // If search bar had stale content from an earlier search (or WeChat was on a tab without search bar),
                // dismiss with ESC, switch to Chat tab if needed, and escalate to full-window global OCR if still missing「搜索」.
                if (!searchBarIdle)
                {
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await Task.Delay(170 + slowPad, ct);
                    var cleanTop = await CaptureTopBarRoiAsync(hwnd, rawRect, "清理搜索栏后重定位", ct);
                    if (cleanTop is not null)
                    {
                        topBar = cleanTop;
                        if (!HasIdleSearchPlaceholder(topBar.Ocr, topBar.DividerX))
                        {
                            topBar = await ForceSwitchToMainChatTabAsync(
                                hwnd, rawRect, scale, topBar, slowPad, ct);
                        }
                        if (!HasIdleSearchPlaceholder(topBar.Ocr, topBar.DividerX))
                        {
                            var fullProbe = await CaptureFullWeChatWindowRoiAsync(hwnd, rawRect, "整窗全局定位搜索栏", ct);
                            if (fullProbe is not null) topBar = fullProbe;
                        }
                    }
                }

                var (searchX, searchY, searchBottomScreenY) = LocateSearchBarInTopBar(topBar.Ocr, topBar.CropRect, rawRect, scale, topBar.DividerX, topBar.HeaderBottomY);

                // Step 3: Search group -> confirm floating dropdown rendered -> click with up to 3 retry rounds
                const int maxSwitchRounds = 3;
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

                    if (Win32WindowHelper.GetWindowRect(hwnd, out var latestRect) && latestRect.Width >= 300 && latestRect.Height >= 250)
                    {
                        rawRect = latestRect;
                    }

                    Win32WindowHelper.LeftClickAt(searchX, searchY, hwnd, $"点击微信搜索栏(第{round}轮)");
                    await Task.Delay(220 + slowPad, ct);

                    if (Win32WindowHelper.IsEscapePressed()) return PrepareCancelled(cleanGroup, sw);

                    touchedClipboard = true;
                    await InputSearchKeywordAsync(cleanGroup, ct);

                    // Poll cropped left dropdown ROI until dropdown ACTUALLY rendered & matched target group
                    var (dropdownOcr, dropdownRect, matchedGroup) = await WaitForGroupInDropdownAsync(
                        hwnd, rawRect, cleanGroup, searchBottomScreenY, slowPad, ct);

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
                    var (grpClickX, grpClickY) = ImageToScreen(dropdownRect, dropdownOcr, targetImgX, targetImgY);

                    var clickDiag = Win32WindowHelper.LeftClickAt(
                        grpClickX,
                        grpClickY,
                        hwnd,
                        $"点击群聊搜索结果「{cleanGroup}」#{round}",
                        skipReactivate: true);

                    await Task.Delay(300 + slowPad, ct);
                    if (Win32WindowHelper.IsEscapePressed()) return PrepareCancelled(cleanGroup, sw);

                    // Fast generous top-zone verification (~60ms)
                    var verifyTop = await CaptureTopBarRoiAsync(hwnd, rawRect, $"核对切群标题(第{round}轮)", ct);
                    bool titleOk = false;
                    bool idleAfter = false;
                    PixelRect? verifiedBounds = null;
                    if (verifyTop is not null)
                    {
                        (titleOk, detectedHeader, verifiedBounds) = VerifyOpenedChatTitle(verifyTop, cleanGroup, isGroup: true);
                        idleAfter = HasIdleSearchPlaceholder(verifyTop.Ocr, verifyTop.DividerX);
                        lastHeaderSeen = detectedHeader;
                    }

                    // If WeChat UI was still transitioning, give it one brief extra settle before deciding to fallback
                    if (!(titleOk && idleAfter))
                    {
                        await Task.Delay(220 + slowPad, ct);
                        verifyTop = await CaptureTopBarRoiAsync(hwnd, rawRect, $"二次核对切群标题(第{round}轮)", ct);
                        if (verifyTop is not null)
                        {
                            (titleOk, detectedHeader, verifiedBounds) = VerifyOpenedChatTitle(verifyTop, cleanGroup, isGroup: true);
                            idleAfter = HasIdleSearchPlaceholder(verifyTop.Ocr, verifyTop.DividerX);
                            lastHeaderSeen = detectedHeader;
                        }
                        // Escalate once to full-window global OCR if top strip failed to read any title text at all
                        if (!titleOk && (verifyTop is null || detectedHeader.Contains("未识别", StringComparison.Ordinal)))
                        {
                            var fullVerify = await CaptureFullWeChatWindowRoiAsync(hwnd, rawRect, $"整窗全局核对群标题(第{round}轮)", ct);
                            if (fullVerify is not null)
                            {
                                verifyTop = fullVerify;
                                (titleOk, detectedHeader, verifiedBounds) = VerifyOpenedChatTitle(verifyTop, cleanGroup, isGroup: true);
                                idleAfter = HasIdleSearchPlaceholder(verifyTop.Ocr, verifyTop.DividerX);
                                lastHeaderSeen = detectedHeader;
                            }
                        }
                    }

                    // If dropdown looks stuck open (search bar didn't return to idle placeholder), confirm via Left ROI & try Enter once
                    if (!idleAfter)
                    {
                        var dropCheck = await CaptureLeftDropdownRoiAsync(hwnd, rawRect, $"检测下拉框状态(第{round}轮)", ct);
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
                                (titleOk, detectedHeader, verifiedBounds) = VerifyOpenedChatTitle(verifyTop, cleanGroup, isGroup: true);
                                idleAfter = HasIdleSearchPlaceholder(verifyTop.Ocr, verifyTop.DividerX);
                                lastHeaderSeen = detectedHeader;
                            }
                        }
                        else
                        {
                            // Dropdown actually closed even if placeholder wasn't detected (e.g. narrow window)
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

                    // Fallback #2 (crucial for unnamed / WeCom external @im.chatroom groups that don't show up cleanly in keyword search):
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
            finally
            {
                ClickVisualOverlay.IsEnabled = prevOverlayEnabled;
                OcrVisualOverlay.IsEnabled = prevOcrOverlayEnabled;
                if (touchedClipboard && config.RpaRestoreClipboardAfterSend && savedSearchClipboard is not null)
                {
                    try
                    {
                        _ = Win32WindowHelper.SetClipboardUnicodeText(savedSearchClipboard);
                    }
                    catch { }
                }
            }
        }

        /// <summary>
        /// Single canonical outbound OCR+RPA delivery pipeline for personal WeChat (4.x &amp; 3.x).
        /// Handles private chats &amp; groups, pre-opened session fast-path, draft guard, files/images (CF_HDROP),
        /// real OCR-verified @mentions, text paste &amp; send, WeChat 4.x native voice bubbles via virtual sound card
        /// (with automatic audio-file fallback), ESC abort, clipboard restoration, and WAL delivery confirmation.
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
            bool prevOverlayEnabled = ClickVisualOverlay.IsEnabled;
            bool prevOcrOverlayEnabled = OcrVisualOverlay.IsEnabled;
            ClickVisualOverlay.IsEnabled = config.RpaShowClickOverlay;
            OcrVisualOverlay.IsEnabled = config.RpaShowOcrOverlay;
            string? savedClipboardText = config.RpaRestoreClipboardAfterSend
                ? Win32WindowHelper.TryGetClipboardUnicodeText()
                : null;
            bool touchedClipboard = false;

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
                                               VerifyOpenedChatTitle(topCheck, cleanTarget, isGroup: true).Ok &&
                                               HasIdleSearchPlaceholder(topCheck.Ocr, topCheck.DividerX);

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
                    var (openOk, openMsg) = await OpenChatSessionInWeChatAsync(cleanKey, cleanTarget, isGroup: false, ct);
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
                if (finalHeaderCheck is not null && !HasIdleSearchPlaceholder(finalHeaderCheck.Ocr, finalHeaderCheck.DividerX))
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

                var (finalTitleOk, finalDetectedHeader, finalTitleBounds) = VerifyOpenedChatTitle(
                    finalHeaderCheck, cleanTarget, isGroup);

                if (!finalTitleOk && !finalHeaderCheck.IsFullWindow)
                {
                    // Auto-escalate to FULL-WECHAT-WINDOW global OCR to eliminate any ROI edge-case before aborting!
                    var fullGate = await CaptureFullWeChatWindowRoiAsync(session.Hwnd, sessionRect, "整窗全局最终复核", ct);
                    if (fullGate is not null)
                    {
                        finalHeaderCheck = fullGate;
                        (finalTitleOk, finalDetectedHeader, finalTitleBounds) = VerifyOpenedChatTitle(
                            finalHeaderCheck, cleanTarget, isGroup);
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

                        touchedClipboard = true;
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
                            await TypeVerifiedAtMentionAsync(session.Hwnd, sessionRect, session.InputX, session.InputY, atName, slowPad, ct);
                        }
                    }

                    touchedClipboard = true;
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
                ClickVisualOverlay.IsEnabled = prevOverlayEnabled;
                OcrVisualOverlay.IsEnabled = prevOcrOverlayEnabled;
                if (touchedClipboard && config.RpaRestoreClipboardAfterSend && savedClipboardText is not null)
                {
                    try
                    {
                        await Task.Delay(100, CancellationToken.None);
                        _ = Win32WindowHelper.SetClipboardUnicodeText(savedClipboardText);
                    }
                    catch { }
                }
            }
        }

        /// <summary>
        /// Sends an audio clip inside the currently opened WeChat 4.x conversation window:
        /// 1. Checks virtual sound card availability (CABLE Input / VB-Audio / user-selected device)
        /// 2. Pre-decodes &amp; pads/chunks PCM (&gt;=1.35s, &lt;=54s per chunk)
        /// 3. For each chunk: clicks the circular voice icon left of「发送」, verifies the green「↑」record-send circle
        ///    via fast BGRA pixel detection, streams 1:1 PCM into the virtual sound card, then clicks the green「↑」circle!
        /// 4. If virtual sound card is disabled/absent or voice icon cannot activate, transparently falls back to file paste.
        /// </summary>
        private async Task<(bool Ok, bool UsedNativeBubble, string Message)> SendVoiceInCurrentWindowAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            int inputX,
            int inputY,
            int sendX,
            int sendY,
            bool hasSendBtn,
            string audioFilePath,
            int slowPad,
            CancellationToken ct)
        {
            var audioCfg = AppServices.Settings.Current;
            var virtualDev = audioCfg.PreferNativeWeChatVoiceBubble
                ? AppServices.VirtualAudio.ResolveTargetDevice(audioCfg.VirtualAudioDeviceName)
                : null;

            if (virtualDev is not null)
            {
                var (prepOk, chunks, prepErr) = await AppServices.VirtualAudio.PrepareAudioChunksForWeChatAsync(audioFilePath, 54.0, ct);
                if (!prepOk || chunks.Count == 0)
                {
                    AppServices.Logs.Warn("VOICE", $"音频预处理失败，降级为文件发送：{prepErr}");
                }
                else
                {
                    // Switch system default microphone to paired virtual mic (CABLE Output) right before clicking WeChat's voice button,
                    // and GUARANTEE restoring the user's original microphone immediately when done or aborted!
                    using var micScope = audioCfg.AutoSwitchDefaultMicOnVoiceSend
                        ? AppServices.VirtualAudio.BeginTemporaryDefaultCaptureScope(virtualDev.Name)
                        : null;
                    if (micScope is { Switched: true })
                    {
                        await Task.Delay(180, ct);
                    }

                    int sentChunks = 0;
                    for (int ci = 0; ci < chunks.Count; ci++)
                    {
                        var chunk = chunks[ci];
                        if (Win32WindowHelper.IsEscapePressed() || ct.IsCancellationRequested)
                        {
                            return (false, false, "用户按下 ESC 中止了语音发送。");
                        }

                        if (Win32WindowHelper.GetWindowRect(hwnd, out var latestRect) && latestRect.Width >= 300 && latestRect.Height >= 250)
                        {
                            rawRect = latestRect;
                        }
                        var visRect = Win32WindowHelper.GetVisibleWindowRect(hwnd, out var vr) ? vr : rawRect;

                        // When the text box is empty (standalone voice from UI or WS), WeChat 4.x renders「发送」as faint gray
                        // which OCR often skips (hasSendBtn=false). Measured WeChat 4.x geometry:「发送」center is ~45*scale
                        // from visible right edge and ~33*scale from visible bottom edge;「( )))」voice button is ~51*scale left of it!
                        int anchorSendX = hasSendBtn ? sendX : visRect.Right - (int)Math.Round(45 * scale);
                        int anchorSendY = hasSendBtn ? sendY : visRect.Bottom - (int)Math.Round(33 * scale);

                        AppServices.Logs.Info("VOICE",
                            $"尝试开启微信 4.x 原生语音条（设备=「{virtualDev.Name}」，发送锚点=({anchorSendX},{anchorSendY})，OCR识别发送={(hasSendBtn ? "是" : "几何兜底")}）");

                        // Click the circular voice wave icon directly left of WeChat 4.x's「发送」button and confirm green「↑」appeared
                        var (recActive, greenX, greenY, cancelX, cancelY) = await TryActivateWeChatVoiceRecorderAsync(
                            hwnd, visRect, scale, anchorSendX, anchorSendY, slowPad, ct);

                        if (!recActive)
                        {
                            if (sentChunks > 0)
                            {
                                return (true, true, $"已发送 {sentChunks}/{chunks.Count} 段原生语音。");
                            }
                            AppServices.Logs.Warn("VOICE", "未检测到微信 4.x 底部录音绿色发送按钮（可能为旧版微信或输入框非空），自动降级为音频文件发送。");
                            break;
                        }

                        AppServices.Logs.Info("VOICE",
                            $"微信录音已就绪（绿钮=({greenX},{greenY})），正通过「{virtualDev.Name}」灌流第 {ci + 1}/{chunks.Count} 段语音（{chunk.DurationSeconds:F1} 秒）...");

                        var (streamOk, streamErr) = await AppServices.VirtualAudio.StreamChunkToDeviceAsync(virtualDev.DeviceId, chunk, ct);
                        if (!streamOk)
                        {
                            // Safely cancel recording via × button (or ESC) so partial noise is never sent
                            if (cancelX > 0 && cancelY > 0)
                            {
                                Win32WindowHelper.LeftClickAt(cancelX, cancelY, hwnd, "取消微信语音录制", skipReactivate: true);
                            }
                            else
                            {
                                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                            }
                            return (false, false, $"虚拟声卡灌流中止：{streamErr}");
                        }

                        await Task.Delay(120 + slowPad / 2, ct);
                        Win32WindowHelper.LeftClickAt(greenX, greenY, hwnd, "点击微信绿色发送语音按钮", skipReactivate: true);
                        sentChunks++;
                        await Task.Delay(380 + slowPad, ct);
                    }

                    if (sentChunks == chunks.Count)
                    {
                        AppServices.Logs.Success("VOICE", $"原生绿色语音条发送成功（共 {sentChunks} 段，设备=「{virtualDev.Name}」）。");
                        return (true, true, $"已通过虚拟声卡发出 {sentChunks} 条原生语音。");
                    }
                }
            }
            else if (audioCfg.PreferNativeWeChatVoiceBubble && virtualDev is null)
            {
                AppServices.Logs.Info("VOICE", "未检测到虚拟声卡播放设备（如 VB-CABLE Input），自动降级为发送音频文件。");
            }

            // Fallback: send synthesized audio as file attachment via CF_HDROP
            Win32WindowHelper.LeftClickAt(inputX, inputY, hwnd, "点击微信输入框(音频文件)", skipReactivate: true);
            await Task.Delay(120 + slowPad, ct);
            if (!Win32WindowHelper.SetClipboardFileDropList(audioFilePath))
            {
                return (false, false, $"音频文件写入剪贴板失败：{audioFilePath}");
            }
            await Task.Delay(60, ct);
            Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
            await Task.Delay(420 + slowPad, ct);
            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
            await Task.Delay(220 + slowPad, ct);
            if (hasSendBtn)
            {
                Win32WindowHelper.LeftClickAt(sendX, sendY, hwnd, "点击微信发送(音频文件)", skipReactivate: true);
                await Task.Delay(180 + slowPad, ct);
            }
            return (true, false, "已以音频文件方式发送。");
        }

        /// <summary>
        /// Visually detects the circular voice wave icon「( )))」immediately left of「发送」in WeChat 4.x,
        /// clicks it, and verifies recording started by locating the bright WeChat-green「↑」circle (#07C160)
        /// and green waveform dots in the bottom-right composer strip.
        /// </summary>
        private static async Task<(bool Active, int GreenX, int GreenY, int CancelX, int CancelY)> TryActivateWeChatVoiceRecorderAsync(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            double scale,
            int anchorSendX,
            int anchorSendY,
            int slowPad,
            CancellationToken ct)
        {
            var candidates = new List<(int X, int Y)>(6);

            // 1. Direct pixel detection of the crisp circular「( )))」stroke left of the Send button (works even when「发送」is faint gray!)
            if (TryDetectWeChatVoiceWaveIcon(visRect, anchorSendX, anchorSendY, scale, out int iconX, out int iconY))
            {
                AppServices.Logs.Info("VOICE", $"像素视觉定位到微信 4.x 圆形语音按钮 ({iconX},{iconY})");
                candidates.Add((iconX, iconY));
            }

            // 2. Calibrated DPI-scaled fallbacks left of「发送」center (measured WeChat 4.x distance = ~51*scale)
            (int Dx, int Dy)[] offsets =
            [
                ((int)Math.Round(51 * scale), 0),
                ((int)Math.Round(62 * scale), 0),
                ((int)Math.Round(42 * scale), 0),
                ((int)Math.Round(51 * scale), -(int)Math.Round(6 * scale))
            ];
            foreach (var (dx, dy) in offsets)
            {
                int vx = anchorSendX - dx;
                int vy = anchorSendY + dy;
                if (vx <= visRect.Left + visRect.Width * 0.35 || vy >= visRect.Bottom - 4) continue;
                if (!candidates.Any(c => Math.Abs(c.X - vx) <= 8 && Math.Abs(c.Y - vy) <= 8))
                {
                    candidates.Add((vx, vy));
                }
            }

            foreach (var (vx, vy) in candidates)
            {
                ClickVisualOverlay.HideImmediately();
                Win32WindowHelper.LeftClickAt(vx, vy, hwnd, "点击微信4.x语音录制按钮", skipReactivate: true);
                await Task.Delay(320 + slowPad, ct);

                var (found, gx, gy, cx, cy) = DetectWeChatRecordingGreenSendCircle(visRect, anchorSendX, anchorSendY, scale);
                if (found)
                {
                    return (true, gx, gy, cx, cy);
                }
            }

            return (false, 0, 0, 0, 0);
        }

        /// <summary>
        /// Locates the circular「( )))」voice wave icon immediately left of WeChat 4.x's「发送」button
        /// by scanning the clean composer background strip for the dark/high-contrast ring stroke.
        /// Works in both Light and Dark themes regardless of whether「发送」is enabled or faint gray.
        /// </summary>
        private static bool TryDetectWeChatVoiceWaveIcon(
            Win32WindowHelper.RECT visRect,
            int anchorSendX,
            int anchorSendY,
            double scale,
            out int screenX,
            out int screenY)
        {
            screenX = 0;
            screenY = 0;

            // Measured WeChat 4.x layout:「发送」pill spans fromRight ~16..70*scale,「( )))」icon sits at fromRight ~84..108*scale
            // (center ~51*scale left of「发送」center). Keep stripRight safely left of the Send pill yet well right of the voice icon!
            int stripRight = Math.Min(visRect.Right - (int)Math.Round(74 * scale), anchorSendX - (int)Math.Round(28 * scale));
            int stripW = Math.Clamp((int)Math.Round(76 * scale), 48, 150);
            int stripH = Math.Clamp((int)Math.Round(56 * scale), 36, 110);
            int left = Math.Max(visRect.Left + (int)(visRect.Width * 0.35), stripRight - stripW);
            int top = Math.Max(visRect.Top + 8, anchorSendY - stripH / 2);
            stripW = stripRight - left;
            if (top + stripH > visRect.Bottom - 2) stripH = visRect.Bottom - 2 - top;
            if (stripW < 28 || stripH < 24) return false;

            byte[]? bgra = Win32WindowHelper.CaptureScreenRectBgra(left, top, stripW, stripH);
            if (bgra is null || bgra.Length < stripW * stripH * 4) return false;

            // Sample clean composer background from top 2 rows of the strip
            var bS = new List<byte>(stripW * 2);
            var gS = new List<byte>(stripW * 2);
            var rS = new List<byte>(stripW * 2);
            for (int y = 0; y < Math.Min(2, stripH); y++)
            {
                int rowOff = y * stripW * 4;
                for (int x = 0; x < stripW; x += 2)
                {
                    int off = rowOff + x * 4;
                    bS.Add(bgra[off]);
                    gS.Add(bgra[off + 1]);
                    rS.Add(bgra[off + 2]);
                }
            }
            if (bS.Count == 0) return false;
            bS.Sort(); gS.Sort(); rS.Sort();
            byte bgB = bS[bS.Count / 2];
            byte bgG = gS[gS.Count / 2];
            byte bgR = rS[rS.Count / 2];

            int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
            int strokeCount = 0;
            // Exclude outer 3px border margin so window frame lines never pollute centroid
            for (int y = 3; y < stripH - 3; y++)
            {
                int rowOff = y * stripW * 4;
                for (int x = 3; x < stripW - 3; x++)
                {
                    int off = rowOff + x * 4;
                    int diff = Math.Abs(bgra[off] - bgB) + Math.Abs(bgra[off + 1] - bgG) + Math.Abs(bgra[off + 2] - bgR);
                    if (diff >= 110)
                    {
                        strokeCount++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            if (strokeCount < (int)Math.Round(24 * scale * scale)) return false;
            int boxW = maxX - minX + 1;
            int boxH = maxY - minY + 1;
            if (boxW < 12 * scale || boxH < 12 * scale || boxW > 46 * scale || boxH > 46 * scale)
            {
                return false;
            }

            screenX = left + (minX + maxX) / 2;
            screenY = top + (minY + maxY) / 2;
            return true;
        }

        private static (bool Found, int GreenX, int GreenY, int CancelX, int CancelY) DetectWeChatRecordingGreenSendCircle(
            Win32WindowHelper.RECT rawRect,
            int sendX,
            int sendY,
            double scale)
        {
            int stripW = Math.Clamp((int)Math.Round(300 * scale), 180, Math.Max(180, rawRect.Width / 2));
            int stripH = Math.Clamp((int)Math.Round(72 * scale), 44, 128);
            int left = Math.Max(rawRect.Left + 8, Math.Min(sendX + (int)Math.Round(68 * scale), rawRect.Right - 4) - stripW);
            int top = Math.Max(rawRect.Top + 8, sendY - stripH / 2);
            if (left + stripW > rawRect.Right) stripW = rawRect.Right - left;
            if (top + stripH > rawRect.Bottom) stripH = rawRect.Bottom - top;
            if (stripW < 80 || stripH < 30) return (false, 0, 0, 0, 0);

            byte[]? bgra = Win32WindowHelper.CaptureScreenRectBgra(left, top, stripW, stripH);
            if (bgra is null || bgra.Length < stripW * stripH * 4) return (false, 0, 0, 0, 0);

            // 1. Scan rightmost ~90*scale px for the bright WeChat-green「↑」circle (#07C160: R≈7, G≈193, B≈96)
            int rightZoneStart = Math.Max(0, stripW - (int)Math.Round(96 * scale));
            long sumX = 0, sumY = 0;
            int minGx = int.MaxValue, maxGx = int.MinValue, minGy = int.MaxValue, maxGy = int.MinValue;
            int greenCount = 0;

            for (int y = 0; y < stripH; y++)
            {
                int rowOff = y * stripW * 4;
                for (int x = rightZoneStart; x < stripW; x++)
                {
                    int off = rowOff + x * 4;
                    byte b = bgra[off];
                    byte g = bgra[off + 1];
                    byte r = bgra[off + 2];
                    if (g >= 145 && (g - r) >= 55 && (g - b) >= 35)
                    {
                        sumX += x;
                        sumY += y;
                        greenCount++;
                        if (x < minGx) minGx = x;
                        if (x > maxGx) maxGx = x;
                        if (y < minGy) minGy = y;
                        if (y > maxGy) maxGy = y;
                    }
                }
            }

            int minPixels = (int)Math.Round(160 * scale * scale);
            if (greenCount < minPixels) return (false, 0, 0, 0, 0);

            int clusterW = maxGx - minGx + 1;
            int clusterH = maxGy - minGy + 1;
            // The green ↑ button is roughly circular (aspect ratio ~0.65..1.55, not a wide rectangular Send button!)
            double aspect = clusterH > 0 ? (double)clusterW / clusterH : 9.9;
            if (clusterW < 18 * scale || clusterH < 18 * scale || aspect > 1.65)
            {
                return (false, 0, 0, 0, 0);
            }

            // 2. Also confirm recording green waveform dots appear inside the pill to the left of the green circle
            int dotsLeft = Math.Max(0, minGx - (int)Math.Round(175 * scale));
            int dotsRight = Math.Max(dotsLeft, minGx - (int)Math.Round(14 * scale));
            int dotGreenCount = 0;
            for (int y = Math.Max(0, minGy); y <= Math.Min(stripH - 1, maxGy); y++)
            {
                int rowOff = y * stripW * 4;
                for (int x = dotsLeft; x < dotsRight; x++)
                {
                    int off = rowOff + x * 4;
                    byte b = bgra[off];
                    byte g = bgra[off + 1];
                    byte r = bgra[off + 2];
                    if (g >= 140 && (g - r) >= 50 && (g - b) >= 30)
                    {
                        dotGreenCount++;
                    }
                }
            }

            if (dotGreenCount < (int)Math.Round(12 * scale))
            {
                return (false, 0, 0, 0, 0);
            }

            int gxScreen = left + (int)Math.Round((double)sumX / greenCount);
            int gyScreen = top + (int)Math.Round((double)sumY / greenCount);
            int cancelX = Math.Max(rawRect.Left + 24, gxScreen - (int)Math.Round(218 * scale));
            return (true, gxScreen, gyScreen, cancelX, gyScreen);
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
            bool prevOverlay = ClickVisualOverlay.IsEnabled;
            bool prevOcrOverlay = OcrVisualOverlay.IsEnabled;
            ClickVisualOverlay.IsEnabled = cfg.RpaShowClickOverlay;
            OcrVisualOverlay.IsEnabled = cfg.RpaShowOcrOverlay;
            string? savedClipboard = cfg.RpaRestoreClipboardAfterSend
                ? Win32WindowHelper.TryGetClipboardUnicodeText()
                : null;
            bool touchedClipboard = false;

            try
            {
                var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeChatWindowReadyAsync(slowPad, ct);
                if (!readyOk) return (false, readyErr);

                var topCapture = await CaptureTopBarRoiAsync(hwnd, rawRect, "跳转私聊顶部宽裕快检", ct);
                if (topCapture is null) return (false, "截取微信顶部栏失败，请确认微信窗口未最小化。");

                var topBar = topCapture;
                var (alreadyOpen, detectedHeader, matchedTitleBounds) = VerifyOpenedChatTitle(
                    topBar, cleanTitle, isGroup: false);
                bool searchIdle = HasIdleSearchPlaceholder(topBar.Ocr, topBar.DividerX);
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

                topBar = await EnsureOnMainChatTabIfNeededAsync(hwnd, rawRect, scale, topBar, slowPad, ct);
                searchIdle = HasIdleSearchPlaceholder(topBar.Ocr, topBar.DividerX);

                if (!searchIdle)
                {
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await Task.Delay(170 + slowPad, ct);
                    var cleanTop = await CaptureTopBarRoiAsync(hwnd, rawRect, "清理搜索框后定位", ct);
                    if (cleanTop is not null)
                    {
                        topBar = cleanTop;
                        if (!HasIdleSearchPlaceholder(topBar.Ocr, topBar.DividerX))
                        {
                            topBar = await ForceSwitchToMainChatTabAsync(
                                hwnd, rawRect, scale, topBar, slowPad, ct);
                        }
                        if (!HasIdleSearchPlaceholder(topBar.Ocr, topBar.DividerX))
                        {
                            var fullProbe = await CaptureFullWeChatWindowRoiAsync(hwnd, rawRect, "整窗全局定位搜索栏", ct);
                            if (fullProbe is not null) topBar = fullProbe;
                        }
                    }
                }

                var (searchX, searchY, searchBottomY) = LocateSearchBarInTopBar(topBar.Ocr, topBar.CropRect, rawRect, scale, topBar.DividerX, topBar.HeaderBottomY);

                // Never search raw wxid_ / @chatroom IDs in WeChat search box; prefer display title & valid custom alias
                static bool IsUnsearchableRawId(string s) =>
                    string.IsNullOrWhiteSpace(s) ||
                    s.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase) ||
                    s.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase) ||
                    s.EndsWith("@im.chatroom", StringComparison.OrdinalIgnoreCase) ||
                    s.EndsWith("@stranger", StringComparison.OrdinalIgnoreCase);

                var keysToTry = new List<string>(2);
                if (!IsUnsearchableRawId(cleanKey)) keysToTry.Add(cleanKey);
                if (!IsUnsearchableRawId(cleanTitle) &&
                    !keysToTry.Any(k => k.Equals(cleanTitle, StringComparison.OrdinalIgnoreCase)))
                {
                    keysToTry.Add(cleanTitle);
                }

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

                    touchedClipboard = true;
                    await InputSearchKeywordAsync(query, ct);

                    var (dropOcr, dropRect, matched) = await WaitForContactInDropdownAsync(
                        hwnd, rawRect, query, cleanTitle, searchBottomY, slowPad, ct);

                    if (dropOcr is null || matched is null)
                    {
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                        await Task.Delay(200 + slowPad, ct);
                        continue;
                    }

                    double cx = matched.Bounds.X + matched.Bounds.Width * 0.5;
                    double cy = matched.Bounds.Y + matched.Bounds.Height * 0.5;
                    var (clickX, clickY) = ImageToScreen(dropRect, dropOcr, cx, cy);
                    Win32WindowHelper.LeftClickAt(clickX, clickY, hwnd, $"点击联系人「{cleanTitle}」", skipReactivate: true);
                    await Task.Delay(350 + slowPad, ct);

                    // STRICT title verification: NEVER trust HasIdleSearchPlaceholder alone (which previously sent DMs into an open group chat!)
                    var verify = await CaptureTopBarRoiAsync(hwnd, rawRect, "核验打开好友窗口", ct);
                    bool okTitle = false;
                    string header = string.Empty;
                    PixelRect? hdrBounds = null;
                    if (verify is not null)
                    {
                        (okTitle, header, hdrBounds) = VerifyOpenedChatTitle(verify, cleanTitle, isGroup: false);
                        if (!string.IsNullOrWhiteSpace(header)) lastHeaderSeen = header;
                    }

                    // Give large WeChat accounts (e.g. 8,000+ contacts) one brief extra settle re-check if UI is still switching
                    if (!okTitle)
                    {
                        await Task.Delay(260 + slowPad, ct);
                        var verify2 = await CaptureTopBarRoiAsync(hwnd, rawRect, "二次核验好友标题", ct);
                        if (verify2 is not null)
                        {
                            verify = verify2;
                            (okTitle, header, hdrBounds) = VerifyOpenedChatTitle(verify, cleanTitle, isGroup: false);
                            if (!string.IsNullOrWhiteSpace(header)) lastHeaderSeen = header;
                        }
                        // Escalate once to full-window global OCR if top strip failed to read any title text at all
                        if (!okTitle && (verify is null || header.Contains("未识别", StringComparison.Ordinal)))
                        {
                            var fullVerify = await CaptureFullWeChatWindowRoiAsync(hwnd, rawRect, "整窗全局核验好友标题", ct);
                            if (fullVerify is not null)
                            {
                                verify = fullVerify;
                                (okTitle, header, hdrBounds) = VerifyOpenedChatTitle(verify, cleanTitle, isGroup: false);
                                if (!string.IsNullOrWhiteSpace(header)) lastHeaderSeen = header;
                            }
                        }
                    }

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
                    if (verify is null || !HasIdleSearchPlaceholder(verify.Ocr, verify.DividerX))
                    {
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                        await Task.Delay(360 + slowPad, ct);
                        var verifyAfterEnter = await CaptureTopBarRoiAsync(hwnd, rawRect, "Enter后核验好友标题", ct);
                        if (verifyAfterEnter is not null)
                        {
                            var (okTitle2, header2, hdrBounds2) = VerifyOpenedChatTitle(
                                verifyAfterEnter, cleanTitle, isGroup: false);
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
            finally
            {
                ClickVisualOverlay.IsEnabled = prevOverlay;
                OcrVisualOverlay.IsEnabled = prevOcrOverlay;
                if (touchedClipboard && cfg.RpaRestoreClipboardAfterSend && savedClipboard is not null)
                {
                    try { _ = Win32WindowHelper.SetClipboardUnicodeText(savedClipboard); } catch { }
                }
            }
        }

        private static async Task<(OcrRecognitionResult? Ocr, Win32WindowHelper.RECT CropRect, MatchedDropdownLine? Match)> WaitForContactInDropdownAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            string searchKey,
            string expectedTitle,
            int searchBottomScreenY,
            int slowPad,
            CancellationToken ct)
        {
            // Returns on Poll #1 (260ms) when fast, and patiently waits up to ~2.3s on large accounts (8,000+ contacts)
            int[] pollDelaysMs = [260, 340, 440, 560, 720];
            bool retriedFocusWithCtrlF = false;
            for (int poll = 0; poll < pollDelaysMs.Length; poll++)
            {
                await Task.Delay(pollDelaysMs[poll] + slowPad, ct);
                if (Win32WindowHelper.IsEscapePressed()) return (null, default, null);

                var cap = await CaptureLeftDropdownRoiAsync(hwnd, rawRect, $"定位联系人下拉框({poll + 1}/{pollDelaysMs.Length})", ct);
                if (cap is null) continue;

                var (ocr, cropRect) = cap.Value;
                var match = LocateContactInSearchDropdown(ocr, cropRect, searchKey, expectedTitle, searchBottomScreenY);
                if (match is not null && match.ConfirmedDropdownVisible)
                {
                    OcrVisualOverlay.ShowOcrResult(
                        cropRect, ocr, "定位联系人下拉框",
                        verdictText: $"✓ 命中联系人：{match.Text}",
                        tone: OcrVisualTone.Success,
                        matchedBounds: match.Bounds,
                        matchedTag: "联系人");
                    return (ocr, cropRect, match);
                }

                // Self-healing: if Poll #1 sees the search box STILL showing idle「搜索」(click didn't focus input!),
                // use WeChat's native Ctrl+F shortcut to open search and re-paste the keyword cleanly!
                if (!retriedFocusWithCtrlF && poll == 0 && LooksLikeSearchBoxNeverOpened(ocr))
                {
                    retriedFocusWithCtrlF = true;
                    AppServices.Logs.Info("AUTO", $"检测到微信搜索框尚未激活，使用 Ctrl+F 唤起搜索并重新输入「{searchKey}」...");
                    Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_F);
                    await Task.Delay(200 + slowPad, ct);
                    await InputSearchKeywordAsync(searchKey, ct);
                }
            }

            // Whole-WeChat-Window Global OCR escalation if cropped dropdown polls didn't catch it (e.g. wide overhanging dropdown)
            if (!Win32WindowHelper.IsEscapePressed())
            {
                var full = await CaptureFullWeChatWindowRoiAsync(hwnd, rawRect, "整窗全局扫描联系人结果", ct);
                if (full is not null)
                {
                    double fullMaxX = Math.Max(full.DividerX + 90, full.Ocr.ImageWidth * 0.56);
                    var fullMatch = LocateContactInSearchDropdown(full.Ocr, full.CropRect, searchKey, expectedTitle, searchBottomScreenY, overrideMaxX: fullMaxX);
                    if (fullMatch is not null && fullMatch.ConfirmedDropdownVisible)
                    {
                        ShowTopBarVerdict(
                            full, "整窗全局扫描联系人结果",
                            verdictText: $"✓ 整窗命中联系人：{fullMatch.Text}",
                            tone: OcrVisualTone.Success,
                            matchedBounds: fullMatch.Bounds,
                            matchedTag: "联系人");
                        return (full.Ocr, full.CropRect, fullMatch);
                    }
                }
            }
            return (null, default, null);
        }

        private static bool LooksLikeSearchBoxNeverOpened(OcrRecognitionResult leftOcr)
        {
            bool hasIdlePlaceholder = leftOcr.Lines.Any(l =>
                l.Bounds.Y <= leftOcr.ImageHeight * 0.14 &&
                l.Bounds.X <= leftOcr.ImageWidth * 0.65 &&
                l.Text.Contains("搜索", StringComparison.Ordinal) &&
                !l.Text.Contains("网络", StringComparison.Ordinal));
            if (!hasIdlePlaceholder) return false;

            bool hasAnyDropdownHeader = leftOcr.Lines.Any(l =>
                l.Bounds.Y > leftOcr.ImageHeight * 0.10 &&
                DropdownPresenceMarkers.Any(m => l.Text.Trim().StartsWith(m, StringComparison.Ordinal)));
            return !hasAnyDropdownHeader;
        }

        private static MatchedDropdownLine? LocateContactInSearchDropdown(
            OcrRecognitionResult leftOcr,
            Win32WindowHelper.RECT cropRect,
            string searchKey,
            string expectedTitle,
            int searchBottomScreenY,
            double? overrideMaxX = null)
        {
            double syRatio = leftOcr.ImageHeight > 0 ? (double)cropRect.Height / leftOcr.ImageHeight : 1.0;
            double searchBottomLocalY = Math.Max(0, (searchBottomScreenY - cropRect.Top) / syRatio);
            double minX = leftOcr.ImageWidth * 0.06;
            double maxX = overrideMaxX ?? (leftOcr.ImageWidth * 0.86);

            var dropdownLines = leftOcr.Lines
                .Where(l => l.Bounds.X >= minX && l.Bounds.X <= maxX && l.Bounds.Y >= searchBottomLocalY - 2)
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            var contactHeader = dropdownLines.FirstOrDefault(l =>
            {
                string t = l.Text.Trim();
                return t == "联系人" || (t.StartsWith("联系人", StringComparison.Ordinal) && t.Length <= 5);
            }) ?? dropdownLines.FirstOrDefault(l => l.Text.Trim() == "最常使用");

            string[] stopHeaders = ["群聊", "聊天记录", "搜索网络结果", "公众号", "服务号", "视频号", "功能", "文章", "搜一搜", "小程序", "朋友圈", "找人"];
            var otherHeaders = dropdownLines
                .Where(l => stopHeaders.Any(h => l.Text.Trim().StartsWith(h, StringComparison.Ordinal)))
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            // Require an actual「联系人」or「最常使用」section header so we NEVER false-match "搜索网络结果" or echoed query lines!
            if (contactHeader is null) return null;

            double bandTop = contactHeader.Bounds.Y + contactHeader.Bounds.Height * 0.6;
            var nextHeader = otherHeaders.FirstOrDefault(h => h.Bounds.Y > contactHeader.Bounds.Y + 6);
            double bandBottom = nextHeader is not null ? nextHeader.Bounds.Y - 4 : leftOcr.ImageHeight * 0.90;

            var scored = new List<MatchedDropdownLine>();

            foreach (var line in dropdownLines)
            {
                double cy = line.Bounds.Y + line.Bounds.Height * 0.5;
                if (cy < bandTop || cy > bandBottom) continue;

                string txt = line.Text.Trim();
                if (string.IsNullOrWhiteSpace(txt) || txt == "联系人" || txt == "最常使用") continue;
                if (stopHeaders.Any(h => txt.StartsWith(h, StringComparison.Ordinal))) continue;
                if (txt.StartsWith("搜索", StringComparison.Ordinal) || txt.StartsWith("Q ", StringComparison.Ordinal)) continue;
                if (txt.StartsWith("包含:", StringComparison.Ordinal) || txt.StartsWith("包含：", StringComparison.Ordinal)) continue;
                if (txt.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase) || txt.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase)) continue;
                if (LooksLikeGroupHeader(txt, expectedTitle)) continue;

                string cleanCand = txt
                    .Replace("微信号:", "", StringComparison.Ordinal)
                    .Replace("微信号：", "", StringComparison.Ordinal)
                    .Replace("昵称:", "", StringComparison.Ordinal)
                    .Replace("昵称：", "", StringComparison.Ordinal)
                    .Trim();

                // Also extract remark prefix when dropdown renders "文羽 (Apple)" or "文羽（Apple）"
                string remarkPrefix = cleanCand;
                int parenIdx = cleanCand.IndexOfAny(['(', '（']);
                if (parenIdx > 0)
                {
                    remarkPrefix = cleanCand[..parenIdx].Trim();
                }

                double s1 = Math.Max(
                    ComputeStrictChatTitleSimilarity(expectedTitle, cleanCand),
                    ComputeStrictChatTitleSimilarity(expectedTitle, remarkPrefix));
                double s2 = Math.Max(
                    ComputeStrictChatTitleSimilarity(searchKey, cleanCand),
                    ComputeStrictChatTitleSimilarity(searchKey, remarkPrefix));
                double best = Math.Max(s1, s2);
                if (best >= 0.70)
                {
                    scored.Add(new MatchedDropdownLine(txt, line.Bounds, best, ConfirmedDropdownVisible: true, InsideGroupSection: true));
                }
            }

            return scored.OrderByDescending(x => x.Score).ThenBy(x => x.Bounds.Y).FirstOrDefault();
        }

        private static bool LooksLikeGroupHeader(string header, string expectedTitle) =>
            !string.IsNullOrWhiteSpace(header) &&
            TrailingMemberCountRegex().IsMatch(header.Trim()) &&
            !TrailingMemberCountRegex().IsMatch((expectedTitle ?? string.Empty).Trim());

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

        private static async Task<(int InputX, int InputY, int SendX, int SendY, bool HasSendButton)> LocateInputAndSendBoxAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            CancellationToken ct)
        {
            var sendCapture = await CaptureBottomRightRoiAsync(hwnd, rawRect, "定位发送按钮", ct);
            if (sendCapture is not null)
            {
                var (sendOcr, sendRect) = sendCapture.Value;
                var sendBtnLine = LocateSendButtonInRoi(sendOcr);
                if (sendBtnLine is not null)
                {
                    OcrVisualOverlay.ShowOcrResult(
                        sendRect, sendOcr, "定位发送按钮",
                        verdictText: $"✓ 命中：{sendBtnLine.Text.Trim()}",
                        tone: OcrVisualTone.Success,
                        matchedBounds: sendBtnLine.Bounds,
                        matchedTag: "发送按钮");
                    var (sendX, sendY) = ImageToScreen(
                        sendRect, sendOcr,
                        sendBtnLine.Bounds.X + sendBtnLine.Bounds.Width * 0.5,
                        sendBtnLine.Bounds.Y + sendBtnLine.Bounds.Height * 0.5);

                    int inputX = (int)Math.Round(Math.Clamp(
                        rawRect.Left + rawRect.Width * 0.58,
                        rawRect.Left + rawRect.Width * 0.42,
                        sendX - 42 * scale));
                    int inputY = (int)Math.Round(Math.Clamp(
                        sendY - 82 * scale,
                        rawRect.Top + rawRect.Height * 0.72,
                        sendY - 36 * scale));

                    return (inputX, inputY, sendX, sendY, true);
                }
            }

            int fbInputX = rawRect.Left + (int)Math.Round(rawRect.Width * 0.58);
            int fbInputY = rawRect.Top + (int)Math.Round(rawRect.Height * 0.84);
            return (fbInputX, fbInputY, 0, 0, false);
        }

        private static async Task InputSearchKeywordAsync(string keyword, CancellationToken ct)
        {
            Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_A);
            await Task.Delay(50, ct);
            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_BACK);
            await Task.Delay(65, ct);

            if (!Win32WindowHelper.SetClipboardUnicodeText(keyword))
            {
                AppServices.Logs.Warn("AUTO", "写入群名到剪贴板失败，回退为 Unicode 逐字输入。");
                Win32WindowHelper.SendUnicodeText(keyword);
            }
            else
            {
                await Task.Delay(40, ct);
                Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
            }
        }

        /// <summary>
        /// Polls up to 5 times with cropped Left-Dropdown BitBlt + OCR until the floating search dropdown
        /// is confirmed visible AND contains the target group row under the "群聊" / top result section.
        /// </summary>
        private static async Task<(OcrRecognitionResult? Ocr, Win32WindowHelper.RECT CropRect, MatchedDropdownLine? Match)> WaitForGroupInDropdownAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            string cleanGroup,
            int searchBottomScreenY,
            int slowPad,
            CancellationToken ct)
        {
            int[] pollDelaysMs = [260, 340, 440, 560, 720];
            bool retriedFocusWithCtrlF = false;

            for (int poll = 0; poll < pollDelaysMs.Length; poll++)
            {
                await Task.Delay(pollDelaysMs[poll] + slowPad, ct);
                if (Win32WindowHelper.IsEscapePressed()) return (null, default, null);

                var cap = await CaptureLeftDropdownRoiAsync(hwnd, rawRect, $"确认搜索下拉框({poll + 1}/{pollDelaysMs.Length})", ct);
                if (cap is null) continue;

                var (ocr, cropRect) = cap.Value;
                var match = LocateGroupInSearchDropdown(ocr, cropRect, cleanGroup, searchBottomScreenY);
                if (match is not null && match.ConfirmedDropdownVisible)
                {
                    OcrVisualOverlay.ShowOcrResult(
                        cropRect, ocr, "定位群聊下拉框",
                        verdictText: $"✓ 命中群聊：{match.Text}",
                        tone: OcrVisualTone.Success,
                        matchedBounds: match.Bounds,
                        matchedTag: "目标群");
                    return (ocr, cropRect, match);
                }

                if (!retriedFocusWithCtrlF && poll == 0 && LooksLikeSearchBoxNeverOpened(ocr))
                {
                    retriedFocusWithCtrlF = true;
                    AppServices.Logs.Info("AUTO", $"检测到微信搜索框尚未激活，使用 Ctrl+F 唤起搜索并重新输入群名「{cleanGroup}」...");
                    Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_F);
                    await Task.Delay(200 + slowPad, ct);
                    await InputSearchKeywordAsync(cleanGroup, ct);
                }
            }

            // Whole-WeChat-Window Global OCR escalation if cropped dropdown polls didn't catch it
            if (!Win32WindowHelper.IsEscapePressed())
            {
                var full = await CaptureFullWeChatWindowRoiAsync(hwnd, rawRect, "整窗全局扫描群聊结果", ct);
                if (full is not null)
                {
                    double fullMaxX = Math.Max(full.DividerX + 90, full.Ocr.ImageWidth * 0.56);
                    var fullMatch = LocateGroupInSearchDropdown(full.Ocr, full.CropRect, cleanGroup, searchBottomScreenY, overrideMaxX: fullMaxX);
                    if (fullMatch is not null && fullMatch.ConfirmedDropdownVisible)
                    {
                        ShowTopBarVerdict(
                            full, "整窗全局扫描群聊结果",
                            verdictText: $"✓ 整窗命中群聊：{fullMatch.Text}",
                            tone: OcrVisualTone.Success,
                            matchedBounds: fullMatch.Bounds,
                            matchedTag: "目标群");
                        return (full.Ocr, full.CropRect, fullMatch);
                    }
                }
            }

            return (null, default, null);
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

        // ---- Cropped ROI Screen-Composited BitBlt + RapidOCR Helpers ----

        /// <summary>
        /// Captures a GENEROUS upper zone (~17.5% of WeChat's visible window height) so titles and search bars
        /// can NEVER be clipped by DPI scaling or border offsets, while simultaneously detecting BOTH WeChat's
        /// vertical left/right splitter (DividerX) and horizontal header divider (HeaderBottomY) directly from pixels.
        /// Also sees「通讯录管理」/「全部收藏」in the same pass with zero extra OCR roundtrips!
        /// </summary>
        private static Task<TopBarCaptureResult?> CaptureTopBarRoiAsync(
            nint hwnd, Win32WindowHelper.RECT rawRect, string stageLabel, CancellationToken ct) =>
            CaptureWeChatZoneWithDividersAsync(hwnd, rawRect, fullWindow: false, stageLabel, ct);

        /// <summary>
        /// Whole-WeChat-Window Global OCR (100% of WeChat's visible window): automatically used as a self-healing
        /// escalation whenever a cropped check misses a title, search bar, or overhanging search dropdown!
        /// Still applies the exact same pixel-detected DividerX &amp; HeaderBottomY logical partition boundaries.
        /// </summary>
        private static Task<TopBarCaptureResult?> CaptureFullWeChatWindowRoiAsync(
            nint hwnd, Win32WindowHelper.RECT rawRect, string stageLabel, CancellationToken ct) =>
            CaptureWeChatZoneWithDividersAsync(hwnd, rawRect, fullWindow: true, stageLabel, ct);

        private static async Task<TopBarCaptureResult?> CaptureWeChatZoneWithDividersAsync(
            nint hwnd, Win32WindowHelper.RECT rawRect, bool fullWindow, string stageLabel, CancellationToken ct)
        {
            ClickVisualOverlay.HideImmediately();
            await Task.Delay(35, ct);

            Win32WindowHelper.RECT visRect;
            if (Win32WindowHelper.GetVisibleWindowRect(hwnd, out var vr) && vr.Width >= 300 && vr.Height >= 250)
            {
                visRect = vr;
            }
            else if (Win32WindowHelper.GetWindowRect(hwnd, out var curRect) && curRect.Width >= 300 && curRect.Height >= 250)
            {
                visRect = curRect;
            }
            else
            {
                visRect = rawRect;
            }

            uint dpi = Win32WindowHelper.GetDpiForWindow(hwnd);
            double scale = dpi >= 96 ? dpi / 96.0 : 1.0;
            double effectiveScale = Math.Max(scale, Math.Min(visRect.Width / 1040.0, visRect.Height / 720.0));

            int left = visRect.Left;
            int top = visRect.Top;
            int width = Math.Max(200, visRect.Width);
            int height;
            if (fullWindow)
            {
                height = Math.Max(200, visRect.Height);
            }
            else
            {
                // Generous 17.5% upper zone (~126px on 720p, ~158px on 900p): zero chance of clipping titles or search box,
                // while HeaderBottomY logically partitions right-pane title bar from chat message bubbles below!
                int maxCap = Math.Min(Math.Max(130, (int)Math.Round(visRect.Height * 0.20)), 260);
                height = Math.Clamp((int)Math.Round(visRect.Height * 0.175), 112, maxCap);
                if (top + height > visRect.Bottom) height = Math.Max(60, visRect.Bottom - top);
            }

            var cropRect = new Win32WindowHelper.RECT
            {
                Left = left,
                Top = top,
                Right = left + width,
                Bottom = top + height
            };

            using var bmp = await Task.Run(
                () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(left, top, width, height),
                ct);
            var ocr = await AppServices.Ocr.RapidEngine.RecognizeAsync(bmp, ct);
            var (dividerX, headerBottomY) = DetectWeChatLayoutDividers(bmp, ocr, visRect.Height, effectiveScale);

            OcrVisualOverlay.ShowOcrResult(
                cropRect,
                ocr,
                stageLabel,
                guideVerticalScreenX: cropRect.Left + dividerX,
                guideHorizontalScreenY: cropRect.Top + headerBottomY);
            return new TopBarCaptureResult(ocr, cropRect, dividerX, headerBottomY, IsFullWindow: fullWindow);
        }

        private static void ShowTopBarVerdict(
            TopBarCaptureResult cap,
            string stageLabel,
            string verdictText,
            OcrVisualTone tone,
            PixelRect? matchedBounds = null,
            string? matchedTag = null,
            bool matchedIsWarning = false,
            int holdMs = 2200)
        {
            OcrVisualOverlay.ShowOcrResult(
                cap.CropRect,
                cap.Ocr,
                stageLabel,
                verdictText: verdictText,
                tone: tone,
                matchedBounds: matchedBounds,
                matchedTag: matchedTag,
                matchedIsWarning: matchedIsWarning,
                holdMs: holdMs,
                guideVerticalScreenX: cap.CropRect.Left + cap.DividerX,
                guideHorizontalScreenY: cap.CropRect.Top + cap.HeaderBottomY);
        }

        /// <summary>
        /// Dynamically locates BOTH WeChat's vertical left/right splitter (DividerX) and horizontal right-pane
        /// header divider line (HeaderBottomY) directly from the captured bitmap pixels.
        /// Works identically on generous 17.5% upper strips AND 100% full-window captures across Light/Dark themes,
        /// 100%~200% DPI, and narrow/wide user-dragged sidebars.
        /// </summary>
        private static (int DividerX, int HeaderBottomY) DetectWeChatLayoutDividers(
            Windows.Graphics.Imaging.SoftwareBitmap bmp,
            OcrRecognitionResult ocr,
            int fullWindowHeight,
            double scale)
        {
            int w = bmp.PixelWidth;
            int h = bmp.PixelHeight;
            int winH = Math.Max(h, fullWindowHeight);
            int fallbackX = (int)Math.Round(w * 0.26);
            int fallbackHeaderY = Math.Clamp((int)Math.Round(winH * 0.102), 54, Math.Max(54, h - 2));
            if (w < 260 || h < 48) return (fallbackX, fallbackHeaderY);

            var searchLine = ocr.Lines
                .Where(l =>
                    l.Bounds.X <= w * 0.36 &&
                    l.Bounds.Y <= winH * 0.12 &&
                    l.Text.Contains("搜索", StringComparison.Ordinal) &&
                    !l.Text.Contains("网络", StringComparison.Ordinal))
                .OrderBy(l => l.Bounds.Y)
                .FirstOrDefault();

            double minAnchoredX = w * 0.20;
            if (searchLine is not null)
            {
                minAnchoredX = Math.Max(minAnchoredX, searchLine.Bounds.X + searchLine.Bounds.Width + 24 * scale);
            }

            int dividerX = fallbackX;
            int headerBottomY = fallbackHeaderY;

            try
            {
                byte[] pixels = AvatarImageService.CopyBgraPixels(bmp);

                // 1. Vertical pane splitter DividerX across x in [20%..50%] of width
                int y0 = Math.Clamp((int)Math.Round(h * 0.15), 2, Math.Max(2, h - 10));
                int y1 = Math.Clamp((int)Math.Round(h * 0.92), y0 + 8, h - 1);
                int rows = y1 - y0;
                // Also evaluate upper header sub-band alone so an overhanging open search dropdown doesn't pull DividerX right
                int hdrSubY1 = Math.Clamp((int)Math.Round(winH * 0.095), y0 + 6, y1);
                int hdrSubRows = hdrSubY1 - y0;

                int x0 = Math.Clamp((int)Math.Round(minAnchoredX), (int)(w * 0.20), (int)(w * 0.44));
                int x1 = Math.Clamp((int)Math.Round(w * 0.50), x0 + 8, w - 4);

                int bestX = -1;
                double bestXScore = 0;

                if (rows >= 8)
                {
                    int yStep = rows > 240 ? Math.Max(1, rows / 160) : 1;
                    for (int x = x0; x < x1; x++)
                    {
                        double sum = 0, sumSq = 0;
                        int sampled = 0, sepHits = 0, stepHits = 0;
                        int hdrSampled = 0, hdrSep = 0, hdrStep = 0;

                        for (int y = y0; y < y1; y += yStep)
                        {
                            int rowBase = y * w * 4;
                            int iC = rowBase + x * 4;
                            int iL = rowBase + (x - 2) * 4;
                            int iR = rowBase + (x + 2) * 4;

                            double gC = (pixels[iC] + pixels[iC + 1] + pixels[iC + 2]) / 3.0;
                            double gL = (pixels[iL] + pixels[iL + 1] + pixels[iL + 2]) / 3.0;
                            double gR = (pixels[iR] + pixels[iR + 1] + pixels[iR + 2]) / 3.0;

                            sampled++;
                            sum += gC;
                            sumSq += gC * gC;
                            bool isSep = Math.Abs(gC - gL) >= 3.5 && Math.Abs(gC - gR) >= 3.5;
                            bool isStep = Math.Abs(gL - gR) >= 4.5;
                            if (isSep) sepHits++;
                            if (isStep) stepHits++;

                            if (y < hdrSubY1)
                            {
                                hdrSampled++;
                                if (isSep) hdrSep++;
                                if (isStep) hdrStep++;
                            }
                        }

                        if (sampled == 0) continue;
                        double mean = sum / sampled;
                        double std = Math.Sqrt(Math.Max(0, sumSq / sampled - mean * mean));
                        if (std > 22.0) continue;

                        double fullSc = Math.Max(sepHits, stepHits) / (double)sampled;
                        double hdrSc = hdrSampled >= 6 ? Math.Max(hdrSep, hdrStep) / (double)hdrSampled : 0;
                        double combined = Math.Max(fullSc, hdrSc * 0.92);
                        if (combined > bestXScore)
                        {
                            bestXScore = combined;
                            bestX = x;
                        }
                    }

                    if (bestX > 0 && bestXScore >= 0.45)
                    {
                        dividerX = bestX;
                    }
                    else
                    {
                        dividerX = Math.Clamp((int)Math.Round(Math.Max(fallbackX, minAnchoredX)), (int)(w * 0.21), (int)(w * 0.30));
                    }
                }

                // 2. Horizontal header divider HeaderBottomY across the RIGHT pane (x in [dividerX+16 .. w-24])
                int ry0 = Math.Clamp((int)Math.Round(winH * 0.080), 20, Math.Max(20, h - 6));
                int ry1 = Math.Clamp((int)Math.Round(winH * 0.132), ry0 + 4, h - 3);
                if (searchLine is not null)
                {
                    double searchCy = searchLine.Bounds.Y + searchLine.Bounds.Height * 0.5;
                    int anchoredMinY = (int)Math.Round(searchCy + winH * 0.016);
                    int anchoredMaxY = (int)Math.Round(searchCy + winH * 0.056);
                    if (anchoredMinY < anchoredMaxY - 4)
                    {
                        ry0 = Math.Clamp(Math.Max(ry0, anchoredMinY), 20, Math.Max(20, h - 6));
                        ry1 = Math.Clamp(Math.Min(ry1, anchoredMaxY), ry0 + 4, h - 3);
                    }
                }

                int rx0 = Math.Clamp(dividerX + 16, 40, Math.Max(40, w - 40));
                int rx1 = Math.Max(rx0 + 20, w - 24);
                int cols = rx1 - rx0;
                int xStep = cols > 260 ? Math.Max(1, cols / 180) : 1;

                int bestY = -1;
                double bestYScore = 0;
                var rowDiffs = new List<double>(200);

                for (int y = ry0; y < ry1; y++)
                {
                    int rowOff = y * w * 4;
                    int aboveOff = (y - 2) * w * 4;
                    int sampled = 0, lineHits = 0, diffHits = 0;
                    double prevG = -1;
                    rowDiffs.Clear();

                    for (int x = rx0; x < rx1; x += xStep)
                    {
                        int iC = rowOff + x * 4;
                        int iA = aboveOff + x * 4;
                        double gC = (pixels[iC] + pixels[iC + 1] + pixels[iC + 2]) / 3.0;
                        double gA = (pixels[iA] + pixels[iA + 1] + pixels[iA + 2]) / 3.0;

                        if (prevG >= 0) rowDiffs.Add(Math.Abs(gC - prevG));
                        prevG = gC;

                        sampled++;
                        if ((gA - gC) >= 2.5) lineHits++;
                        if (Math.Abs(gC - gA) >= 3.0) diffHits++;
                    }

                    if (sampled < 12 || rowDiffs.Count < 8) continue;
                    rowDiffs.Sort();
                    double medianHorizGrad = rowDiffs[rowDiffs.Count / 2];
                    // True horizontal header divider is crisp and horizontally smooth across the entire right pane
                    if (medianHorizGrad > 2.2) continue;

                    double sc = Math.Max(lineHits, diffHits) / (double)sampled;
                    if (sc > bestYScore)
                    {
                        bestYScore = sc;
                        bestY = y;
                    }
                }

                if (bestY > 0 && bestYScore >= 0.55)
                {
                    headerBottomY = bestY;
                }
                else if (searchLine is not null)
                {
                    double searchCy = searchLine.Bounds.Y + searchLine.Bounds.Height * 0.5;
                    headerBottomY = Math.Clamp((int)Math.Round(searchCy + winH * 0.032), ry0, ry1);
                }
            }
            catch { }

            return (dividerX, headerBottomY);
        }

        private static bool IsLikelyOnNonChatTab(OcrRecognitionResult ocr)
        {
            foreach (var line in ocr.Lines)
            {
                string txt = line.Text.Trim();
                if (txt.Contains("通讯录管理", StringComparison.Ordinal) ||
                    txt.Contains("新的朋友", StringComparison.Ordinal) ||
                    txt.Contains("企业微信联系人", StringComparison.Ordinal) ||
                    txt.Contains("全部收藏", StringComparison.Ordinal) ||
                    txt.Contains("新建笔记", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Self-healing guard: if WeChat was left on「通讯录」(e.g., after friend auto-accept or manual browsing)
        /// or「收藏」tab, switches back to the main「聊天」tab before searching. Because CaptureTopBarRoiAsync
        /// now captures a generous 17.5% upper zone, 「通讯录管理」/「全部收藏」are already visible in topBar.Ocr!
        /// </summary>
        private static async Task<TopBarCaptureResult> EnsureOnMainChatTabIfNeededAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            TopBarCaptureResult topBar,
            int slowPad,
            CancellationToken ct)
        {
            if (!IsLikelyOnNonChatTab(topBar.Ocr))
            {
                return topBar;
            }

            AppServices.Logs.Info("AUTO", "检测到微信停留在通讯录/非聊天界面，先自动切回左侧「聊天」主界面...");
            return await ForceSwitchToMainChatTabAsync(hwnd, rawRect, scale, topBar, slowPad, ct);
        }

        private static async Task<TopBarCaptureResult> ForceSwitchToMainChatTabAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            TopBarCaptureResult topBar,
            int slowPad,
            CancellationToken ct)
        {
            int railX = rawRect.Left + (int)Math.Round(28 * scale);
            var candidates = new List<(int X, int Y)>(4);

            try
            {
                int railW = Math.Clamp((int)Math.Ceiling(140 * scale), 125, Math.Min(240, rawRect.Width));
                int railH = Math.Min(rawRect.Height, Math.Max(260, (int)Math.Ceiling(440 * scale)));
                using var bmp = Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(rawRect.Left, rawRect.Top, railW, railH);
                var icons = Win32WindowHelper.DetectWeChatLeftRailIcons(bmp, scale);
                if (icons.Count >= 2)
                {
                    int cy = rawRect.Top + icons[1].CenterY;
                    if (cy >= rawRect.Top + (int)Math.Round(66 * scale) && cy <= rawRect.Top + (int)Math.Round(148 * scale))
                    {
                        candidates.Add((rawRect.Left + icons[1].CenterX, cy));
                    }
                }
            }
            catch { }

            (int X, int Y)[] fallbacks =
            [
                (railX, rawRect.Top + (int)Math.Round(96 * scale)),
                (railX, rawRect.Top + (int)Math.Round(108 * scale)),
                (railX, rawRect.Top + (int)Math.Round(84 * scale))
            ];
            foreach (var pt in fallbacks)
            {
                if (!candidates.Any(a => Math.Abs(a.X - pt.X) <= 6 && Math.Abs(a.Y - pt.Y) <= 6))
                {
                    candidates.Add(pt);
                }
            }

            foreach (var (cx, cy) in candidates)
            {
                if (Win32WindowHelper.IsEscapePressed()) break;
                Win32WindowHelper.LeftClickAt(cx, cy, hwnd, "自动切回微信「聊天」主界面", skipReactivate: true);
                await Task.Delay(240 + slowPad, ct);

                var recheck = await CaptureTopBarRoiAsync(hwnd, rawRect, "核验切回聊天界面", ct);
                if (recheck is not null)
                {
                    topBar = recheck;
                    if (!IsLikelyOnNonChatTab(topBar.Ocr) && HasIdleSearchPlaceholder(topBar.Ocr, topBar.DividerX))
                    {
                        AppServices.Logs.Success("AUTO", $"已自动切回微信「聊天」主界面 ({cx},{cy})。");
                        return topBar;
                    }
                }
            }

            return topBar;
        }

        private static Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureLeftDropdownRoiAsync(
            nint hwnd, Win32WindowHelper.RECT rawRect, string stageLabel, CancellationToken ct) =>
            CaptureCropOverWindowAndOcrAsync(hwnd, rawRect, 0.0, 0.05, 0.54, 0.84, stageLabel, ct);

        private static Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureBottomRightRoiAsync(
            nint hwnd, Win32WindowHelper.RECT rawRect, string stageLabel, CancellationToken ct) =>
            CaptureCropOverWindowAndOcrAsync(hwnd, rawRect, 0.65, 0.74, 0.35, 0.26, stageLabel, ct);

        private static async Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureCropOverWindowAndOcrAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double fracX,
            double fracY,
            double fracW,
            double fracH,
            string stageLabel,
            CancellationToken ct)
        {
            ClickVisualOverlay.HideImmediately();
            await Task.Delay(40, ct);

            if (Win32WindowHelper.GetWindowRect(hwnd, out var curRect) && curRect.Width >= 300 && curRect.Height >= 250)
            {
                rawRect = curRect;
            }

            int left = rawRect.Left + (int)Math.Floor(rawRect.Width * fracX);
            int top = rawRect.Top + (int)Math.Floor(rawRect.Height * fracY);
            int width = Math.Max(64, (int)Math.Ceiling(rawRect.Width * fracW));
            int height = Math.Max(48, (int)Math.Ceiling(rawRect.Height * fracH));
            if (left + width > rawRect.Right) width = Math.Max(64, rawRect.Right - left);
            if (top + height > rawRect.Bottom) height = Math.Max(48, rawRect.Bottom - top);

            var cropRect = new Win32WindowHelper.RECT
            {
                Left = left,
                Top = top,
                Right = left + width,
                Bottom = top + height
            };

            using var bmp = await Task.Run(
                () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(left, top, width, height),
                ct);
            var ocr = await AppServices.Ocr.RapidEngine.RecognizeAsync(bmp, ct);
            OcrVisualOverlay.ShowOcrResult(cropRect, ocr, stageLabel);
            return (ocr, cropRect);
        }

        private static bool HasIdleSearchPlaceholder(OcrRecognitionResult topOcr, int detectedDividerX = 0, int detectedHeaderBottomY = 0)
        {
            double maxX = detectedDividerX > 0
                ? Math.Min(topOcr.ImageWidth * 0.46, Math.Max(detectedDividerX - 4, topOcr.ImageWidth * 0.24))
                : topOcr.ImageWidth * 0.36;
            double maxY = detectedHeaderBottomY > 0
                ? detectedHeaderBottomY + 8
                : Math.Min(topOcr.ImageHeight, Math.Max(110.0, topOcr.ImageHeight * 0.65));
            return topOcr.Lines.Any(l =>
                l.Bounds.X <= maxX &&
                l.Bounds.Y <= maxY &&
                l.Text.Contains("搜索", StringComparison.Ordinal) &&
                !l.Text.Contains("网络", StringComparison.Ordinal));
        }

        private static (int ScreenX, int ScreenY, int BottomScreenY) LocateSearchBarInTopBar(
            OcrRecognitionResult topOcr,
            Win32WindowHelper.RECT topRect,
            Win32WindowHelper.RECT rawRect,
            double scale,
            int detectedDividerX = 0,
            int detectedHeaderBottomY = 0)
        {
            double maxX = detectedDividerX > 0
                ? Math.Min(topOcr.ImageWidth * 0.46, Math.Max(detectedDividerX - 4, topOcr.ImageWidth * 0.24))
                : topOcr.ImageWidth * 0.38;
            double maxY = detectedHeaderBottomY > 0
                ? detectedHeaderBottomY + 10
                : Math.Min(topOcr.ImageHeight, Math.Max(110.0, topOcr.ImageHeight * 0.72));

            var candidate = topOcr.Lines
                .Where(l =>
                    l.Bounds.X <= maxX &&
                    l.Bounds.Y <= maxY &&
                    l.Text.Contains("搜索", StringComparison.Ordinal) &&
                    !l.Text.Contains("网络", StringComparison.Ordinal))
                .OrderBy(l => l.Bounds.Y)
                .FirstOrDefault();

            if (candidate is not null)
            {
                double cx = candidate.Bounds.X + Math.Max(candidate.Bounds.Width * 0.65, 28 * scale);
                double cy = candidate.Bounds.Y + candidate.Bounds.Height * 0.5;
                var (sx, sy) = ImageToScreen(topRect, topOcr, cx, cy);
                var (_, bottomSy) = ImageToScreen(topRect, topOcr, cx, candidate.Bounds.Y + candidate.Bounds.Height);
                return (sx, sy, bottomSy);
            }

            double minXClamp = Math.Min(85 * scale, rawRect.Width * 0.22);
            double maxXClamp = Math.Max(minXClamp, rawRect.Width * 0.28);
            int hdrH = detectedHeaderBottomY > 0 ? detectedHeaderBottomY : Math.Clamp((int)Math.Round(rawRect.Height * 0.102), 56, 140);
            int fsx = topRect.Left + (int)Math.Round(Math.Clamp(topRect.Width * 0.16, minXClamp, maxXClamp));
            int fsy = topRect.Top + (int)Math.Round(hdrH * 0.68);
            int fBottom = topRect.Top + hdrH;
            return (fsx, fsy, fBottom);
        }

        private static bool IsSearchDropdownStillOpen(
            OcrRecognitionResult leftOcr,
            Win32WindowHelper.RECT cropRect,
            int searchBottomScreenY)
        {
            double syRatio = leftOcr.ImageHeight > 0 ? (double)cropRect.Height / leftOcr.ImageHeight : 1.0;
            double minLocalY = Math.Max(0, (searchBottomScreenY - cropRect.Top) / syRatio - 4);
            double minX = leftOcr.ImageWidth * 0.06;
            double maxX = leftOcr.ImageWidth * 0.86;

            return leftOcr.Lines.Any(l =>
                l.Bounds.X >= minX &&
                l.Bounds.X <= maxX &&
                l.Bounds.Y >= minLocalY &&
                DropdownPresenceMarkers.Any(m => l.Text.Trim().StartsWith(m, StringComparison.Ordinal)));
        }

        private static MatchedDropdownLine? LocateGroupInSearchDropdown(
            OcrRecognitionResult leftOcr,
            Win32WindowHelper.RECT cropRect,
            string targetGroupName,
            int searchBottomScreenY,
            double? overrideMaxX = null)
        {
            double syRatio = leftOcr.ImageHeight > 0 ? (double)cropRect.Height / leftOcr.ImageHeight : 1.0;
            double searchBottomLocalY = Math.Max(0, (searchBottomScreenY - cropRect.Top) / syRatio);
            double minX = leftOcr.ImageWidth * 0.06;
            double maxX = overrideMaxX ?? (leftOcr.ImageWidth * 0.86);

            var dropdownLines = leftOcr.Lines
                .Where(l => l.Bounds.X >= minX && l.Bounds.X <= maxX && l.Bounds.Y >= searchBottomLocalY - 2)
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            var groupHeader = dropdownLines.FirstOrDefault(l =>
            {
                string t = l.Text.Trim();
                return GroupDropdownHeaders.Any(h =>
                    t.Equals(h, StringComparison.Ordinal) ||
                    (t.StartsWith(h, StringComparison.Ordinal) && t.Length <= h.Length + 3));
            });

            var recentHeader = dropdownLines.FirstOrDefault(l => l.Text.Trim() == "最常使用");

            var otherHeaders = dropdownLines
                .Where(l => NonGroupDropdownHeaders.Any(h => l.Text.Trim().StartsWith(h, StringComparison.Ordinal)))
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            // STRICT section scoping: prefer「群聊」section; ONLY if「群聊」isn't shown, allow「最常使用」
            // (NEVER scan inside「联系人」/「聊天记录」/「搜索网络结果」!).
            OcrLineResult? activeSectionHeader = groupHeader ?? recentHeader;
            if (activeSectionHeader is null)
            {
                return null;
            }

            bool insideGroupSection = groupHeader is not null;
            double bandTop = activeSectionHeader.Bounds.Y + activeSectionHeader.Bounds.Height * 0.6;
            var nextHeader = otherHeaders.FirstOrDefault(h => h.Bounds.Y > activeSectionHeader.Bounds.Y + 6);
            if (!insideGroupSection && groupHeader is null)
            {
                // When scanning under「最常使用」, stop cleanly before ANY subsequent section header (including「联系人」)
                nextHeader = dropdownLines.FirstOrDefault(h =>
                    h.Bounds.Y > activeSectionHeader.Bounds.Y + 6 &&
                    (NonGroupDropdownHeaders.Any(nh => h.Text.Trim().StartsWith(nh, StringComparison.Ordinal)) ||
                     GroupDropdownHeaders.Any(gh => h.Text.Trim().StartsWith(gh, StringComparison.Ordinal))));
            }
            double bandBottom = nextHeader is not null ? nextHeader.Bounds.Y - 4 : leftOcr.ImageHeight * 0.92;

            var scored = new List<MatchedDropdownLine>();

            foreach (var line in dropdownLines)
            {
                double cy = line.Bounds.Y + line.Bounds.Height * 0.5;
                if (cy < bandTop || cy > bandBottom) continue;

                string txt = line.Text.Trim();
                if (string.IsNullOrWhiteSpace(txt) || GroupDropdownHeaders.Contains(txt, StringComparer.Ordinal)) continue;
                if (NonGroupDropdownHeaders.Any(h => txt.StartsWith(h, StringComparison.Ordinal))) continue;
                if (txt.StartsWith("包含:", StringComparison.Ordinal) || txt.StartsWith("包含：", StringComparison.Ordinal)) continue;
                if (txt.StartsWith("包含企业微信", StringComparison.Ordinal)) continue;
                if (txt.StartsWith("微信号:", StringComparison.Ordinal) || txt.StartsWith("微信号：", StringComparison.Ordinal)) continue;
                if (txt.StartsWith("搜索", StringComparison.Ordinal) || txt.StartsWith("Q ", StringComparison.Ordinal)) continue;
                if (txt.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase) || txt.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase)) continue;

                double score = ComputeStrictChatTitleSimilarity(targetGroupName, txt);
                if (score >= 0.70)
                {
                    scored.Add(new MatchedDropdownLine(txt, line.Bounds, score, ConfirmedDropdownVisible: true, InsideGroupSection: insideGroupSection));
                }
            }

            if (scored.Count == 0)
            {
                string preview = string.Join(" | ", dropdownLines.Take(10).Select(l => $"{l.Text}@{l.Bounds.Y:F0}"));
                AppServices.Logs.Warn("OCR", $"下拉框「群聊」区未匹配到「{targetGroupName}」，识别内容：{preview}");
                return null;
            }

            return scored
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Bounds.Y)
                .First();
        }

        private static (bool Ok, string DetectedHeader, PixelRect? MatchedBounds) VerifyOpenedChatTitle(
            TopBarCaptureResult cap,
            string targetName,
            bool isGroup,
            bool requireGroupHint = false) =>
            VerifyOpenedChatTitle(cap.Ocr, targetName, isGroup, cap.DividerX, cap.HeaderBottomY, requireGroupHint);

        /// <summary>
        /// Strictly verifies that WeChat's RIGHT-PANE header bar title matches the exact expected target chat
        /// and group/private polarity, using pixel-detected DividerX and HeaderBottomY to logically separate
        /// the title bar from left chat list rows and chat message bubbles (works on both 17.5% generous strips
        /// and 100% full-window global OCR!).
        /// Merges horizontally adjacent OCR fragments on the same title row (e.g. "测试用群" + "(6)").
        /// </summary>
        internal static (bool Ok, string DetectedHeader, PixelRect? MatchedBounds) VerifyOpenedChatTitle(
            OcrRecognitionResult topOcr,
            string targetName,
            bool isGroup,
            int detectedDividerX = 0,
            int detectedHeaderBottomY = 0,
            bool requireGroupHint = false)
        {
            double minX = detectedDividerX > 0
                ? Math.Max(detectedDividerX - 6, topOcr.ImageWidth * 0.20)
                : topOcr.ImageWidth * 0.23;
            double maxX = topOcr.ImageWidth * 0.86;
            double maxY = detectedHeaderBottomY > 0
                ? Math.Min(detectedHeaderBottomY - 2.0, topOcr.ImageHeight)
                : topOcr.ImageHeight * 0.62;
            double minY = Math.Min(16.0, maxY * 0.22);

            var rightHeaderBoxes = topOcr.Lines
                .Where(l =>
                {
                    if (l.Bounds.X < minX || l.Bounds.X > maxX) return false;
                    double cy = l.Bounds.Y + l.Bounds.Height * 0.5;
                    if (cy < minY || cy > maxY) return false;
                    string t = l.Text.Trim();
                    if (string.IsNullOrWhiteSpace(t)) return false;
                    // Never mistake left-side「搜索」placeholder for a chat title
                    if (l.Bounds.X < topOcr.ImageWidth * 0.42 && t.Contains("搜索", StringComparison.Ordinal))
                    {
                        return false;
                    }
                    // Ignore top-right window pin/min/max icon OCR artifacts (e.g. 📌 misread as "平" or "—")
                    if (l.Bounds.Y < maxY * 0.42 && l.Bounds.X > topOcr.ImageWidth * 0.72 && t.Length <= 2)
                    {
                        return false;
                    }
                    // Ignore standalone symbol/icon noise
                    if (t.Length == 1 && !char.IsLetterOrDigit(t[0]))
                    {
                        return false;
                    }
                    return true;
                })
                .OrderBy(l => l.Bounds.Y)
                .ThenBy(l => l.Bounds.X)
                .ToList();

            if (rightHeaderBoxes.Count == 0)
            {
                return (false, "(未识别到聊天标题)", null);
            }

            // Merge horizontally adjacent OCR fragments on the same title row (e.g. "测试用群" + "(6)")
            var mergedCandidates = new List<(string Text, PixelRect Bounds)>();
            foreach (var box in rightHeaderBoxes)
            {
                double boxCy = box.Bounds.Y + box.Bounds.Height * 0.5;
                int mergeIdx = -1;
                for (int i = 0; i < mergedCandidates.Count; i++)
                {
                    var cur = mergedCandidates[i];
                    double curCy = cur.Bounds.Y + cur.Bounds.Height * 0.5;
                    double gap = box.Bounds.X - (cur.Bounds.X + cur.Bounds.Width);
                    if (Math.Abs(boxCy - curCy) <= Math.Max(10.0, cur.Bounds.Height * 0.6) &&
                        gap >= -8 && gap <= 32)
                    {
                        mergeIdx = i;
                        break;
                    }
                }

                if (mergeIdx >= 0)
                {
                    var prev = mergedCandidates[mergeIdx];
                    double nx = Math.Min(prev.Bounds.X, box.Bounds.X);
                    double ny = Math.Min(prev.Bounds.Y, box.Bounds.Y);
                    double nr = Math.Max(prev.Bounds.X + prev.Bounds.Width, box.Bounds.X + box.Bounds.Width);
                    double nb = Math.Max(prev.Bounds.Y + prev.Bounds.Height, box.Bounds.Y + box.Bounds.Height);
                    mergedCandidates[mergeIdx] = (
                        $"{prev.Text} {box.Text.Trim()}".Trim(),
                        new PixelRect(nx, ny, nr - nx, nb - ny));
                }
                else
                {
                    mergedCandidates.Add((box.Text.Trim(), box.Bounds));
                }
            }

            // The true chat title is always the leftmost item(s) inside the right-pane header bar
            var orderedCandidates = mergedCandidates
                .OrderBy(c => c.Bounds.X)
                .ThenBy(c => c.Bounds.Y)
                .ToList();

            double bestScore = 0;
            string bestText = string.Empty;
            PixelRect? bestBounds = null;
            bool rejectedByPolarity = false;
            string rejectedPolarityText = string.Empty;

            foreach (var cand in orderedCandidates)
            {
                double score = ComputeStrictChatTitleSimilarity(targetName, cand.Text);
                if (score <= 0) continue;

                if (!isGroup && LooksLikeGroupHeader(cand.Text, targetName))
                {
                    rejectedByPolarity = true;
                    rejectedPolarityText = cand.Text;
                    continue;
                }

                // On the fast-path before searching, if targeting a short-named GROUP chat and the currently opened
                // header has NO trailing member count "(N)", NO ellipsis "...", and NO WeCom badge, decline the fast-path
                // so we explicitly search under the「群聊」section (guards against same-named friend vs group!).
                if (isGroup && requireGroupHint &&
                    !HasTrailingMemberCount(cand.Text) &&
                    !HasTrailingEllipsis(cand.Text) &&
                    !HasWeComBadge(cand.Text) &&
                    ExtractTitleCore(targetName).Length <= 8)
                {
                    rejectedByPolarity = true;
                    rejectedPolarityText = cand.Text;
                    continue;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestText = cand.Text;
                    bestBounds = cand.Bounds;
                }
            }

            if (bestScore >= 0.72)
            {
                return (true, bestText, bestBounds);
            }

            string actualPreview = rejectedByPolarity && !string.IsNullOrWhiteSpace(rejectedPolarityText)
                ? rejectedPolarityText
                : string.Join(" / ", orderedCandidates.Take(2).Select(x => x.Text));
            return (false, actualPreview, orderedCandidates.FirstOrDefault().Bounds);
        }

        private static OcrLineResult? LocateSendButtonInRoi(OcrRecognitionResult bottomRightOcr)
        {
            return bottomRightOcr.Lines
                .Where(l =>
                    l.Text.Trim().Equals("发送", StringComparison.Ordinal) ||
                    l.Text.Trim().Equals("Send", StringComparison.OrdinalIgnoreCase) ||
                    l.Text.Trim().Contains("发送", StringComparison.Ordinal))
                .OrderByDescending(l => l.Bounds.Y)
                .ThenByDescending(l => l.Bounds.X)
                .FirstOrDefault();
        }

        private static (int ScreenX, int ScreenY) ImageToScreen(
            Win32WindowHelper.RECT cropRect,
            OcrRecognitionResult ocr,
            double imgX,
            double imgY)
        {
            double sxRatio = ocr.ImageWidth > 0 ? (double)cropRect.Width / ocr.ImageWidth : 1.0;
            double syRatio = ocr.ImageHeight > 0 ? (double)cropRect.Height / ocr.ImageHeight : 1.0;
            int sx = cropRect.Left + (int)Math.Round(imgX * sxRatio);
            int sy = cropRect.Top + (int)Math.Round(imgY * syRatio);
            return (sx, sy);
        }

        private static string NormalizeGroupTitle(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = TrailingMemberCountRegex().Replace(raw.Trim(), string.Empty);
            // Strip WeCom external group/contact visual badges often merged by OCR (e.g. "@某某公司", "@微信", "企业微信", "外部")
            s = TrailingWeComBadgeRegex().Replace(s, string.Empty);
            s = TrailingMemberCountRegex().Replace(s.Trim(), string.Empty);
            var chars = s.Where(c => !char.IsWhiteSpace(c) && c != '\u2005' && c != '·').ToArray();
            return new string(chars).ToLowerInvariant();
        }

        private async Task<(bool Ok, string DetectedHeader)> TryLocateGroupInSessionListAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            string targetGroupName,
            bool isGroup,
            bool verifyTitle,
            int detectedDividerX,
            int slowPad,
            CancellationToken ct)
        {
            try
            {
                string targetCore = ExtractTitleCore(targetGroupName);
                if (string.IsNullOrEmpty(targetCore)) return (false, string.Empty);

                var visRect = Win32WindowHelper.GetVisibleWindowRect(hwnd, out var vr) && vr.Width >= 300 && vr.Height >= 250
                    ? vr
                    : rawRect;
                uint dpi = Win32WindowHelper.GetDpiForWindow(hwnd);
                double scale = dpi >= 96 ? dpi / 96.0 : 1.0;
                double effectiveScale = Math.Max(scale, Math.Min(visRect.Width / 1040.0, visRect.Height / 720.0));

                // Strictly bound the crop inside the LEFT chat list column (never spill into right chat pane!)
                int cropLeft = visRect.Left + (int)Math.Round(visRect.Width * 0.055);
                int cropTop = visRect.Top + Math.Clamp((int)Math.Round(74 * effectiveScale), 58, (int)Math.Round(visRect.Height * 0.12));
                int maxRight = detectedDividerX > 0
                    ? visRect.Left + Math.Max((int)Math.Round(visRect.Width * 0.22), detectedDividerX - 6)
                    : visRect.Left + (int)Math.Round(visRect.Width * 0.295);
                int cropW = Math.Clamp(maxRight - cropLeft, 120, (int)Math.Round(visRect.Width * 0.46));
                int cropH = Math.Max(200, visRect.Bottom - cropTop - 12);
                var cropRect = new Win32WindowHelper.RECT
                {
                    Left = cropLeft,
                    Top = cropTop,
                    Right = cropLeft + cropW,
                    Bottom = cropTop + cropH
                };

                for (int pass = 0; pass < 2; pass++)
                {
                    if (Win32WindowHelper.IsEscapePressed()) return (false, string.Empty);

                    using var bmp = await Task.Run(
                        () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(cropRect.Left, cropRect.Top, cropRect.Width, cropRect.Height),
                        ct);
                    var ocr = await AppServices.Ocr.RapidEngine.RecognizeAsync(bmp, ct);
                    if (ocr.Lines.Count == 0) continue;

                    OcrLineResult? bestLine = null;
                    double bestScore = 0;
                    foreach (var line in ocr.Lines)
                    {
                        string rawText = line.Text.Trim();
                        if (string.IsNullOrWhiteSpace(rawText)) continue;
                        // Skip right-aligned timestamps ("17:22", "11/20", "昨天")
                        if (line.Bounds.X > ocr.ImageWidth * 0.66 &&
                            Regex.IsMatch(rawText, @"^(\d{1,2}[:/]\d{2}|昨天|星期.|刚刚)$"))
                        {
                            continue;
                        }
                        // Skip obvious last-message preview lines unless the target itself contains those tokens
                        if (LooksLikeSessionPreviewLine(rawText, targetGroupName)) continue;

                        double score = ComputeStrictChatTitleSimilarity(targetGroupName, rawText);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestLine = line;
                        }
                    }

                    if (bestLine is not null && bestScore >= 0.74)
                    {
                        OcrVisualOverlay.ShowOcrResult(
                            cropRect, ocr, "左侧会话列表兜底定位",
                            verdictText: $"✓ 命中：{bestLine.Text.Trim()}",
                            tone: OcrVisualTone.Success,
                            matchedBounds: bestLine.Bounds,
                            matchedTag: "会话命中");
                        var (cx, cy) = ImageToScreen(
                            cropRect, ocr,
                            bestLine.Bounds.X + bestLine.Bounds.Width * 0.5,
                            bestLine.Bounds.Y + bestLine.Bounds.Height * 0.5);
                        AppServices.Logs.Info("AUTO",
                            $"左侧会话列表兜底命中「{bestLine.Text.Trim()}」(匹配分={bestScore:F2}) -> 点击 ({cx},{cy})");
                        Win32WindowHelper.LeftClickAt(cx, cy, hwnd, $"点击会话列表{(isGroup ? "群" : "私聊")}「{targetGroupName}」", skipReactivate: true);
                        await Task.Delay(320 + slowPad, ct);

                        var verifyTop = await CaptureTopBarRoiAsync(hwnd, rawRect, "会话列表兜底核验标题", ct);
                        if (verifyTop is not null)
                        {
                            var (okTitle, header, hdrBounds) = VerifyOpenedChatTitle(verifyTop, targetGroupName, isGroup);
                            if (okTitle || !verifyTitle)
                            {
                                ShowTopBarVerdict(
                                    verifyTop, "会话列表兜底核验标题",
                                    verdictText: $"✓ 标题核验通过：{header}",
                                    tone: OcrVisualTone.Success,
                                    matchedBounds: hdrBounds,
                                    matchedTag: isGroup ? "目标群" : "目标私聊");
                                return (true, header);
                            }
                            OcrVisualOverlay.AnnotateLastResult(
                                $"⚠ 点击后标题「{header}」≠「{targetGroupName}」",
                                OcrVisualTone.Warning);
                        }
                    }

                    if (pass == 0)
                    {
                        // Scroll the left session list down slightly and check once more
                        Win32WindowHelper.ScrollWheelAt(cropLeft + cropW / 2, cropTop + cropH / 2, -4);
                        await Task.Delay(260 + slowPad, ct);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("AUTO", $"左侧会话列表兜底定位异常：{ex.Message}");
            }
            return (false, string.Empty);
        }

        private async Task TypeVerifiedAtMentionAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            int inputX,
            int inputY,
            string rawAtName,
            int slowPad,
            CancellationToken ct)
        {
            string targetLabel = rawAtName.Equals("notify@all", StringComparison.OrdinalIgnoreCase)
                ? "所有人"
                : rawAtName.Trim();
            if (string.IsNullOrWhiteSpace(targetLabel)) return;

            Win32WindowHelper.SendUnicodeText("@");
            await Task.Delay(180 + slowPad / 2, ct);
            Win32WindowHelper.SendUnicodeText(targetLabel);
            await Task.Delay(260 + slowPad / 2, ct);

            // Capture ROI directly above the chat input box where WeChat pops up the @ mention candidate list
            int roiLeft = Math.Max(rawRect.Left + (int)Math.Round(rawRect.Width * 0.28), inputX - 180);
            int roiTop = Math.Max(rawRect.Top + 56, inputY - 310);
            int roiRight = Math.Min(rawRect.Right - 16, roiLeft + 440);
            int roiBottom = Math.Min(rawRect.Bottom - 20, inputY + 14);

            bool clickedPopup = false;
            if (roiRight - roiLeft >= 80 && roiBottom - roiTop >= 60)
            {
                var popupRect = new Win32WindowHelper.RECT
                {
                    Left = roiLeft,
                    Top = roiTop,
                    Right = roiRight,
                    Bottom = roiBottom
                };

                try
                {
                    using var bmp = await Task.Run(
                        () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(popupRect.Left, popupRect.Top, popupRect.Width, popupRect.Height),
                        ct);
                    var ocr = await AppServices.Ocr.RapidEngine.RecognizeAsync(bmp, ct);
                    if (ocr.Lines.Count > 0)
                    {
                        string targetNorm = NormalizeGroupTitle(targetLabel);
                        OcrLineResult? best = null;
                        double bestScore = 0;

                        // Ignore lines at the very bottom (the typed "@xxx" inside the input box itself)
                        double inputLineCutoffY = ocr.ImageHeight * 0.84;
                        foreach (var line in ocr.Lines)
                        {
                            double cyImg = line.Bounds.Y + line.Bounds.Height * 0.5;
                            if (cyImg >= inputLineCutoffY) continue;
                            string t = line.Text.Trim();
                            if (string.IsNullOrWhiteSpace(t) || t.StartsWith('@')) continue;

                            double score = ComputeGroupNameSimilarity(targetNorm, NormalizeGroupTitle(t));
                            if (score > bestScore)
                            {
                                bestScore = score;
                                best = line;
                            }
                        }

                        if (best is not null && bestScore >= 0.55)
                        {
                            OcrVisualOverlay.ShowOcrResult(
                                popupRect, ocr, "群内 @ 候选弹窗识别",
                                verdictText: $"✓ 命中 @{best.Text.Trim()}",
                                tone: OcrVisualTone.Success,
                                matchedBounds: best.Bounds,
                                matchedTag: "@成员");
                            var (cx, cy) = ImageToScreen(
                                popupRect, ocr,
                                best.Bounds.X + best.Bounds.Width * 0.5,
                                best.Bounds.Y + best.Bounds.Height * 0.5);
                            Win32WindowHelper.LeftClickAt(cx, cy, hwnd, $"OCR核验点击微信@候选「{best.Text.Trim()}」", skipReactivate: true);
                            clickedPopup = true;
                            AppServices.Logs.Success("BRIDGE-WX",
                                $"群内 @ 弹窗 OCR 核验命中「{best.Text.Trim()}」（目标=「{targetLabel}」，匹配分={bestScore:F2}）。");
                            await Task.Delay(140 + slowPad / 2, ct);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("BRIDGE-WX", $"微信 @ 弹窗 OCR 识别异常，回退回车确认：{ex.Message}");
                }
            }

            if (!clickedPopup)
            {
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                AppServices.Logs.Info("BRIDGE-WX", $"群内 @「{targetLabel}」已使用回车确认候选（未显式捕捉到独立弹窗项）。");
                await Task.Delay(120 + slowPad / 2, ct);
            }
        }

        private static bool HasTrailingMemberCount(string raw) =>
            !string.IsNullOrWhiteSpace(raw) && TrailingMemberCountRegex().IsMatch(raw.Trim());

        private static bool HasTrailingEllipsis(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string stripped = TrailingMemberCountRegex().Replace(raw.Trim(), string.Empty).Trim();
            return stripped.EndsWith("...", StringComparison.Ordinal) ||
                   stripped.EndsWith("…", StringComparison.Ordinal) ||
                   stripped.EndsWith("..", StringComparison.Ordinal);
        }

        private static bool HasWeComBadge(string raw) =>
            !string.IsNullOrWhiteSpace(raw) && TrailingWeComBadgeRegex().IsMatch(raw.Trim());

        private static bool LooksLikeSessionPreviewLine(string rawText, string targetName)
        {
            string t = rawText.Trim();
            string target = (targetName ?? string.Empty).Trim();
            if ((t.Contains('：') || t.Contains(':')) && !target.Contains('：') && !target.Contains(':')) return true;
            if ((t.Contains("[语音]", StringComparison.Ordinal) ||
                 t.Contains("[图片]", StringComparison.Ordinal) ||
                 t.Contains("[文件]", StringComparison.Ordinal) ||
                 t.Contains("[视频]", StringComparison.Ordinal) ||
                 t.Contains("[动画表情]", StringComparison.Ordinal) ||
                 t.Contains("我是\"", StringComparison.Ordinal) ||
                 t.Contains("我是“", StringComparison.Ordinal)) &&
                !target.Contains('[') && !target.Contains("我是", StringComparison.Ordinal))
            {
                return true;
            }
            if (t.StartsWith('@') && !target.StartsWith('@')) return true;
            return false;
        }

        /// <summary>
        /// Normalizes a chat title and strips emojis/punctuation so OCR-dropped emojis (e.g. "🌹热爱生活💻" -> "热爱生活")
        /// compare identically while preserving every Chinese/Latin/digit character in exact sequence.
        /// Falls back to NormalizeGroupTitle if a title consists purely of symbols/emojis.
        /// </summary>
        internal static string ExtractTitleCore(string raw)
        {
            string norm = NormalizeGroupTitle(raw);
            if (string.IsNullOrEmpty(norm)) return string.Empty;
            var sb = new System.Text.StringBuilder(norm.Length);
            foreach (var rune in norm.EnumerateRunes())
            {
                if (System.Text.Rune.IsLetterOrDigit(rune))
                {
                    sb.Append(rune.ToString());
                }
            }
            return sb.Length > 0 ? sb.ToString() : norm;
        }

        /// <summary>
        /// High-precision chat title matcher for WeChat header bars, search dropdowns, and session lists:
        /// - Exact normalized/core match -> 1.00 (handles "测试用群" vs "测试用群 (6)", "🌹热爱生活💻" vs "热爱生活")
        /// - Truncated long-title prefix ("超长群名称..." vs "超长群名称2026") -> 0.85..0.95
        /// - Rejects arbitrary substring hits inside chat sentences ("我是测试用群的Apple" vs "测试用群" -> 0.0)
        /// - Rejects distinct short names missing/adding whole characters ("测试群" vs "测试用群" -> <= 0.45)
        /// - Tolerates minor single-character OCR misreads on equal-length 4+ char titles (e.g. "测试用洋" vs "测试用群" -> 0.75).
        /// </summary>
        internal static double ComputeStrictChatTitleSimilarity(string targetRaw, string candidateRaw)
        {
            string t = ExtractTitleCore(targetRaw);
            string c = ExtractTitleCore(candidateRaw);
            if (string.IsNullOrEmpty(t) || string.IsNullOrEmpty(c)) return 0;
            if (t == c) return 1.0;

            bool candTruncated = HasTrailingEllipsis(candidateRaw);
            if (candTruncated && c.Length >= 3 && t.StartsWith(c, StringComparison.Ordinal))
            {
                return 0.86 + 0.10 * ((double)c.Length / Math.Max(1, t.Length));
            }

            // Long unnamed / multi-member group titles that WeChat truncates without OCR catching the ellipsis
            if (t.Length >= 8 && c.Length >= 5 && t.StartsWith(c, StringComparison.Ordinal))
            {
                return 0.82 + 0.12 * ((double)c.Length / t.Length);
            }

            int minLen = Math.Min(t.Length, c.Length);
            int maxLen = Math.Max(t.Length, c.Length);
            double lenRatio = (double)minLen / maxLen;

            // Reject chat sentences or wildly different lengths (e.g. "我是测试用群的apple" len 12 vs "测试用群" len 4)
            if (lenRatio < 0.65) return 0;

            int dist = ComputeLevenshteinDistance(t, c);

            // Short titles (<= 5 chars, e.g. "测试用群" vs "测试群", "Apple" vs "App", "a" vs "ab"):
            // NEVER let a missing/extra Chinese character pass as a match; allow:
            // - 1 trailing stray ASCII/icon char after a pure-CJK name (e.g. "文羽o" from adjacent mute/badge icon -> 0.85)
            // - at most 1 substitution OCR typo on 4..5 char equal-length names (e.g. "测试用洋" vs "测试用群" -> 0.75)
            if (maxLen <= 5)
            {
                if (c.Length == t.Length + 1 &&
                    c.StartsWith(t, StringComparison.Ordinal) &&
                    t.Length >= 2 &&
                    t.All(ch => ch > 127) &&
                    c[^1] <= 127)
                {
                    return 0.85;
                }
                if (t.Length != c.Length)
                {
                    return Math.Min(0.45, 1.0 - (double)dist / maxLen);
                }
                if (maxLen >= 4 && dist == 1)
                {
                    return 0.75;
                }
                return 0;
            }

            double editSim = 1.0 - (double)dist / maxLen;
            if (editSim >= 0.72)
            {
                return editSim;
            }

            return editSim * lenRatio;
        }

        private static int ComputeLevenshteinDistance(string a, string b)
        {
            int n = a.Length;
            int m = b.Length;
            if (n == 0) return m;
            if (m == 0) return n;

            var prev = new int[m + 1];
            var curr = new int[m + 1];
            for (int j = 0; j <= m; j++) prev[j] = j;

            for (int i = 1; i <= n; i++)
            {
                curr[0] = i;
                char ac = a[i - 1];
                for (int j = 1; j <= m; j++)
                {
                    int cost = ac == b[j - 1] ? 0 : 1;
                    int del = prev[j] + 1;
                    int ins = curr[j - 1] + 1;
                    int sub = prev[j - 1] + cost;
                    curr[j] = Math.Min(Math.Min(del, ins), sub);
                }
                (prev, curr) = (curr, prev);
            }
            return prev[m];
        }

        private static double ComputeGroupNameSimilarity(string targetNorm, string candidateNorm)
        {
            if (string.IsNullOrEmpty(targetNorm) || string.IsNullOrEmpty(candidateNorm)) return 0;
            if (targetNorm == candidateNorm) return 1.0;
            if (candidateNorm.Contains(targetNorm, StringComparison.Ordinal))
            {
                return 0.88 + 0.11 * ((double)targetNorm.Length / candidateNorm.Length);
            }
            if (targetNorm.Contains(candidateNorm, StringComparison.Ordinal) && candidateNorm.Length >= 2)
            {
                return 0.75 + 0.15 * ((double)candidateNorm.Length / targetNorm.Length);
            }

            var tSet = new HashSet<char>(targetNorm);
            var cSet = new HashSet<char>(candidateNorm);
            int inter = tSet.Count(cSet.Contains);
            if (inter == 0) return 0;
            double recall = (double)inter / tSet.Count;
            double precision = (double)inter / cSet.Count;
            return 2.0 * recall * precision / (recall + precision);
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

        [GeneratedRegex(@"\s*[（(\[]\s*\d+\s*[)）\]]?\s*$")]
        private static partial Regex TrailingMemberCountRegex();

        [GeneratedRegex(@"(\s*@[^\s()（）]{1,24}|\s*(企业微信|外部群?|企微))+$")]
        private static partial Regex TrailingWeComBadgeRegex();
    }
}
