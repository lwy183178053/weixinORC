using System.Diagnostics;
using Client.Models;
using Windows.Graphics;

namespace Client.Services
{
    /// <summary>
    /// Visual OCR + Win32 hardware-input RPA executor for Windows WeCom (企业微信 / WXWork 4.x &amp; 5.x).
    /// Calibrated to actual WXWork UI geometry:
    /// - Left rail (~56px): 消息 tab + bottom-left「我的企业」multi-enterprise switcher popup
    /// - Top-left search box (Ctrl+F with OCR click fallback) + dropdown (cropped past left rail to avoid nav labels)
    /// - Private &amp; group chats, shared strict title verification (same-row merging + group/private polarity + full-window escalation),
    ///   dynamic pixel-driven dropdown &amp; paste guards, plain-text group @mentions, image/video/file delivery via CF_HDROP paste, and post-send message persistence confirmation.
    /// </summary>
    public sealed class WeComAutoReplyExecutor
    {
        // Hard bottom-of-dropdown stop markers: never treat「应用提醒 / 机器人 / 功能」as stop markers
        // because WeCom contacts/apps like「我的客服」appear directly under「应用提醒」!
        private static readonly string[] DropdownStopHeaders =
        [
            "进入全局搜索", "查找所有聊天", "聊天记录", "网络搜索"
        ];

        private static readonly string[] DropdownSectionLabels =
        [
            "群聊", "客户群", "外部群", "联系人", "外部联系人", "客户", "同事", "微信联系人",
            "应用提醒", "应用", "机器人", "最常使用", "常用", "微盘", "文档", "邮件", "收藏", "日程", "会议", "功能"
        ];

        // Cache bottom-right Send/Input offsets per (IsStandalone, Width, Height, Dpi)
        private readonly record struct WeComComposerKey(bool IsStandalone, int W, int H, uint Dpi);
        private readonly record struct WeComComposerValue(int RelInputX, int RelInputY, int RelSendX, int RelSendY);
        private static readonly object WeComComposerLock = new();
        private static readonly Dictionary<WeComComposerKey, WeComComposerValue> WeComComposerCache = new();

        private static async Task<(bool Found, nint Hwnd, Win32WindowHelper.RECT Rect, double Scale, string Title)> TryAcquireStandaloneWeComWindowAsync(
            string cleanTitle,
            bool isGroup,
            string? verifyConversationId,
            int slowPad,
            CancellationToken ct)
        {
            var found = StandaloneChatWindowPool.FindExisting(ImPlatform.WeCom, cleanTitle, isGroup, verifyConversationId);
            if (found is null) return (false, 0, default, 1.0, string.Empty);

            return await ActivateStandaloneWeComHwndAsync(
                found.Value.Hwnd, cleanTitle, found.Value.Title, found.Value.ClassName,
                isGroup, verifyConversationId, slowPad, ct);
        }

        private static async Task<(bool Found, nint Hwnd, Win32WindowHelper.RECT Rect, double Scale, string Title)> ActivateStandaloneWeComHwndAsync(
            nint standaloneHwnd,
            string cleanTitle,
            string windowTitle,
            string className,
            bool isGroup,
            string? verifyConversationId,
            int slowPad,
            CancellationToken ct)
        {
            if (standaloneHwnd == nint.Zero || !Win32WindowHelper.IsWindow(standaloneHwnd))
            {
                return (false, 0, default, 1.0, string.Empty);
            }

            string? uipiErr = Win32WindowHelper.GetPrivilegeMismatchDetail(standaloneHwnd);
            if (!string.IsNullOrWhiteSpace(uipiErr))
            {
                AppServices.Logs.Warn("WECOM-RPA", $"企微独立窗权限不匹配，回退主窗口：{uipiErr.Replace("微信", "企业微信")}");
                return (false, 0, default, 1.0, string.Empty);
            }

            if (Win32WindowHelper.IsIconic(standaloneHwnd))
            {
                _ = Win32WindowHelper.ShowWindow(standaloneHwnd, Win32WindowHelper.SW_RESTORE);
                await Task.Delay(140 + slowPad / 2, ct);
            }

            bool alreadyFg = Win32WindowHelper.GetForegroundWindow() == standaloneHwnd;
            if (!alreadyFg)
            {
                _ = Win32WindowHelper.EnsureWindowTrulyActive(standaloneHwnd);
                await Task.Delay(110 + slowPad / 2, ct);
            }

            if (!Win32WindowHelper.IsWindow(standaloneHwnd) ||
                !Win32WindowHelper.IsWindowVisible(standaloneHwnd) ||
                !Win32WindowHelper.GetWindowRect(standaloneHwnd, out var curRect) ||
                curRect.Width < 300 || curRect.Height < 250)
            {
                return (false, 0, default, 1.0, string.Empty);
            }

            string liveTitle = Win32WindowHelper.GetWindowTitleText(standaloneHwnd).Trim();
            if (!WeChatWindowService.IsGenericChatWindowTitle(ImPlatform.WeCom, liveTitle) &&
                OcrTextMatcher.ComputeStrictChatTitleSimilarity(cleanTitle, liveTitle) < 0.85)
            {
                return (false, 0, default, 1.0, string.Empty);
            }

            uint dpi = Win32WindowHelper.GetDpiForWindow(standaloneHwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            string effectiveTitle = !WeChatWindowService.IsGenericChatWindowTitle(ImPlatform.WeCom, liveTitle)
                ? liveTitle
                : (string.IsNullOrWhiteSpace(windowTitle) ? cleanTitle : windowTitle);

            StandaloneChatWindowPool.TrackAndEnforceLru(
                ImPlatform.WeCom,
                standaloneHwnd,
                (verifyConversationId ?? string.Empty).Trim(),
                effectiveTitle,
                isGroup,
                AppServices.Settings.Current.RpaMaxPopoutWindows);

            AppServices.Logs.Success("WECOM-RPA",
                $"企微独立聊天窗 0.05ms 零搜索直达：「{effectiveTitle}」(0x{standaloneHwnd:X}, {className}, osTitle=「{liveTitle}」, {curRect.Width}x{curRect.Height})");
            return (true, standaloneHwnd, curRect, scale, effectiveTitle);
        }

        private static async Task<(bool Ok, nint Hwnd, Win32WindowHelper.RECT Rect, double Scale, string Error)> EnsureWeComWindowReadyAsync(
            int slowPad,
            CancellationToken ct)
        {
            var ensure = await AppServices.WeChatWindows.EnsureEnterpriseWeChatWindowReadyAsync(ct);
            if (!ensure.Success || ensure.Window is null)
            {
                return (false, 0, default, 1.0, $"未能唤起企业微信窗口：{ensure.Message}");
            }

            nint hwnd = ensure.Window.Hwnd;
            string? uipiErr = Win32WindowHelper.GetPrivilegeMismatchDetail(hwnd);
            if (!string.IsNullOrWhiteSpace(uipiErr))
            {
                return (false, 0, default, 1.0, uipiErr.Replace("微信", "企业微信"));
            }

            bool alreadyFg = Win32WindowHelper.GetForegroundWindow() == hwnd;
            bool activated = alreadyFg || Win32WindowHelper.EnsureWindowTrulyActive(hwnd);
            bool normalized = Win32WindowHelper.EnsureFixedOcrWindowLayout(
                hwnd,
                Win32WindowHelper.StandardOcrWeComLogicalWidth,
                Win32WindowHelper.StandardOcrWeComLogicalHeight);
            if (normalized)
            {
                activated = Win32WindowHelper.EnsureWindowTrulyActive(hwnd);
                await Task.Delay(200 + slowPad, ct);
            }
            else
            {
                await Task.Delay(alreadyFg ? (60 + slowPad / 2) : (220 + slowPad), ct);
            }

            if (!Win32WindowHelper.GetWindowRect(hwnd, out var rawRect) || rawRect.Width < 360 || rawRect.Height < 280)
            {
                return (false, 0, default, 1.0, "无法获取有效的企业微信窗口尺寸。");
            }

            uint dpi = Win32WindowHelper.GetDpiForWindow(hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;

            if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale))
            {
                return (false, 0, default, 1.0, "企业微信窗口未能保持在前台可见（可能已被收起到托盘或被其他窗口遮挡），已中止操作。");
            }

            AppServices.Logs.Info("WECOM-RPA",
                $"企微主窗口已就绪：PID={ensure.Window.ProcessId}, 前台={(activated ? "是" : "否")}{(normalized ? " · 已规整固定窗口" : "")}, 坐标=({rawRect.Left},{rawRect.Top}), 尺寸={rawRect.Width}x{rawRect.Height}, DPI={dpi}({scale:F2}x)");
            return (true, hwnd, rawRect, scale, string.Empty);
        }

        /// <summary>
        /// In multi-enterprise WXWork, switching workspaces swaps the live visible WeWorkWindow to a
        /// different --switch-account process/HWND and hides the previous HWND.
        /// Re-acquires the currently visible active WeWorkWindow so subsequent OCR/clicks always track the new HWND.
        /// </summary>
        private static bool TryRefreshLiveWeComWindow(
            ref nint hwnd,
            ref Win32WindowHelper.RECT rawRect,
            ref double scale,
            bool normalizeLayout = false)
        {
            var visibleWins = AppServices.WeChatWindows.EnumerateWindows(includeAllVisibleWindows: false)
                .Where(w => w.AccountType == WeChatAccountType.Enterprise && w.IsVisible && !w.IsMinimized && w.WindowRole == "主窗口")
                .OrderByDescending(w => w.IsForeground)
                .ThenByDescending(w => w.Width * w.Height)
                .ToList();

            var live = visibleWins.FirstOrDefault();
            if (live is null || !Win32WindowHelper.IsWindow(live.Hwnd))
            {
                return false;
            }

            bool changed = live.Hwnd != hwnd;
            hwnd = live.Hwnd;

            if (normalizeLayout)
            {
                if (Win32WindowHelper.EnsureFixedOcrWindowLayout(
                        hwnd,
                        Win32WindowHelper.StandardOcrWeComLogicalWidth,
                        Win32WindowHelper.StandardOcrWeComLogicalHeight))
                {
                    Thread.Sleep(160);
                }
                _ = Win32WindowHelper.EnsureWindowTrulyActive(hwnd);
            }

            if (Win32WindowHelper.GetWindowRect(hwnd, out var latestRect) && latestRect.Width >= 360 && latestRect.Height >= 280)
            {
                rawRect = latestRect;
            }
            uint dpi = Win32WindowHelper.GetDpiForWindow(hwnd);
            if (dpi > 0) scale = dpi / 96.0;

            if (changed)
            {
                AppServices.Logs.Info("WECOM-RPA",
                    $"企微多企业切换已追踪到新活动主窗：PID={live.ProcessId}, 坐标=({rawRect.Left},{rawRect.Top}), 尺寸={rawRect.Width}x{rawRect.Height}");
            }
            return true;
        }

        /// <summary>
        /// Verifies the target WXWork window is still visible, un-minimized, and genuinely owns the desktop area
        /// being inspected/clicked — automatically re-acquiring the live HWND if WXWork swapped enterprise processes,
        /// while preventing accidental OCR or clicks against our own Client.exe underneath!
        /// </summary>
        private static bool EnsureWeComWindowStillForeground(
            ref nint hwnd,
            ref Win32WindowHelper.RECT rawRect,
            ref double scale,
            bool isStandalone = false)
        {
            if (hwnd == nint.Zero || !Win32WindowHelper.IsWindow(hwnd) ||
                !Win32WindowHelper.IsWindowVisible(hwnd) || Win32WindowHelper.IsIconic(hwnd))
            {
                if (isStandalone) return false;
                if (!TryRefreshLiveWeComWindow(ref hwnd, ref rawRect, ref scale, normalizeLayout: false))
                {
                    return false;
                }
            }

            // Never automate on a WeCom login / QR security-verification screen
            string cls = Win32WindowHelper.GetWindowClassName(hwnd);
            if (cls.Equals("WeChatLogin", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("WeWorkLoginWindow", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            int cx = rawRect.Left + rawRect.Width / 2;
            int cy = rawRect.Top + rawRect.Height / 2;
            if (Win32WindowHelper.GetForegroundWindow() == hwnd &&
                Win32WindowHelper.IsPointOwnedByWindowProcess(cx, cy, hwnd))
            {
                return true;
            }

            _ = Win32WindowHelper.EnsureWindowTrulyActive(hwnd);
            Thread.Sleep(90);

            if (!Win32WindowHelper.IsWindowVisible(hwnd) || Win32WindowHelper.IsIconic(hwnd))
            {
                if (isStandalone) return false;
                if (!TryRefreshLiveWeComWindow(ref hwnd, ref rawRect, ref scale, normalizeLayout: false))
                {
                    return false;
                }
                cx = rawRect.Left + rawRect.Width / 2;
                cy = rawRect.Top + rawRect.Height / 2;
            }

            return Win32WindowHelper.IsPointOwnedByWindowProcess(cx, cy, hwnd) ||
                   Win32WindowHelper.GetForegroundWindow() == hwnd;
        }

        /// <summary>
        /// Dismisses an open WXWork popover/dropdown safely by clicking a neutral spot on WXWork's own titlebar.
        /// IMPORTANT: NEVER send VK_ESCAPE to WXWork — WXWork's default ESC shortcut closes/hides the main window to tray!
        /// </summary>
        private static void DismissWeComPopupSafely(nint hwnd, Win32WindowHelper.RECT rawRect, double scale)
        {
            if (hwnd == nint.Zero || !Win32WindowHelper.IsWindowVisible(hwnd) || Win32WindowHelper.IsIconic(hwnd))
            {
                return;
            }
            int safeX = rawRect.Left + (int)Math.Round(rawRect.Width * 0.62);
            int safeY = rawRect.Top + (int)Math.Round(16 * scale);
            if (Win32WindowHelper.IsPointOwnedByWindowProcess(safeX, safeY, hwnd))
            {
                Win32WindowHelper.LeftClickAt(safeX, safeY, hwnd, "点击企微标题栏空白处收起浮层", skipReactivate: true);
            }
        }

        /// <summary>
        /// Switches the active enterprise in WXWork by clicking the bottom-left「我的企业」building icon
        /// and OCR-clicking the target enterprise entry in the popup menu.
        /// </summary>
        public async Task<(bool Success, string Message)> SwitchEnterpriseAsync(
            string targetCorpName,
            CancellationToken ct = default)
        {
            string cleanCorp = (targetCorpName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleanCorp))
            {
                return (false, "缺少目标企业名称。");
            }
            if (!AppServices.Ocr.RapidEngine.IsAvailable)
            {
                return (false, $"OCR 不可用：{AppServices.Ocr.RapidEngine.AvailabilityNote}");
            }

            var deskStatus = WindowsSessionGuard.CheckInteractiveStatus();
            if (!deskStatus.IsInteractive) return (false, deskStatus.Message);

            var cfg = AppServices.Settings.Current;
            int slowPad = cfg.RpaSlowStableMode ? 220 : 0;
            var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeComWindowReadyAsync(slowPad, ct);
            if (!readyOk) return (false, readyErr);

            using var overlayScope = OcrRpaHelper.RpaOverlayScope.FromSettings(cfg);
            var (ok, msg, _, _, _) = await SwitchEnterpriseInWindowAsync(hwnd, rawRect, scale, cleanCorp, slowPad, ct);
            return (ok, msg);
        }

        /// <summary>
        /// Brings WXWork to foreground, switches enterprise if needed, locates and opens the target
        /// contact or group conversation (parity with personal WeChat's OpenChatSessionInWeChatAsync).
        /// </summary>
        public async Task<(bool Success, string Message)> OpenConversationAsync(
            string searchKey,
            string expectedDisplayName,
            bool isGroup,
            string? targetCorpName = null,
            CancellationToken ct = default)
        {
            string cleanKey = (searchKey ?? string.Empty).Trim();
            string cleanTitle = string.IsNullOrWhiteSpace(expectedDisplayName) ? cleanKey : expectedDisplayName.Trim();
            if (string.IsNullOrWhiteSpace(cleanKey)) return (false, "缺少目标名称。");
            if (!AppServices.Ocr.RapidEngine.IsAvailable) return (false, $"OCR 不可用：{AppServices.Ocr.RapidEngine.AvailabilityNote}");

            var deskStatus = WindowsSessionGuard.CheckInteractiveStatus();
            if (!deskStatus.IsInteractive) return (false, deskStatus.Message);

            var cfg = AppServices.Settings.Current;
            int slowPad = cfg.RpaSlowStableMode ? 220 : 0;
            using var overlayScope = OcrRpaHelper.RpaOverlayScope.FromSettings(cfg);
            using var clipScope = new OcrRpaHelper.ClipboardBackupScope(cfg.RpaRestoreClipboardAfterSend);

            try
            {
                // Step 0 (0.05ms Zero-OCR Standalone Pop-Out Fast-Path): directly activate existing standalone chat window
                var standaloneOpen = await TryAcquireStandaloneWeComWindowAsync(cleanTitle, isGroup, null, slowPad, ct);
                if (standaloneOpen.Found)
                {
                    return (true, $"已通过企微独立窗口直达「{standaloneOpen.Title}」。");
                }

                var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeComWindowReadyAsync(slowPad, ct);
                if (!readyOk) return (false, readyErr);

                var (ok, err, usedClip, _, _, _, _) = await NavigateToConversationAsync(
                    hwnd, rawRect, scale, cleanKey, cleanTitle, isGroup, targetCorpName, null, slowPad, ct);
                if (usedClip) clipScope.MarkTouched();

                return ok
                    ? (true, $"已在企业微信打开「{cleanTitle}」。")
                    : (false, err);
            }
            catch (OperationCanceledException)
            {
                return (false, "已取消打开企业微信会话。");
            }
            catch (Exception ex)
            {
                AppServices.Logs.Error("WECOM-RPA", $"打开企微会话异常：{ex.Message}");
                return (false, $"打开企微会话异常：{ex.Message}");
            }
            finally
            {
                await clipScope.RestoreAsync(delayMs: 100);
            }
        }

        public async Task<(bool Success, bool VerifiedWal, string Message)> SendMessageAsync(
            string searchKey,
            string expectedDisplayName,
            bool isGroup,
            string? text = null,
            string? filePath = null,
            IReadOnlyList<string>? atDisplayNames = null,
            string? verifyConversationId = null,
            string? targetCorpName = null,
            IReadOnlyList<string>? extraFilePaths = null,
            bool autoSend = true,
            CancellationToken ct = default,
            string? targetAccountId = null,
            IReadOnlyList<GroupAtMentionTarget>? atMentionSpecs = null)
        {
            var sw = Stopwatch.StartNew();
            string cleanKey = (searchKey ?? string.Empty).Trim();
            string cleanTitle = string.IsNullOrWhiteSpace(expectedDisplayName) ? cleanKey : expectedDisplayName.Trim();
            string rawText = (text ?? string.Empty).Trim();

            List<GroupAtMentionTarget> effectiveAtSpecs = isGroup
                ? (atMentionSpecs is { Count: > 0 }
                    ? [.. atMentionSpecs]
                    : OcrRpaHelper.BuildAtMentionSpecsFromNames(atDisplayNames))
                : [];
            List<string> publicAtLabels = effectiveAtSpecs.Select(s => s.PublicLabel).ToList();
            List<string> allAtAliases = effectiveAtSpecs
                .Where(s => s.AlternateMatchNames is { Count: > 0 })
                .SelectMany(s => s.AlternateMatchNames!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            string bodyAfterAt = effectiveAtSpecs.Count > 0
                ? OcrTextMatcher.StripLeadingAtMentionText(rawText, publicAtLabels, allAtAliases)
                : rawText;
            string cleanText = effectiveAtSpecs.Count > 0
                ? OcrTextMatcher.PrependAtMentionText(bodyAfterAt, publicAtLabels)
                : rawText;

            List<string>? alternateWalTexts = null;
            if (effectiveAtSpecs.Count > 0)
            {
                var alts = new List<string>(2);
                var altLabels = effectiveAtSpecs
                    .Select(s => s.AlternateMatchNames?.FirstOrDefault(n =>
                        !string.IsNullOrWhiteSpace(n) &&
                        !string.Equals(n, s.PublicLabel, StringComparison.OrdinalIgnoreCase)) ?? s.PublicLabel)
                    .ToList();
                string altCombined = OcrTextMatcher.PrependAtMentionText(bodyAfterAt, altLabels);
                if (!string.IsNullOrWhiteSpace(altCombined) &&
                    !string.Equals(altCombined, cleanText, StringComparison.OrdinalIgnoreCase))
                {
                    alts.Add(altCombined);
                }
                if (bodyAfterAt.Length >= 5)
                {
                    alts.Add(bodyAfterAt);
                }
                if (alts.Count > 0) alternateWalTexts = alts;
            }

            var allFiles = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath)) allFiles.Add(filePath);
            if (extraFilePaths is not null)
            {
                foreach (var fp in extraFilePaths)
                {
                    if (!string.IsNullOrWhiteSpace(fp) && File.Exists(fp) && !allFiles.Contains(fp, StringComparer.OrdinalIgnoreCase))
                    {
                        allFiles.Add(fp);
                    }
                }
            }
            bool hasFiles = allFiles.Count > 0;

            if (string.IsNullOrWhiteSpace(cleanKey)) return (false, false, "缺少目标联系人或群名称。");
            if (string.IsNullOrWhiteSpace(cleanText) && !hasFiles) return (false, false, "发送内容为空。");
            if (!AppServices.Ocr.RapidEngine.IsAvailable) return (false, false, $"OCR 不可用：{AppServices.Ocr.RapidEngine.AvailabilityNote}");

            var deskStatus = WindowsSessionGuard.CheckInteractiveStatus();
            if (!deskStatus.IsInteractive) return (false, false, deskStatus.Message);

            var cfg = AppServices.Settings.Current;
            int slowPad = cfg.RpaSlowStableMode ? 240 : 0;
            using var overlayScope = OcrRpaHelper.RpaOverlayScope.FromSettings(cfg);
            using var clipScope = new OcrRpaHelper.ClipboardBackupScope(cfg.RpaRestoreClipboardAfterSend);

            try
            {
                if (Win32WindowHelper.IsEscapePressed()) return (false, false, "用户按下 ESC 中止发送。");

                nint hwnd;
                Win32WindowHelper.RECT rawRect;
                double scale;
                bool isStandalone = false;

                // Step 0 (0.05ms Zero-OCR Standalone Pop-Out Fast-Path): reuses BOTH user-opened & auto-popped WeCom windows!
                var standaloneHit = await TryAcquireStandaloneWeComWindowAsync(cleanTitle, isGroup, verifyConversationId, slowPad, ct);
                if (standaloneHit.Found)
                {
                    hwnd = standaloneHit.Hwnd;
                    rawRect = standaloneHit.Rect;
                    scale = standaloneHit.Scale;
                    isStandalone = true;
                }
                else
                {
                    var (readyOk, mainHwnd, mainRect, mainScale, readyErr) = await EnsureWeComWindowReadyAsync(slowPad, ct);
                    if (!readyOk) return (false, false, readyErr);

                    // Step 1-2: Switch enterprise (if multi-corp) and navigate to target conversation (with optional left-list auto-popout!)
                    var (navOk, navErr, navClip, liveHwnd, liveRect, liveScale, navStandalone) = await NavigateToConversationAsync(
                        mainHwnd, mainRect, mainScale, cleanKey, cleanTitle, isGroup, targetCorpName, verifyConversationId, slowPad, ct);
                    hwnd = liveHwnd;
                    rawRect = liveRect;
                    scale = liveScale;
                    isStandalone = navStandalone;
                    if (navClip) clipScope.MarkTouched();
                    if (!navOk)
                    {
                        return (false, false, navErr);
                    }
                }

                // Step 3: Re-verify WXWork is still visible & foreground before clicking input box (never click Client.exe!)
                if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale, isStandalone))
                {
                    return (false, false, "企业微信窗口在发送前已隐藏或失去焦点，已安全中止（避免误触本工作台）。");
                }

                var (inputX, inputY, sendX, sendY, hasSendBtn) = await LocateWeComInputAndSendAsync(hwnd, rawRect, scale, ct, isStandalone);
                var inputClickDiag = Win32WindowHelper.LeftClickAt(inputX, inputY, hwnd, isStandalone ? "点击企微独立窗输入框" : "点击企微输入框", skipReactivate: true);
                if (!inputClickDiag.HitTargetProcess)
                {
                    return (false, false, "未能命中企业微信输入框（窗口可能已被关闭或被遮挡），已安全中止发送。");
                }
                // Give WXWork 5.x rich-text editor enough settle time to focus & display caret before pasting
                await Task.Delay(180 + slowPad, ct);

                bool needWalVerify = autoSend && !string.IsNullOrWhiteSpace(verifyConversationId) && (!string.IsNullOrWhiteSpace(cleanText) || hasFiles);
                long preSendMaxMsgId = 0;
                long preSendDbGen = AppServices.WeComSync.CurrentMessageDbChangeGen;
                if (needWalVerify)
                {
                    (_, preSendMaxMsgId, preSendDbGen) = await AppServices.WeComSync.CaptureDeliveryWatermarkAsync(verifyConversationId!, ct, targetAccountId);
                }

                DateTimeOffset sentWindowStartUtc = DateTimeOffset.UtcNow;

                // Step 4A: Send image/audio/video/file attachments via CF_HDROP paste
                if (hasFiles)
                {
                    foreach (string fp in allFiles)
                    {
                        clipScope.MarkTouched();
                        if (!Win32WindowHelper.SetClipboardFileDropList(fp))
                        {
                            return (false, false, $"将文件写入剪贴板失败：{fp}");
                        }
                        await Task.Delay(60, ct);
                        Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                        await Task.Delay(420 + slowPad, ct);

                        if (autoSend)
                        {
                            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                            await Task.Delay(260 + slowPad, ct);
                            if (hasSendBtn)
                            {
                                Win32WindowHelper.LeftClickAt(sendX, sendY, hwnd, "点击企微发送(媒体)", skipReactivate: true);
                                await Task.Delay(200 + slowPad, ct);
                            }
                        }
                    }
                }

                // Step 4B: Text — for group @mentions: type '@' + member name -> wait for popup -> press Enter
                // -> paste remaining body -> Send. Local DB/WAL FileSystemWatcher (Step 5) confirms persistence.
                async Task ComposeWeComTextInFocusedInputAsync()
                {
                    // Ctrl+A guarantees a clean slate (atomically replaces any stray draft and can never double-paste)
                    Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_A);
                    await Task.Delay(25, ct);

                    if (effectiveAtSpecs.Count > 0)
                    {
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_BACK);
                        await Task.Delay(35, ct);

                        var curVisRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: true);
                        _ = await OcrRpaHelper.TypeRealAtMentionsAsync(
                            hwnd,
                            curVisRect,
                            inputY,
                            scale,
                            isStandalone,
                            effectiveAtSpecs,
                            slowPad,
                            logTag: "WECOM-RPA",
                            ct: ct);

                        if (!string.IsNullOrWhiteSpace(bodyAfterAt))
                        {
                            clipScope.MarkTouched();
                            if (Win32WindowHelper.SetClipboardUnicodeText(bodyAfterAt))
                            {
                                await Task.Delay(55, ct);
                                Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                            }
                            else
                            {
                                Win32WindowHelper.SendUnicodeText(bodyAfterAt);
                            }
                            await Task.Delay(75 + slowPad / 2, ct);
                        }
                    }
                    else
                    {
                        clipScope.MarkTouched();
                        if (Win32WindowHelper.SetClipboardUnicodeText(cleanText))
                        {
                            await Task.Delay(55, ct);
                            Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                        }
                        else
                        {
                            Win32WindowHelper.SendUnicodeText(cleanText);
                        }
                        await Task.Delay(75 + slowPad / 2, ct);
                    }
                }

                if (!string.IsNullOrWhiteSpace(cleanText))
                {
                    if (hasFiles)
                    {
                        // Re-focus input box after media send so clicking Send for files never steals editor focus
                        Win32WindowHelper.LeftClickAt(inputX, inputY, hwnd, "发完媒体后重聚企微输入框", skipReactivate: true);
                        await Task.Delay(120 + slowPad, ct);
                    }

                    await ComposeWeComTextInFocusedInputAsync();

                    if (autoSend)
                    {
                        preSendDbGen = AppServices.WeComSync.CurrentMessageDbChangeGen;
                        sentWindowStartUtc = DateTimeOffset.UtcNow;
                        if (hasSendBtn)
                        {
                            Win32WindowHelper.LeftClickAt(sendX, sendY, hwnd, "点击企微发送", skipReactivate: true);
                        }
                        else
                        {
                            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                        }
                    }
                }

                if (!autoSend)
                {
                    sw.Stop();
                    AppServices.Logs.Success("WECOM-RPA", $"企微内容已粘贴至「{cleanTitle}」（人工确认模式，未自动发送，耗时 {sw.ElapsedMilliseconds} ms）。");
                    return (true, false, $"已打开企微群「{cleanTitle}」并粘贴至输入框（未自动发送，等待确认）。");
                }

                // Step 5: Unified event-driven local DB/WAL confirmation gate (wakes immediately on FileSystemWatcher
                // message persistence change, retries Send ONCE if unsent text remains in input box, and fails honestly if unpersisted!)
                bool walConfirmed = false;
                string walDetail = string.Empty;
                if (needWalVerify)
                {
                    Func<Task<bool>>? tryResendIfStuckAsync = null;
                    if (!string.IsNullOrWhiteSpace(cleanText))
                    {
                        tryResendIfStuckAsync = async () =>
                        {
                            if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale, isStandalone)) return false;

                            AppServices.Logs.Warn("WECOM-RPA", $"本地 DB 监听未检测到企微「{cleanTitle}」落库，重新聚焦并全选覆盖补发一次...");
                            Win32WindowHelper.LeftClickAt(inputX, inputY, hwnd, "DB未落库重聚企微输入框", skipReactivate: true);
                            await Task.Delay(120 + slowPad, ct);
                            await ComposeWeComTextInFocusedInputAsync();
                            if (hasSendBtn) Win32WindowHelper.LeftClickAt(sendX, sendY, hwnd, "DB未落库补发点击企微发送", skipReactivate: true);
                            else Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                            return true;
                        };
                    }

                    var (okWal, _, detailWal) = await AppServices.WeComSync.VerifyOutgoingMessageDeliveredAsync(
                        verifyConversationId!,
                        cleanText,
                        sentWindowStartUtc,
                        minExclusiveMessageId: preSendMaxMsgId,
                        initialDbChangeGen: preSendDbGen,
                        tryResendIfStuckAsync: tryResendIfStuckAsync,
                        maxWaitMs: 5000 + slowPad * 4,
                        ct: ct,
                        accountId: targetAccountId,
                        alternateExpectedTexts: alternateWalTexts);
                    walConfirmed = okWal;
                    walDetail = detailWal;

                    if (!walConfirmed)
                    {
                        sw.Stop();
                        AppServices.Logs.Warn("WECOM-RPA",
                            $"企微消息发送未通过本地聊天记录确权（目标=「{cleanTitle}」，耗时 {sw.ElapsedMilliseconds} ms）：{walDetail}");
                        return (false, false, $"企微向「{cleanTitle}」发送未确权：{walDetail}");
                    }
                }

                sw.Stop();
                AppServices.Logs.Success("WECOM-RPA",
                    $"企微消息发送完成（目标=「{cleanTitle}」，耗时 {sw.ElapsedMilliseconds} ms，WAL={(walConfirmed ? "本地DB已确权" : "免确权")}）。");
                return (true, walConfirmed, walConfirmed
                    ? $"已发送到「{cleanTitle}」（{walDetail}）。"
                    : $"已发送到「{cleanTitle}」（{sw.ElapsedMilliseconds} ms）。");
            }
            catch (OperationCanceledException)
            {
                return (false, false, "企业微信发送已取消。");
            }
            catch (Exception ex)
            {
                AppServices.Logs.Error("WECOM-RPA", $"企微发送异常：{ex.Message}");
                return (false, false, $"企业微信发送异常：{ex.Message}");
            }
            finally
            {
                await clipScope.RestoreAsync(delayMs: 100);
            }
        }

        // =========================================================================
        // Multi-Enterprise Switching & Conversation Search (Calibrated to WXWork UI)
        // =========================================================================

        private async Task<(bool Ok, string Error, bool TouchedClipboard, nint Hwnd, Win32WindowHelper.RECT Rect, double Scale, bool IsStandalone)> NavigateToConversationAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            string cleanKey,
            string cleanTitle,
            bool isGroup,
            string? targetCorpName,
            string? verifyConversationId,
            int slowPad,
            CancellationToken ct)
        {
            if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale))
            {
                return (false, "企业微信主窗口不可见或已被遮挡，已中止导航。", false, hwnd, rawRect, scale, false);
            }

            var rail = await DetectWeComLeftRailAsync(hwnd, rawRect, scale, ct);

            // Step 1: Fast Top-Bar check FIRST (strictly past ListDividerFrac) — if WXWork is ALREADY open on the target chat,
            // skip enterprise switching & searching completely!
            bool clickedMsgTab = false;
            double hdrFx = Math.Max(0.26, rail.ListDividerFrac + 0.005);
            double hdrFw = Math.Max(0.40, 1.0 - hdrFx);
            var topCap = await CaptureCropAndOcrAsync(hwnd, rawRect, hdrFx, 0.0, hdrFw, 0.16, "企微顶部快检", ct);
            if (topCap is not null)
            {
                if (LooksLikeWeComSecurityVerifyScreen(topCap.Value.Ocr))
                {
                    return (false, "检测到企业微信安全验证界面，请先在手机端完成扫码验证后再试。", false, hwnd, rawRect, scale, false);
                }

                var (alreadyIn, header) = VerifyWeComTitle(topCap.Value.Ocr, cleanTitle, isGroup, rail.ListDividerFrac);
                if (alreadyIn)
                {
                    AppServices.Logs.Info("WECOM-RPA", $"企微免搜索直达：当前会话已是「{header}」。");
                    return (true, string.Empty, false, hwnd, rawRect, scale, false);
                }

                // If WXWork is currently sitting on Contacts / Mail / Docs / Calendar / Workspace tab, switch back to「消息」first
                bool looksNonMessageTab = topCap.Value.Ocr.Lines.Any(l =>
                {
                    string t = l.Text.Trim();
                    return t.Contains("通讯录", StringComparison.Ordinal) ||
                           t.Contains("工作台", StringComparison.Ordinal) ||
                           t.Contains("我的文档", StringComparison.Ordinal) ||
                           t.Contains("收件箱", StringComparison.Ordinal);
                });
                if (looksNonMessageTab)
                {
                    AppServices.Logs.Info("WECOM-RPA", "检测到企业微信停留在非消息页签，先切回左侧「消息」主界面...");
                    await EnsureMessageTabActiveAsync(hwnd, rawRect, scale, rail.RailRightFrac, slowPad, ct);
                    clickedMsgTab = true;
                    rail = await DetectWeComLeftRailAsync(hwnd, rawRect, scale, ct);
                }
            }

            string desiredCorp = (targetCorpName ?? string.Empty).Trim();
            string activeCorp = AppServices.WeComSync.ActiveReader?.SelfCorpName ?? string.Empty;
            bool needPreSwitchCorp = !string.IsNullOrWhiteSpace(desiredCorp) &&
                                     AppServices.WeComSync.LoadedAccounts.Count > 1 &&
                                     !string.Equals(desiredCorp, activeCorp, StringComparison.OrdinalIgnoreCase);

            bool switchedCorpAlready = false;
            if (needPreSwitchCorp)
            {
                var (corpOk, corpMsg, newHwnd, newRect, newScale) = await SwitchEnterpriseInWindowAsync(
                    hwnd, rawRect, scale, desiredCorp, slowPad, ct, rail);
                hwnd = newHwnd;
                rawRect = newRect;
                scale = newScale;
                switchedCorpAlready = corpOk;
                if (!corpOk)
                {
                    AppServices.Logs.Warn("WECOM-RPA", $"预切换企业「{desiredCorp}」未命中（{corpMsg}），继续在当前企业检索。");
                    rail = await DetectWeComLeftRailAsync(hwnd, rawRect, scale, ct);
                }
                else
                {
                    rail = await DetectWeComLeftRailAsync(hwnd, rawRect, scale, ct);
                    double postSwitchFx = Math.Max(0.26, rail.ListDividerFrac + 0.005);
                    double postSwitchFw = Math.Max(0.40, 1.0 - postSwitchFx);
                    // Re-check if switching enterprise landed directly on the target chat
                    var afterSwitchTop = await CaptureCropAndOcrAsync(hwnd, rawRect, postSwitchFx, 0.0, postSwitchFw, 0.16, "切企后顶部快检", ct);
                    if (afterSwitchTop is not null && VerifyWeComTitle(afterSwitchTop.Value.Ocr, cleanTitle, isGroup, rail.ListDividerFrac).Ok)
                    {
                        return (true, string.Empty, false, hwnd, rawRect, scale, false);
                    }
                }
            }

            if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale))
            {
                return (false, "企业微信主窗口不可见或已被遮挡，已中止搜索。", false, hwnd, rawRect, scale, false);
            }

            // Ensure「单聊」or「群聊」filter in left-side「分组」rail is selected before scanning/searching
            rail = await EnsureWeComFilterSelectedAsync(hwnd, rawRect, scale, rail, isGroup, slowPad, ct);

            // Step 1.5 (Zero-Search Left-List Direct Hit + Optional Auto-Popout):
            // Active customers/groups who just messaged sit right at the top of WXWork's left chat list!
            // Scan once (~150ms); when RpaAutoPopoutActiveChats is enabled, double-click to pop out a standalone window!
            var cfg = AppServices.Settings.Current;
            bool wantAutoPopout = cfg.RpaAutoPopoutActiveChats && cfg.RpaMaxPopoutWindows > 0;
            var leftHit = await TryLocateWeComInSessionListAsync(
                hwnd, rawRect, rail, cleanTitle, isGroup, verifyConversationId, wantAutoPopout, slowPad, ct);
            if (leftHit.Ok)
            {
                return (true, string.Empty, false, leftHit.Hwnd, leftHit.Rect, leftHit.Scale, leftHit.IsStandalone);
            }

            // First search pass
            var (found, usedClip) = await SearchAndOpenInCurrentCorpAsync(
                hwnd, rawRect, scale, rail, cleanKey, cleanTitle, isGroup, slowPad, ct);
            if (found) return (true, string.Empty, usedClip, hwnd, rawRect, scale, false);

            // If target enterprise was specified and we hadn't switched yet, switch via bottom-left「我的企业」and retry once!
            if (!string.IsNullOrWhiteSpace(desiredCorp) && !switchedCorpAlready)
            {
                AppServices.Logs.Info("WECOM-RPA", $"当前企业未搜到「{cleanTitle}」，尝试通过左下角切换至企业「{desiredCorp}」...");
                var (corpOk, _, newHwnd, newRect, newScale) = await SwitchEnterpriseInWindowAsync(
                    hwnd, rawRect, scale, desiredCorp, slowPad, ct, rail);
                hwnd = newHwnd;
                rawRect = newRect;
                scale = newScale;
                if (corpOk)
                {
                    rail = await DetectWeComLeftRailAsync(hwnd, rawRect, scale, ct);
                    rail = await EnsureWeComFilterSelectedAsync(hwnd, rawRect, scale, rail, isGroup, slowPad, ct);
                    var leftHitAfterSwitch = await TryLocateWeComInSessionListAsync(
                        hwnd, rawRect, rail, cleanTitle, isGroup, verifyConversationId, wantAutoPopout, slowPad, ct);
                    if (leftHitAfterSwitch.Ok)
                    {
                        return (true, string.Empty, usedClip, leftHitAfterSwitch.Hwnd, leftHitAfterSwitch.Rect, leftHitAfterSwitch.Scale, leftHitAfterSwitch.IsStandalone);
                    }
                    var (found2, usedClip2) = await SearchAndOpenInCurrentCorpAsync(
                        hwnd, rawRect, scale, rail, cleanKey, cleanTitle, isGroup, slowPad, ct);
                    if (found2) return (true, string.Empty, usedClip || usedClip2, hwnd, rawRect, scale, false);
                }
            }
            else if (!clickedMsgTab && !Win32WindowHelper.IsEscapePressed())
            {
                // Fallback: WXWork may have been on Calendar / Meetings / Approval tab where Ctrl+F behaved differently
                AppServices.Logs.Info("WECOM-RPA", $"首次检索未命中「{cleanTitle}」，先强制切回企微「消息」页签后重试一次...");
                await EnsureMessageTabActiveAsync(hwnd, rawRect, scale, rail.RailRightFrac, slowPad, ct);
                rail = await DetectWeComLeftRailAsync(hwnd, rawRect, scale, ct);
                rail = await EnsureWeComFilterSelectedAsync(hwnd, rawRect, scale, rail, isGroup, slowPad, ct);
                var (foundRetry, usedClipRetry) = await SearchAndOpenInCurrentCorpAsync(
                    hwnd, rawRect, scale, rail, cleanKey, cleanTitle, isGroup, slowPad, ct);
                if (foundRetry) return (true, string.Empty, usedClip || usedClipRetry, hwnd, rawRect, scale, false);
            }

            DismissWeComPopupSafely(hwnd, rawRect, scale);
            return (false, $"未能在企业微信中定位「{cleanTitle}」，已中止操作。", usedClip, hwnd, rawRect, scale, false);
        }

        private static async Task<OcrRpaHelper.WeComLeftRailGeometry> DetectWeComLeftRailAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            CancellationToken ct)
        {
            var visRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: true, minWidth: 300, minHeight: 240);
            int stripW = Math.Clamp((int)Math.Ceiling(visRect.Width * 0.50), 160, visRect.Width);
            using var leftStripBmp = await Task.Run(
                () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(visRect.Left, visRect.Top, stripW, visRect.Height),
                ct);

            OcrRecognitionResult? railOcr = null;
            Win32WindowHelper.RECT railCropRect = new()
            {
                Left = visRect.Left,
                Top = visRect.Top + (int)Math.Floor(visRect.Height * 0.42),
                Right = visRect.Left + Math.Max(64, (int)Math.Ceiling(visRect.Width * 0.17)),
                Bottom = visRect.Bottom
            };

            if (AppServices.Ocr.RapidEngine.IsAvailable)
            {
                var railCap = await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                    hwnd, visRect, 0.0, 0.42, 0.17, 0.58,
                    "检测企微左侧分组栏", ct, settleDelayMs: 0, showOverlay: false, preferVisibleBounds: true);
                if (railCap is { } rc)
                {
                    railOcr = rc.Ocr;
                    railCropRect = rc.CropRect;
                }
            }

            return OcrRpaHelper.DetectWeComLeftRailFromInputs(visRect, leftStripBmp, railOcr, railCropRect, scale);
        }

        private static async Task<OcrRpaHelper.WeComLeftRailGeometry> EnsureWeComFilterSelectedAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            OcrRpaHelper.WeComLeftRailGeometry rail,
            bool isGroup,
            int slowPad,
            CancellationToken ct)
        {
            string filterLabel = isGroup ? "群聊" : "单聊";
            RectInt32? GetFilterRect(OcrRpaHelper.WeComLeftRailGeometry g) =>
                isGroup ? g.GroupChatButtonRect : g.SingleChatButtonRect;

            if (rail.IsExpanded && GetFilterRect(rail) is { } directRect)
            {
                int bx = directRect.X + directRect.Width / 2;
                int by = directRect.Y + directRect.Height / 2;
                Win32WindowHelper.LeftClickAt(bx, by, hwnd, $"点击企微左侧「{filterLabel}」分组", skipReactivate: true, humanJitter: true);
                await Task.Delay(150 + slowPad / 2, ct);
                return rail;
            }

            if (!rail.IsExpanded && rail.ExpandToggleFallbackPoint is { } expandPt)
            {
                Win32WindowHelper.LeftClickAt(expandPt.X, expandPt.Y, hwnd, "展开企微左侧分组栏", skipReactivate: true, humanJitter: true);
                await Task.Delay(240 + slowPad / 2, ct);

                double popFx = Math.Max(0.035, rail.RailRightFrac + 0.002);
                var maybePop = await CaptureCropAndOcrAsync(hwnd, rawRect, popFx, 0.36, 0.38, 0.64, "企微展开栏状态检查", ct);
                if (maybePop is { } mp &&
                    mp.Ocr.Lines.Any(l => l.Text.Contains("创建", StringComparison.Ordinal) ||
                                          l.Text.Contains("加入企业", StringComparison.Ordinal)))
                {
                    // Legacy collapsed layout opened「我的企业」popover instead of expanding rail; dismiss safely (NEVER VK_ESCAPE!)
                    DismissWeComPopupSafely(hwnd, rawRect, scale);
                    await Task.Delay(120, ct);
                }

                var refreshed = await DetectWeComLeftRailAsync(hwnd, rawRect, scale, ct);
                if (GetFilterRect(refreshed) is { } expRect)
                {
                    int bx = expRect.X + expRect.Width / 2;
                    int by = expRect.Y + expRect.Height / 2;
                    Win32WindowHelper.LeftClickAt(bx, by, hwnd, $"点击企微左侧「{filterLabel}」分组", skipReactivate: true, humanJitter: true);
                    await Task.Delay(150 + slowPad / 2, ct);
                    refreshed = await DetectWeComLeftRailAsync(hwnd, rawRect, scale, ct);
                }
                return refreshed;
            }

            return rail;
        }

        private static async Task<(bool Ok, nint Hwnd, Win32WindowHelper.RECT Rect, double Scale, bool IsStandalone)> TryLocateWeComInSessionListAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            OcrRpaHelper.WeComLeftRailGeometry rail,
            string targetTitle,
            bool isGroup,
            string? verifyConversationId,
            bool tryAutoPopout,
            int slowPad,
            CancellationToken ct)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(OcrTextMatcher.ExtractTitleCore(targetTitle)))
                {
                    return (false, hwnd, rawRect, 1.0, false);
                }

                // Crop WXWork's left chat list column dynamically past left rail (~5% collapsed or ~12.5% expanded)
                double listFx = rail.RailRightFrac + 0.004;
                double listFw = Math.Max(0.16, rail.ListDividerFrac - rail.RailRightFrac - 0.006);
                var listCap = await CaptureCropAndOcrAsync(hwnd, rawRect, listFx, 0.085, listFw, 0.88, "企微左侧会话直点快切", ct);
                if (listCap is null || listCap.Value.Ocr.Lines.Count == 0)
                {
                    return (false, hwnd, rawRect, 1.0, false);
                }

                var (ocr, cropRect) = listCap.Value;
                var rowBoxes = ocr.Lines
                    .Where(l =>
                    {
                        string t = l.Text.Trim();
                        if (string.IsNullOrWhiteSpace(t)) return false;
                        if (l.Bounds.X > ocr.ImageWidth * 0.66 && OcrTextMatcher.IsSessionTimestamp(t)) return false;
                        if (OcrTextMatcher.LooksLikeSessionPreviewLine(t, targetTitle)) return false;
                        return true;
                    })
                    .OrderBy(l => l.Bounds.Y)
                    .ThenBy(l => l.Bounds.X)
                    .ToList();

                var merged = OcrTextMatcher.MergeSameRowFragments(rowBoxes);
                (string Text, PixelRect Bounds)? bestRow = null;
                double bestScore = 0;
                foreach (var row in merged)
                {
                    if (!isGroup && OcrTextMatcher.LooksLikeGroupHeader(row.Text, targetTitle))
                    {
                        continue;
                    }
                    double score = OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetTitle, row.Text);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestRow = row;
                    }
                }

                if (bestRow is not { } hit || bestScore < 0.84)
                {
                    return (false, hwnd, rawRect, 1.0, false);
                }

                var (cx, cy) = OcrRpaHelper.ImageCenterToScreen(cropRect, ocr, hit.Bounds);
                AppServices.Logs.Info("WECOM-RPA",
                    $"企微左侧会话列表命中「{hit.Text}」(匹配分={bestScore:F2}) -> {(tryAutoPopout ? "双击弹独立窗" : "直点")} ({cx},{cy})");

                if (tryAutoPopout)
                {
                    var beforeHwnds = StandaloneChatWindowPool.SnapshotSecondaryHwnds(ImPlatform.WeCom, excludeMainHwnd: hwnd);
                    Win32WindowHelper.DoubleClickAt(cx, cy, hwnd, $"企微双击弹出独立窗「{targetTitle}」", skipReactivate: true);
                    var popped = await StandaloneChatWindowPool.WaitForNewlyPoppedWindowAsync(
                        ImPlatform.WeCom, hwnd, beforeHwnds, targetTitle, isGroup, maxWaitMs: 480 + slowPad / 2, ct);
                    if (popped is not null)
                    {
                        string resolvedTitle = WeChatWindowService.IsGenericChatWindowTitle(ImPlatform.WeCom, popped.Title)
                            ? targetTitle
                            : popped.Title;
                        var act = await ActivateStandaloneWeComHwndAsync(
                            popped.Hwnd, targetTitle, resolvedTitle, popped.ClassName,
                            isGroup, verifyConversationId, slowPad, ct);
                        if (act.Found)
                        {
                            return (true, act.Hwnd, act.Rect, act.Scale, true);
                        }
                    }
                }
                else
                {
                    Win32WindowHelper.LeftClickAt(cx, cy, hwnd, $"企微点击会话列表「{targetTitle}」", skipReactivate: true);
                    await Task.Delay(260 + slowPad, ct);
                }

                var (verified, detected) = await VerifyWeComHeaderWithEscalationAsync(
                    hwnd, rawRect, targetTitle, isGroup, rail.ListDividerFrac, "企微左侧直点核验标题", ct);
                if (verified)
                {
                    uint dpi = Win32WindowHelper.GetDpiForWindow(hwnd);
                    double sc = dpi > 0 ? dpi / 96.0 : 1.0;
                    AppServices.Logs.Success("WECOM-RPA", $"企微左侧会话直点切入「{detected}」。");
                    return (true, hwnd, rawRect, sc, false);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("WECOM-RPA", $"企微左侧会话快切跳过：{ex.Message}");
            }
            return (false, hwnd, rawRect, 1.0, false);
        }

        private async Task<(bool Success, string Message, nint Hwnd, Win32WindowHelper.RECT Rect, double Scale)> SwitchEnterpriseInWindowAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            string targetCorpName,
            int slowPad,
            CancellationToken ct,
            OcrRpaHelper.WeComLeftRailGeometry? initialRail = null)
        {
            if (Win32WindowHelper.IsEscapePressed()) return (false, "用户按下 ESC 中止。", hwnd, rawRect, scale);
            if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale)) return (false, "企业微信主窗口不可见。", hwnd, rawRect, scale);

            var rail = initialRail ?? await DetectWeComLeftRailAsync(hwnd, rawRect, scale, ct);

            static bool HasEnterprisePopoverFooter(OcrRecognitionResult ocrResult) =>
                ocrResult.Lines.Any(l =>
                    l.Text.Contains("创建", StringComparison.Ordinal) ||
                    l.Text.Contains("加入企业", StringComparison.Ordinal));

            async Task ClickMyEnterpriseInExpandedRailAsync(OcrRpaHelper.WeComLeftRailGeometry expRail)
            {
                double railWFrac = Math.Clamp(expRail.RailRightFrac + 0.02, 0.08, 0.24);
                var bottomRailCap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.0, 0.82, railWFrac, 0.18, "企微定位我的企业", ct);
                if (bottomRailCap is { } bc)
                {
                    var corpBtn = bc.Ocr.Lines.FirstOrDefault(l =>
                        l.Text.Contains("我的企业", StringComparison.Ordinal) ||
                        l.Text.Trim().Equals("企业", StringComparison.Ordinal));
                    if (corpBtn is not null)
                    {
                        var (bx, by) = OcrRpaHelper.ImageCenterToScreen(bc.CropRect, bc.Ocr, corpBtn.Bounds);
                        Win32WindowHelper.LeftClickAt(bx, by, hwnd, "点击企微展开栏「我的企业」", skipReactivate: true);
                        return;
                    }
                }

                int fbX = rawRect.Left + (int)Math.Round(rawRect.Width * Math.Max(0.025, expRail.RailRightFrac * 0.45));
                int fbY = rawRect.Bottom - (int)Math.Round(Math.Clamp(26 * scale, 14, Math.Max(14, rawRect.Height * 0.05)));
                Win32WindowHelper.LeftClickAt(fbX, fbY, hwnd, "点击企微展开栏「我的企业」(坐标)", skipReactivate: true);
            }

            (OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)? popCap = null;
            if (!rail.IsExpanded)
            {
                // In collapsed (~5%) mode, bottom-left icon may be expand-rail toggle rather than「我的企业」.
                // NEVER send VK_ESCAPE — pressing ESC in WXWork closes the main window to system tray!
                int railBtnX = rail.ExpandToggleFallbackPoint is { } ep
                    ? ep.X
                    : rawRect.Left + (int)Math.Round(Math.Clamp(24 * scale, 12, Math.Max(20, rawRect.Width * 0.04)));
                int railBtnY = rail.ExpandToggleFallbackPoint is { } ep2
                    ? ep2.Y
                    : rawRect.Bottom - (int)Math.Round(Math.Clamp(26 * scale, 14, Math.Max(20, rawRect.Height * 0.05)));

                var railClick = Win32WindowHelper.LeftClickAt(railBtnX, railBtnY, hwnd, "点击企微左下角展开或我的企业", skipReactivate: true);
                if (!railClick.HitTargetProcess)
                {
                    return (false, "点击「我的企业」未命中企业微信窗口。", hwnd, rawRect, scale);
                }
                await Task.Delay(340 + slowPad, ct);

                double popFx1 = Math.Max(0.035, rail.RailRightFrac + 0.002);
                popCap = await CaptureCropAndOcrAsync(hwnd, rawRect, popFx1, 0.36, 0.38, 0.64, "企微多企业弹窗", ct);
                bool openedPopover = popCap is { } pc1 && HasEnterprisePopoverFooter(pc1.Ocr);
                if (!openedPopover)
                {
                    var railAfterClick = await DetectWeComLeftRailAsync(hwnd, rawRect, scale, ct);
                    if (railAfterClick.IsExpanded)
                    {
                        rail = railAfterClick;
                        await ClickMyEnterpriseInExpandedRailAsync(rail);
                        await Task.Delay(340 + slowPad, ct);
                        double popFx2 = Math.Max(0.035, rail.RailRightFrac + 0.002);
                        popCap = await CaptureCropAndOcrAsync(hwnd, rawRect, popFx2, 0.36, 0.38, 0.64, "企微多企业弹窗", ct);
                    }
                }
            }
            else
            {
                await ClickMyEnterpriseInExpandedRailAsync(rail);
                await Task.Delay(340 + slowPad, ct);
                double popFx = Math.Max(0.035, rail.RailRightFrac + 0.002);
                popCap = await CaptureCropAndOcrAsync(hwnd, rawRect, popFx, 0.36, 0.38, 0.64, "企微多企业弹窗", ct);
            }

            if (popCap is null || popCap.Value.Ocr.Lines.Count == 0)
            {
                return (false, "未识别到企业切换列表弹窗。", hwnd, rawRect, scale);
            }

            var (ocr, cropRect) = popCap.Value;
            var footerLine = ocr.Lines
                .FirstOrDefault(l => l.Text.Contains("创建", StringComparison.Ordinal) ||
                                     l.Text.Contains("加入企业", StringComparison.Ordinal));
            double maxY = footerLine is not null ? footerLine.Bounds.Y - 6 : ocr.ImageHeight * 0.94;

            string normTarget = OcrTextMatcher.NormalizeCorpName(targetCorpName);
            OcrLineResult? best = null;
            double bestScore = 0;

            foreach (var line in ocr.Lines)
            {
                double cy = line.Bounds.Y + line.Bounds.Height * 0.5;
                if (cy >= maxY) continue;
                string txt = line.Text.Trim();
                if (string.IsNullOrWhiteSpace(txt)) continue;
                // Skip unread badge digits (e.g., "12", "15", "2")
                if (txt.All(char.IsDigit)) continue;

                double score = OcrTextMatcher.ComputeFuzzyTokenSimilarity(normTarget, OcrTextMatcher.NormalizeCorpName(txt));
                if (score > bestScore)
                {
                    bestScore = score;
                    best = line;
                }
            }

            if (best is null || bestScore < 0.58)
            {
                DismissWeComPopupSafely(hwnd, rawRect, scale);
                await Task.Delay(120, ct);
                return (false, $"企业列表中未找到「{targetCorpName}」。", hwnd, rawRect, scale);
            }

            var (cx, cyScreen) = OcrRpaHelper.ImageCenterToScreen(cropRect, ocr, best.Bounds);
            Win32WindowHelper.LeftClickAt(cx, cyScreen, hwnd, $"切换企业「{best.Text.Trim()}」", skipReactivate: true);
            await Task.Delay(1050 + slowPad, ct);

            // CRITICAL: Switching enterprise in multi-corp WXWork swaps the visible window to a different process/HWND
            // and hides the previous HWND! Immediately re-acquire & normalize the new active WeWorkWindow!
            _ = TryRefreshLiveWeComWindow(ref hwnd, ref rawRect, ref scale, normalizeLayout: true);
            await Task.Delay(180 + slowPad / 2, ct);

            var refreshedRail = await DetectWeComLeftRailAsync(hwnd, rawRect, scale, ct);
            // Ensure「消息」tab on left rail is active after workspace switch
            await EnsureMessageTabActiveAsync(hwnd, rawRect, scale, refreshedRail.RailRightFrac, slowPad, ct);
            AppServices.Logs.Success("WECOM-RPA", $"已切换企业微信工作空间至「{best.Text.Trim()}」。");
            return (true, $"已切换到企业「{best.Text.Trim()}」。", hwnd, rawRect, scale);
        }

        private static async Task EnsureMessageTabActiveAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            double railRightFrac,
            int slowPad,
            CancellationToken ct)
        {
            double railFw = Math.Clamp(railRightFrac + 0.025, 0.08, 0.22);
            var railCap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.0, 0.06, railFw, 0.28, "企微定位消息页签", ct);
            if (railCap is not null)
            {
                var msgLine = railCap.Value.Ocr.Lines
                    .FirstOrDefault(l => l.Text.Trim().Equals("消息", StringComparison.Ordinal));
                if (msgLine is not null)
                {
                    var (mx, my) = OcrRpaHelper.ImageCenterToScreen(railCap.Value.CropRect, railCap.Value.Ocr, msgLine.Bounds);
                    Win32WindowHelper.LeftClickAt(mx, my, hwnd, "点击企微「消息」页签", skipReactivate: true);
                    await Task.Delay(180 + slowPad / 2, ct);
                    return;
                }
            }

            // DPI & rail-aware fallback for WXWork left rail top「消息」icon (below avatar)
            int fallbackX = railRightFrac >= 0.08
                ? rawRect.Left + (int)Math.Round(rawRect.Width * Math.Max(0.03, railRightFrac * 0.45))
                : rawRect.Left + (int)Math.Round(Math.Clamp(28 * scale, 16, Math.Max(28, rawRect.Width * 0.04)));
            int fallbackY = rawRect.Top + (int)Math.Round(86 * scale);
            Win32WindowHelper.LeftClickAt(fallbackX, fallbackY, hwnd, "点击企微左侧「消息」图标(坐标兜底)", skipReactivate: true);
            await Task.Delay(180 + slowPad / 2, ct);
        }

        private async Task<(bool Found, bool TouchedClipboard)> SearchAndOpenInCurrentCorpAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            OcrRpaHelper.WeComLeftRailGeometry rail,
            string cleanKey,
            string cleanTitle,
            bool isGroup,
            int slowPad,
            CancellationToken ct)
        {
            bool touchedClipboard = false;
            var keysToTry = new List<string>(4);
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddSearchKey(string? k)
            {
                string trimmed = (k ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && seenKeys.Add(trimmed))
                {
                    keysToTry.Add(trimmed);
                }
            }
            AddSearchKey(cleanKey);
            AddSearchKey(cleanTitle);
            foreach (string fb in OcrTextMatcher.BuildSearchFallbackKeywords(cleanTitle))
            {
                AddSearchKey(fb);
            }

            double dropFx = Math.Max(0.05, rail.RailRightFrac - 0.002);
            double dropFw = Math.Min(0.58, 1.0 - dropFx);
            var searchBoxRect = new Win32WindowHelper.RECT
            {
                Left = rawRect.Left + Math.Clamp((int)Math.Floor(rawRect.Width * rail.RailRightFrac), 20, rawRect.Width - 60),
                Top = rawRect.Top + 4,
                Right = Math.Min(rawRect.Right, rawRect.Left + Math.Max((int)Math.Ceiling(rawRect.Width * rail.ListDividerFrac), (int)Math.Floor(rawRect.Width * rail.RailRightFrac) + 80)),
                Bottom = Math.Min(rawRect.Bottom, rawRect.Top + Math.Clamp((int)Math.Round(rawRect.Height * 0.09), 36, 90))
            };

            foreach (string query in keysToTry)
            {
                if (Win32WindowHelper.IsEscapePressed()) return (false, touchedClipboard);
                if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale)) return (false, touchedClipboard);

                byte[]? preCtrlFBgra = searchBoxRect.Width >= 24 && searchBoxRect.Height >= 16
                    ? Win32WindowHelper.CaptureScreenRectBgra(searchBoxRect.Left, searchBoxRect.Top, searchBoxRect.Width, searchBoxRect.Height)
                    : null;

                // Focus WXWork top-left search box via Ctrl+F (NEVER send VK_ESCAPE — ESC hides WXWork to tray!)
                Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_F);
                await Task.Delay(160 + slowPad, ct);

                bool clickedSearchBox = false;
                if (preCtrlFBgra is not null)
                {
                    byte[]? postCtrlFBgra = Win32WindowHelper.CaptureScreenRectBgra(
                        searchBoxRect.Left, searchBoxRect.Top, searchBoxRect.Width, searchBoxRect.Height);
                    int boxDiff = postCtrlFBgra is not null
                        ? OcrRpaHelper.CountDifferingPixels(preCtrlFBgra, postCtrlFBgra, threshold: 18, stopAt: 20, pixelStep: 2)
                        : 0;
                    if (boxDiff < 10)
                    {
                        await TryClickWeComSearchBoxAsync(hwnd, rawRect, rail, scale, ct);
                        await Task.Delay(100, ct);
                        clickedSearchBox = true;
                    }
                }
                else if (query != keysToTry[0])
                {
                    await TryClickWeComSearchBoxAsync(hwnd, rawRect, rail, scale, ct);
                    await Task.Delay(100, ct);
                    clickedSearchBox = true;
                }

                async Task ClearAndPasteQueryAsync()
                {
                    Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_A);
                    await Task.Delay(40, ct);
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_BACK);
                    await Task.Delay(50, ct);

                    touchedClipboard = true;
                    if (Win32WindowHelper.SetClipboardUnicodeText(query))
                    {
                        await Task.Delay(40, ct);
                        Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                    }
                    else
                    {
                        Win32WindowHelper.SendUnicodeText(query);
                    }
                }

                // Snapshot dropdown region right before pasting keyword so we react dynamically as soon as WXWork paints results!
                var dropScreenRect = new Win32WindowHelper.RECT
                {
                    Left = rawRect.Left + (int)Math.Floor(rawRect.Width * dropFx),
                    Top = rawRect.Top + (int)Math.Floor(rawRect.Height * 0.06),
                    Right = Math.Min(rawRect.Right, rawRect.Left + (int)Math.Ceiling(rawRect.Width * (dropFx + dropFw))),
                    Bottom = Math.Min(rawRect.Bottom, rawRect.Top + (int)Math.Ceiling(rawRect.Height * 0.90))
                };
                byte[]? baselineDropBgra = Win32WindowHelper.CaptureScreenRectBgra(
                    dropScreenRect.Left, dropScreenRect.Top, dropScreenRect.Width, dropScreenRect.Height);

                await ClearAndPasteQueryAsync();

                // Dynamic pixel-driven dropdown polling — cropped strictly past left rail so left nav labels
                // like「分组」「群聊」「文档」「邮件」「日程」「会议」never pollute dropdown matching!
                const int maxDynamicPolls = 4;
                OcrLineResult? matchedLine = null;
                Win32WindowHelper.RECT matchedRect = default;
                OcrRecognitionResult? matchedOcr = null;

                for (int p = 0; p < maxDynamicPolls; p++)
                {
                    int maxWaitMs = p == 0 ? (600 + slowPad) : (420 + slowPad);
                    var (visualChanged, latestBgra, _) = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                        dropScreenRect, baselineDropBgra,
                        minDiffPixels: p == 0 ? 45 : 30,
                        maxWaitMs: maxWaitMs,
                        pollIntervalMs: 35,
                        settleMs: 50,
                        pixelStep: 2,
                        ct: ct);
                    if (latestBgra is not null) baselineDropBgra = latestBgra;
                    if (Win32WindowHelper.IsEscapePressed()) return (false, touchedClipboard);

                    if (p == 0 && !visualChanged && !clickedSearchBox)
                    {
                        await TryClickWeComSearchBoxAsync(hwnd, rawRect, rail, scale, ct);
                        await Task.Delay(100, ct);
                        clickedSearchBox = true;
                        baselineDropBgra = Win32WindowHelper.CaptureScreenRectBgra(
                            dropScreenRect.Left, dropScreenRect.Top, dropScreenRect.Width, dropScreenRect.Height);
                        await ClearAndPasteQueryAsync();
                        var (_, retryBgra, _) = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                            dropScreenRect, baselineDropBgra,
                            minDiffPixels: 35,
                            maxWaitMs: 500 + slowPad,
                            pollIntervalMs: 35,
                            settleMs: 50,
                            pixelStep: 2,
                            ct: ct);
                        if (retryBgra is not null) baselineDropBgra = retryBgra;
                    }

                    var dropCap = await CaptureCropAndOcrAsync(hwnd, rawRect, dropFx, 0.06, dropFw, 0.84, $"企微搜索下拉({p + 1})", ct);
                    if (dropCap is null) continue;
                    if (LooksLikeWeComSecurityVerifyScreen(dropCap.Value.Ocr))
                    {
                        AppServices.Logs.Warn("WECOM-RPA", "检测到企业微信安全验证弹窗，立即停止自动化操作。");
                        return (false, touchedClipboard);
                    }
                    var hit = LocateTargetInWeComDropdown(dropCap.Value.Ocr, query, cleanTitle, isGroup);
                    if (hit is not null)
                    {
                        matchedLine = hit;
                        matchedOcr = dropCap.Value.Ocr;
                        matchedRect = dropCap.Value.CropRect;
                        break;
                    }
                }

                if (matchedLine is not null && matchedOcr is not null)
                {
                    var (cx, cy) = OcrRpaHelper.ImageCenterToScreen(matchedRect, matchedOcr, matchedLine.Bounds);
                    Win32WindowHelper.LeftClickAt(cx, cy, hwnd, $"点击企微目标「{cleanTitle}」", skipReactivate: true);
                    await Task.Delay(320 + slowPad, ct);

                    var (verified, detected) = await VerifyWeComHeaderWithEscalationAsync(
                        hwnd, rawRect, cleanTitle, isGroup, rail.ListDividerFrac, "企微核验标题", ct);
                    if (verified)
                    {
                        AppServices.Logs.Success("WECOM-RPA", $"企微已切换到目标会话「{detected}」。");
                        return (true, touchedClipboard);
                    }

                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                    await Task.Delay(300 + slowPad, ct);
                    var (verified2, detected2) = await VerifyWeComHeaderWithEscalationAsync(
                        hwnd, rawRect, cleanTitle, isGroup, rail.ListDividerFrac, "企微二次核验", ct);
                    if (verified2)
                    {
                        AppServices.Logs.Success("WECOM-RPA", $"企微已切换到目标会话「{detected2}」。");
                        return (true, touchedClipboard);
                    }
                }
            }

            return (false, touchedClipboard);
        }

        private static async Task<(bool Ok, string Detected)> VerifyWeComHeaderWithEscalationAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            string expectedTitle,
            bool isGroup,
            double listDividerFrac,
            string stageLabel,
            CancellationToken ct)
        {
            double fx = Math.Max(0.26, listDividerFrac + 0.005);
            double fw = Math.Max(0.40, 1.0 - fx);
            var verify = await CaptureCropAndOcrAsync(hwnd, rawRect, fx, 0.0, fw, 0.16, stageLabel, ct);
            if (verify is not null)
            {
                var (ok, header) = VerifyWeComTitle(verify.Value.Ocr, expectedTitle, isGroup, listDividerFrac);
                if (ok) return (true, header);

                // Auto-escalate once to whole-window global OCR if the cropped strip couldn't read any header
                // (e.g., user dragged WeCom's left sidebar narrower/wider than default)
                if (header.Contains("未识别", StringComparison.Ordinal))
                {
                    var fullCap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.0, 0.0, 1.0, 1.0, "企微整窗全局核验", ct);
                    if (fullCap is not null)
                    {
                        return VerifyWeComTitle(fullCap.Value.Ocr, expectedTitle, isGroup, listDividerFrac, isFullWindow: true);
                    }
                }
                return (false, header);
            }
            return (false, "(未识别到标题)");
        }

        private static async Task TryClickWeComSearchBoxAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            OcrRpaHelper.WeComLeftRailGeometry rail,
            double scale,
            CancellationToken ct)
        {
            double searchFx = rail.RailRightFrac;
            double searchFw = Math.Max(0.20, rail.ListDividerFrac - rail.RailRightFrac + 0.02);
            var cap = await CaptureCropAndOcrAsync(hwnd, rawRect, searchFx, 0.0, searchFw, 0.10, "企微定位搜索框", ct);
            if (cap is not null)
            {
                var line = cap.Value.Ocr.Lines.FirstOrDefault(l => l.Text.Contains("搜索", StringComparison.Ordinal));
                if (line is not null)
                {
                    var (sx, sy) = OcrRpaHelper.ImageCenterToScreen(cap.Value.CropRect, cap.Value.Ocr, line.Bounds);
                    Win32WindowHelper.LeftClickAt(sx, sy, hwnd, "点击企微搜索框", skipReactivate: true);
                    return;
                }
            }

            // Geometric fallback cleanly inside [RailRightFrac .. ListDividerFrac] (never inside expanded ~12.5% rail)
            double midFrac = Math.Clamp((rail.RailRightFrac + rail.ListDividerFrac) * 0.48, rail.RailRightFrac + 0.03, rail.ListDividerFrac - 0.03);
            int fallbackX = rawRect.Left + (int)Math.Round(rawRect.Width * midFrac);
            int fallbackY = rawRect.Top + (int)Math.Round(Math.Clamp(30 * scale, 18, rawRect.Height * 0.07));
            Win32WindowHelper.LeftClickAt(fallbackX, fallbackY, hwnd, "点击企微搜索框(坐标)", skipReactivate: true);
        }

        private static Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureCropAndOcrAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double fx,
            double fy,
            double fw,
            double fh,
            string label,
            CancellationToken ct) =>
            OcrRpaHelper.CaptureWindowCropAndOcrAsync(hwnd, rawRect, fx, fy, fw, fh, label, ct, settleDelayMs: 0);

        private static OcrLineResult? LocateTargetInWeComDropdown(
            OcrRecognitionResult ocr,
            string searchKey,
            string expectedTitle,
            bool isGroup)
        {
            // Skip the very top 2% where search input text may overlap the top edge of the crop
            var lines = ocr.Lines
                .Where(l => l.Bounds.Y >= ocr.ImageHeight * 0.02)
                .OrderBy(l => l.Bounds.Y)
                .ThenBy(l => l.Bounds.X)
                .ToList();

            string[] preferredSections = isGroup
                ? ["群聊", "客户群", "外部群"]
                : ["联系人", "外部联系人", "客户", "同事", "微信联系人"];

            // Only cut off below true non-conversation footers (「进入全局搜索」「查找所有聊天」「聊天记录」「网络搜索」)
            var hardStop = lines.FirstOrDefault(l =>
                DropdownStopHeaders.Any(h => l.Text.Trim().Contains(h, StringComparison.Ordinal)));
            double maxAllowedY = hardStop is not null ? hardStop.Bounds.Y - 4 : ocr.ImageHeight * 0.94;

            // Optional preferred-section band gets a ranking bonus AND enables #1-result fallback inside that confirmed section
            var prefHeader = lines.FirstOrDefault(l =>
                l.Bounds.Y < maxAllowedY &&
                preferredSections.Any(k => l.Text.Trim().Equals(k, StringComparison.Ordinal) ||
                                           (l.Text.Trim().StartsWith(k, StringComparison.Ordinal) && l.Text.Trim().Length <= k.Length + 2)));
            double prefTop = prefHeader is not null ? prefHeader.Bounds.Y + prefHeader.Bounds.Height * 0.5 : -1;
            var nextSectionAfterPref = prefHeader is not null
                ? lines.FirstOrDefault(l =>
                    l.Bounds.Y > prefHeader.Bounds.Y + 8 &&
                    l.Bounds.Y < maxAllowedY &&
                    DropdownSectionLabels.Any(s => l.Text.Trim().Equals(s, StringComparison.Ordinal)))
                : null;
            double prefBottom = nextSectionAfterPref is not null ? nextSectionAfterPref.Bounds.Y - 4 : maxAllowedY;

            static bool IsEmptySearchNotice(string t) =>
                t.Contains("无搜索结果", StringComparison.Ordinal) ||
                t.Contains("无匹配", StringComparison.Ordinal) ||
                t.Contains("未找到", StringComparison.Ordinal) ||
                t.Contains("没有找到", StringComparison.Ordinal) ||
                t.Contains("没有相关", StringComparison.Ordinal);

            var bandBoxes = lines
                .Where(l =>
                {
                    double cy = l.Bounds.Y + l.Bounds.Height * 0.5;
                    if (cy > maxAllowedY) return false;
                    string t = l.Text.Trim();
                    if (string.IsNullOrWhiteSpace(t)) return false;
                    if (DropdownSectionLabels.Any(s => t.Equals(s, StringComparison.Ordinal))) return false;
                    if (DropdownStopHeaders.Any(h => t.Contains(h, StringComparison.Ordinal))) return false;
                    if (t.StartsWith("包含", StringComparison.Ordinal)) return false;
                    if (IsEmptySearchNotice(t)) return false;
                    return true;
                })
                .OrderBy(l => l.Bounds.Y)
                .ThenBy(l => l.Bounds.X)
                .ToList();

            var mergedRows = OcrTextMatcher.MergeSameRowFragments(bandBoxes);

            OcrLineResult? bestLine = null;
            double bestWeightedScore = 0;
            double avatarRightMinX = prefHeader is not null
                ? Math.Max(ocr.ImageWidth * 0.03, prefHeader.Bounds.X + 14)
                : ocr.ImageWidth * 0.06;
            var validPreferredRows = new List<(string Text, PixelRect Bounds)>();

            foreach (var row in mergedRows)
            {
                double cy = row.Bounds.Y + row.Bounds.Height * 0.5;
                string t = row.Text.Trim();
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (OcrTextMatcher.IsUnsearchableRawWeChatId(t)) continue;
                if (IsEmptySearchNotice(t)) continue;
                if (!isGroup && OcrTextMatcher.LooksLikeGroupHeader(t, expectedTitle)) continue;

                bool inPreferred = prefHeader is not null && cy >= prefTop && cy <= prefBottom;
                if (inPreferred &&
                    row.Bounds.X >= avatarRightMinX &&
                    !OcrTextMatcher.IsPureUnreadBadgeToken(t) &&
                    !OcrTextMatcher.IsBlockedWeComNonChatTitle(t) &&
                    !(t.Length == 1 && !char.IsLetterOrDigit(t[0])))
                {
                    validPreferredRows.Add((t, row.Bounds));
                }

                string remarkPrefix = OcrTextMatcher.ExtractRemarkPrefix(t);
                double sTitle = Math.Max(
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(expectedTitle, t),
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(expectedTitle, remarkPrefix));
                double sKey = Math.Max(
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(searchKey, t),
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(searchKey, remarkPrefix));
                double baseScore = Math.Max(sTitle, sKey);
                if (baseScore < 0.70) continue;

                // Prefer results inside the dropdown popup (upper half) and preferred section
                double weighted = baseScore + (inPreferred ? 0.15 : 0.0) + (cy < ocr.ImageHeight * 0.55 ? 0.04 : 0.0);
                if (weighted > bestWeightedScore)
                {
                    bestWeightedScore = weighted;
                    bestLine = new OcrLineResult { Text = t, Bounds = row.Bounds };
                }
            }

            if (bestLine is not null)
            {
                return bestLine;
            }

            // #1-result fallback ONLY inside a confirmed preferred section (e.g.「联系人」or「群聊」)
            if (prefHeader is not null && validPreferredRows.Count > 0)
            {
                var first = validPreferredRows.OrderBy(r => r.Bounds.Y).First();
                AppServices.Logs.Info("WECOM-RPA", $"企微搜索下拉「{prefHeader.Text.Trim()}」区选取首条结果：「{first.Text}」（目标=「{expectedTitle}」）");
                return new OcrLineResult { Text = first.Text, Bounds = first.Bounds };
            }

            return null;
        }

        private static (bool Ok, string Header) VerifyWeComTitle(
            OcrRecognitionResult topOcr,
            string expectedTitle,
            bool isGroup,
            double listDividerFrac = 0.275,
            bool isFullWindow = false)
        {
            double minX = isFullWindow
                ? Math.Max(topOcr.ImageWidth * (listDividerFrac + 0.005), topOcr.ImageWidth * 0.24)
                : 0;
            double maxX = topOcr.ImageWidth * 0.88;
            double maxY = isFullWindow ? topOcr.ImageHeight * 0.14 : topOcr.ImageHeight * 0.74;

            var rawCandidates = topOcr.Lines
                .Where(l =>
                    l.Bounds.X >= minX &&
                    l.Bounds.X <= maxX &&
                    (l.Bounds.Y + l.Bounds.Height * 0.5) <= maxY &&
                    !string.IsNullOrWhiteSpace(l.Text))
                .OrderBy(l => l.Bounds.Y)
                .ThenBy(l => l.Bounds.X)
                .ToList();

            var candidates = OcrTextMatcher.MergeSameRowFragments(rawCandidates);

            double bestScore = 0;
            string bestHeader = string.Empty;
            foreach (var cand in candidates)
            {
                if (!isGroup && OcrTextMatcher.LooksLikeGroupHeader(cand.Text, expectedTitle))
                {
                    continue;
                }

                double s = OcrTextMatcher.ComputeStrictChatTitleSimilarity(expectedTitle, cand.Text);
                if (s > bestScore)
                {
                    bestScore = s;
                    bestHeader = cand.Text;
                }
            }

            if (bestScore >= 0.72)
            {
                return (true, bestHeader);
            }

            string fallback = candidates.Count > 0
                ? string.Join(" / ", candidates.Take(2).Select(c => c.Text))
                : "(未识别到标题)";
            return (false, fallback);
        }

        private static bool LooksLikeWeComSecurityVerifyScreen(OcrRecognitionResult ocr)
        {
            return ocr.Lines.Any(l =>
            {
                string t = l.Text.Trim();
                return t.Contains("安全验证", StringComparison.Ordinal) ||
                       t.Contains("设备环境异常", StringComparison.Ordinal) ||
                       t.Contains("扫码进行安全", StringComparison.Ordinal) ||
                       t.Equals("退出登录", StringComparison.Ordinal);
            });
        }

        private static async Task<(int InputX, int InputY, int SendX, int SendY, bool HasSend)> LocateWeComInputAndSendAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            CancellationToken ct,
            bool isStandalone = false)
        {
            uint dpi = Win32WindowHelper.GetDpiForWindow(hwnd);
            // Only cache standalone windows; in main windows, group chats may have the right sidebar
            // (群看板 / 群成员) open or collapsed, shifting「发送(S)」horizontally by ~160px per chat!
            if (isStandalone)
            {
                lock (WeComComposerLock)
                {
                    foreach (var kv in WeComComposerCache)
                    {
                        if (kv.Key.IsStandalone &&
                            kv.Key.Dpi == dpi &&
                            Math.Abs(kv.Key.W - rawRect.Width) <= 8 &&
                            Math.Abs(kv.Key.H - rawRect.Height) <= 8)
                        {
                            return (
                                rawRect.Left + kv.Value.RelInputX,
                                rawRect.Top + kv.Value.RelInputY,
                                rawRect.Left + kv.Value.RelSendX,
                                rawRect.Top + kv.Value.RelSendY,
                                true);
                        }
                    }
                }
            }

            // Main-window ROI spans x=0.56..1.00, y=0.80..1.00 so「发送(S)」is captured accurately whether
            // the right group sidebar is expanded (~x=0.80) or collapsed (~x=0.95).
            double fx = isStandalone ? 0.55 : 0.56;
            double fy = isStandalone ? 0.72 : 0.80;
            double fw = isStandalone ? 0.45 : 0.44;
            double fh = isStandalone ? 0.28 : 0.20;
            var cap = await CaptureCropAndOcrAsync(hwnd, rawRect, fx, fy, fw, fh, isStandalone ? "企微独立窗定位发送按钮" : "企微定位发送按钮", ct);
            if (cap is not null)
            {
                var (ocr, cropRect) = cap.Value;
                var sendLine = OcrTextMatcher.LocateSendButtonInRoi(ocr);

                if (sendLine is not null)
                {
                    var (sx, sy) = OcrRpaHelper.ImageCenterToScreen(cropRect, ocr, sendLine.Bounds);

                    // Target squarely inside WXWork 5.x's white text input box (safe even when right sidebar is expanded)
                    int ix = isStandalone
                        ? (int)Math.Round(Math.Clamp(
                            rawRect.Left + rawRect.Width * 0.40,
                            rawRect.Left + rawRect.Width * 0.12,
                            Math.Max(rawRect.Left + rawRect.Width * 0.14, sx - 45 * scale)))
                        : (int)Math.Round(Math.Clamp(
                            rawRect.Left + rawRect.Width * 0.44,
                            rawRect.Left + rawRect.Width * 0.34,
                            Math.Max(rawRect.Left + rawRect.Width * 0.35, sx - 50 * scale)));
                    int minIy = rawRect.Top + (int)Math.Round(rawRect.Height * (isStandalone ? 0.785 : 0.80));
                    int maxIy = Math.Max(minIy, sy - (int)Math.Round((isStandalone ? 34 : 26) * scale));
                    int prefIy = isStandalone
                        ? rawRect.Top + (int)Math.Round(rawRect.Height * 0.815)
                        : sy - (int)Math.Round(44 * scale);
                    int iy = Math.Clamp(prefIy, minIy, maxIy);

                    if (isStandalone)
                    {
                        lock (WeComComposerLock)
                        {
                            if (WeComComposerCache.Count >= 16) WeComComposerCache.Clear();
                            WeComComposerCache[new WeComComposerKey(true, rawRect.Width, rawRect.Height, dpi)] =
                                new WeComComposerValue(ix - rawRect.Left, iy - rawRect.Top, sx - rawRect.Left, sy - rawRect.Top);
                        }
                    }
                    return (ix, iy, sx, sy, true);
                }
            }

            return (
                rawRect.Left + (int)Math.Round(rawRect.Width * (isStandalone ? 0.40 : 0.44)),
                rawRect.Top + (int)Math.Round(rawRect.Height * (isStandalone ? 0.815 : 0.88)),
                0, 0, false);
        }
    }
}
