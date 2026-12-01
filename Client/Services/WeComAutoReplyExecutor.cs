using System.Diagnostics;
using Client.Models;

namespace Client.Services
{
    /// <summary>
    /// Visual OCR + Win32 hardware-input RPA executor for Windows WeCom (企业微信 / WXWork 4.x &amp; 5.x).
    /// Calibrated to actual WXWork UI geometry:
    /// - Left rail (~56px): 消息 tab + bottom-left「我的企业」multi-enterprise switcher popup
    /// - Top-left search box (Ctrl+F with OCR click fallback) + dropdown (cropped past left rail to avoid nav labels)
    /// - Private &amp; group chats, shared strict title verification (same-row merging + group/private polarity + full-window escalation),
    ///   dynamic pixel-driven dropdown &amp; paste guards, plain-text group @mentions, image/video/file delivery via CF_HDROP paste, and post-send message.db WAL confirmation.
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
            ref double scale)
        {
            if (hwnd == nint.Zero || !Win32WindowHelper.IsWindow(hwnd) ||
                !Win32WindowHelper.IsWindowVisible(hwnd) || Win32WindowHelper.IsIconic(hwnd))
            {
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
                var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeComWindowReadyAsync(slowPad, ct);
                if (!readyOk) return (false, readyErr);

                var (ok, err, usedClip, _, _, _) = await NavigateToConversationAsync(
                    hwnd, rawRect, scale, cleanKey, cleanTitle, isGroup, targetCorpName, slowPad, ct);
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
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            string cleanKey = (searchKey ?? string.Empty).Trim();
            string cleanTitle = string.IsNullOrWhiteSpace(expectedDisplayName) ? cleanKey : expectedDisplayName.Trim();
            string cleanText = (text ?? string.Empty).Trim();
            if (isGroup && !string.IsNullOrWhiteSpace(cleanText) && atDisplayNames is { Count: > 0 })
            {
                cleanText = OcrTextMatcher.PrependAtMentionText(cleanText, atDisplayNames);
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

                var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeComWindowReadyAsync(slowPad, ct);
                if (!readyOk) return (false, false, readyErr);

                // Step 1-2: Switch enterprise (if multi-corp) and navigate to target conversation
                // Note: switching enterprise in WXWork swaps the active process/HWND, so always consume the updated (hwnd, rawRect, scale)!
                var (navOk, navErr, navClip, liveHwnd, liveRect, liveScale) = await NavigateToConversationAsync(
                    hwnd, rawRect, scale, cleanKey, cleanTitle, isGroup, targetCorpName, slowPad, ct);
                hwnd = liveHwnd;
                rawRect = liveRect;
                scale = liveScale;
                if (navClip) clipScope.MarkTouched();
                if (!navOk)
                {
                    return (false, false, navErr);
                }

                // Step 3: Re-verify WXWork is still visible & foreground before clicking input box (never click Client.exe!)
                if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale))
                {
                    return (false, false, "企业微信主窗口在发送前已隐藏或失去焦点，已安全中止（避免误触本工作台）。");
                }

                var (inputX, inputY, sendX, sendY, hasSendBtn) = await LocateWeComInputAndSendAsync(hwnd, rawRect, scale, ct);
                var inputClickDiag = Win32WindowHelper.LeftClickAt(inputX, inputY, hwnd, "点击企微输入框", skipReactivate: true);
                if (!inputClickDiag.HitTargetProcess)
                {
                    return (false, false, "未能命中企业微信输入框（窗口可能已被关闭或被遮挡），已安全中止发送。");
                }
                // Give WXWork 5.x rich-text editor enough settle time to focus & display caret before pasting
                await Task.Delay(240 + slowPad, ct);

                bool needWalVerify = autoSend && !string.IsNullOrWhiteSpace(verifyConversationId) && (!string.IsNullOrWhiteSpace(cleanText) || hasFiles);
                long preSendMaxMsgId = 0;
                long preSendDbGen = AppServices.WeComSync.CurrentMessageDbChangeGen;
                if (needWalVerify)
                {
                    (_, preSendMaxMsgId, preSendDbGen) = await AppServices.WeComSync.CaptureDeliveryWatermarkAsync(verifyConversationId!, ct);
                }

                DateTimeOffset sentWindowStartUtc = DateTimeOffset.UtcNow;
                byte[]? prePasteCleanInputStrip = null;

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

                // Step 4B: Send text (any group @mention nicknames have already been prepended into cleanText as plain text
                // so the full message pastes atomically in one Ctrl+V with zero @-popup interference)
                if (!string.IsNullOrWhiteSpace(cleanText))
                {
                    // Pre-paste leftover guard: if unsent text is ALREADY sitting in WeCom's input box,
                    // click Send ONCE to flush it cleanly before pasting the new message!
                    if (autoSend && OcrRpaHelper.HasVisibleInkInInputBox(rawRect, inputY, scale, leftFraction: 0.28))
                    {
                        AppServices.Logs.Warn("WECOM-RPA", $"检测到企微「{cleanTitle}」输入框已有残留未发文字，先补点一次发送清空后再粘贴本次消息...");
                        if (hasSendBtn) Win32WindowHelper.LeftClickAt(sendX, sendY, hwnd, "清空残留文字点击企微发送", skipReactivate: true);
                        else Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);

                        var flushSw = Stopwatch.StartNew();
                        while (flushSw.ElapsedMilliseconds < 320 + slowPad)
                        {
                            await Task.Delay(35, ct);
                            if (!OcrRpaHelper.HasVisibleInkInInputBox(rawRect, inputY, scale, leftFraction: 0.28)) break;
                        }
                        await Task.Delay(110, ct);
                        Win32WindowHelper.LeftClickAt(inputX, inputY, hwnd, "清空残留后重聚企微输入框", skipReactivate: true);
                        await Task.Delay(120 + slowPad, ct);

                        if (needWalVerify)
                        {
                            (_, preSendMaxMsgId, preSendDbGen) = await AppServices.WeComSync.CaptureDeliveryWatermarkAsync(verifyConversationId!, ct);
                        }
                        sentWindowStartUtc = DateTimeOffset.UtcNow;
                    }

                    // Snapshot clean input box pixels right before pasting (<5ms) so we can verify text actually entered
                    prePasteCleanInputStrip = OcrRpaHelper.TryCaptureInputStripBgra(rawRect, inputY, scale, leftFraction: 0.28);

                    clipScope.MarkTouched();
                    if (Win32WindowHelper.SetClipboardUnicodeText(cleanText))
                    {
                        await Task.Delay(80, ct);
                        Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                    }
                    else
                    {
                        Win32WindowHelper.SendUnicodeText(cleanText);
                    }
                    // Dynamic paste guard: poll until WXWork renders the pasted text (typically 45~90ms instead of blind 320ms sleep);
                    // if unchanged within 360ms, re-focus input box and retry paste once!
                    bool pasteRendered = await OcrRpaHelper.WaitForInputStripChangeAsync(
                        rawRect, inputY, scale, prePasteCleanInputStrip,
                        leftFraction: 0.28, minDiffPixels: 12, maxWaitMs: 360 + slowPad, ct: ct);
                    if (!pasteRendered)
                    {
                        AppServices.Logs.Warn("WECOM-RPA", "首次粘贴后检测到企微输入框画面无变化，重新聚焦输入框并重试粘贴...");
                        int retryX = rawRect.Left + (int)Math.Round(rawRect.Width * 0.42);
                        Win32WindowHelper.LeftClickAt(retryX, inputY, hwnd, "重试聚焦企微输入框", skipReactivate: true);
                        await Task.Delay(200 + slowPad, ct);
                        byte[]? retryBefore = OcrRpaHelper.TryCaptureInputStripBgra(rawRect, inputY, scale, leftFraction: 0.28);
                        prePasteCleanInputStrip = retryBefore ?? prePasteCleanInputStrip;
                        if (Win32WindowHelper.SetClipboardUnicodeText(cleanText))
                        {
                            await Task.Delay(60, ct);
                            Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                        }
                        else
                        {
                            Win32WindowHelper.SendUnicodeText(cleanText);
                        }
                        _ = await OcrRpaHelper.WaitForInputStripChangeAsync(
                            rawRect, inputY, scale, retryBefore,
                            leftFraction: 0.28, minDiffPixels: 12, maxWaitMs: 360 + slowPad, ct: ct);
                    }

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
                // message.db* change, retries Send ONCE if unsent text remains in input box, and fails honestly if unpersisted!)
                bool walConfirmed = false;
                string walDetail = string.Empty;
                if (needWalVerify)
                {
                    Func<Task<bool>>? tryResendIfStuckAsync = null;
                    if (!string.IsNullOrWhiteSpace(cleanText))
                    {
                        tryResendIfStuckAsync = async () =>
                        {
                            if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale)) return false;
                            bool stillHasUnsent = OcrRpaHelper.HasVisibleInkInInputBox(rawRect, inputY, scale, leftFraction: 0.28);
                            if (!stillHasUnsent && prePasteCleanInputStrip is not null)
                            {
                                byte[]? curStrip = OcrRpaHelper.TryCaptureInputStripBgra(rawRect, inputY, scale, leftFraction: 0.28);
                                if (curStrip is not null &&
                                    OcrRpaHelper.CountDifferingPixels(prePasteCleanInputStrip, curStrip, threshold: 36, stopAt: 12) >= 12)
                                {
                                    stillHasUnsent = true;
                                }
                            }
                            if (!stillHasUnsent) return false;

                            AppServices.Logs.Warn("WECOM-RPA", $"首次发送后未检测到企微「{cleanTitle}」本地 DB 落库且输入框仍有未发文字，自动补点一次发送...");
                            await Task.Delay(50, ct);
                            if (hasSendBtn) Win32WindowHelper.LeftClickAt(sendX, sendY, hwnd, "未落库补点企微发送", skipReactivate: true);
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
                        ct: ct);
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
        }

        // =========================================================================
        // Multi-Enterprise Switching & Conversation Search (Calibrated to WXWork UI)
        // =========================================================================

        private async Task<(bool Ok, string Error, bool TouchedClipboard, nint Hwnd, Win32WindowHelper.RECT Rect, double Scale)> NavigateToConversationAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            string cleanKey,
            string cleanTitle,
            bool isGroup,
            string? targetCorpName,
            int slowPad,
            CancellationToken ct)
        {
            if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale))
            {
                return (false, "企业微信主窗口不可见或已被遮挡，已中止导航。", false, hwnd, rawRect, scale);
            }

            // Step 1a (UIA-First Fast-Path, ~5ms, 0 OCR): if WXWork is ALREADY open on the target chat, skip OCR & search!
            if (UiAutomationHelper.TryConfirmAlreadyInTargetChat(
                    hwnd, rawRect, cleanTitle, isGroup, requireGroupHint: false, out string uiaHeader))
            {
                AppServices.Logs.Info("WECOM-RPA", $"企微 UIA 免 OCR 直达：当前会话已是「{uiaHeader}」。");
                return (true, string.Empty, false, hwnd, rawRect, scale);
            }

            // Step 1b (RapidOCR Fallback): Fast Top-Bar check FIRST — if WXWork is ALREADY open on the target chat (even in multi-corp mode!),
            // skip enterprise switching & searching completely!
            bool clickedMsgTab = false;
            var topCap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.27, 0.0, 0.73, 0.16, "企微顶部快检", ct);
            if (topCap is not null)
            {
                if (LooksLikeWeComSecurityVerifyScreen(topCap.Value.Ocr))
                {
                    return (false, "检测到企业微信安全验证界面，请先在手机端完成扫码验证后再试。", false, hwnd, rawRect, scale);
                }

                var (alreadyIn, header) = VerifyWeComTitle(topCap.Value.Ocr, cleanTitle, isGroup);
                if (alreadyIn)
                {
                    AppServices.Logs.Info("WECOM-RPA", $"企微免搜索直达：当前会话已是「{header}」。");
                    return (true, string.Empty, false, hwnd, rawRect, scale);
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
                    await EnsureMessageTabActiveAsync(hwnd, rawRect, scale, slowPad, ct);
                    clickedMsgTab = true;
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
                    hwnd, rawRect, scale, desiredCorp, slowPad, ct);
                hwnd = newHwnd;
                rawRect = newRect;
                scale = newScale;
                switchedCorpAlready = corpOk;
                if (!corpOk)
                {
                    AppServices.Logs.Warn("WECOM-RPA", $"预切换企业「{desiredCorp}」未命中（{corpMsg}），继续在当前企业检索。");
                }
                else
                {
                    // Re-check if switching enterprise landed directly on the target chat
                    var afterSwitchTop = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.27, 0.0, 0.73, 0.16, "切企后顶部快检", ct);
                    if (afterSwitchTop is not null && VerifyWeComTitle(afterSwitchTop.Value.Ocr, cleanTitle, isGroup).Ok)
                    {
                        return (true, string.Empty, false, hwnd, rawRect, scale);
                    }
                }
            }

            if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale))
            {
                return (false, "企业微信主窗口不可见或已被遮挡，已中止搜索。", false, hwnd, rawRect, scale);
            }

            // First search pass
            var (found, usedClip) = await SearchAndOpenInCurrentCorpAsync(
                hwnd, rawRect, scale, cleanKey, cleanTitle, isGroup, slowPad, ct);
            if (found) return (true, string.Empty, usedClip, hwnd, rawRect, scale);

            // If target enterprise was specified and we hadn't switched yet, switch via bottom-left「我的企业」and retry once!
            if (!string.IsNullOrWhiteSpace(desiredCorp) && !switchedCorpAlready)
            {
                AppServices.Logs.Info("WECOM-RPA", $"当前企业未搜到「{cleanTitle}」，尝试通过左下角切换至企业「{desiredCorp}」...");
                var (corpOk, _, newHwnd, newRect, newScale) = await SwitchEnterpriseInWindowAsync(
                    hwnd, rawRect, scale, desiredCorp, slowPad, ct);
                hwnd = newHwnd;
                rawRect = newRect;
                scale = newScale;
                if (corpOk)
                {
                    var (found2, usedClip2) = await SearchAndOpenInCurrentCorpAsync(
                        hwnd, rawRect, scale, cleanKey, cleanTitle, isGroup, slowPad, ct);
                    if (found2) return (true, string.Empty, usedClip || usedClip2, hwnd, rawRect, scale);
                }
            }
            else if (!clickedMsgTab && !Win32WindowHelper.IsEscapePressed())
            {
                // Fallback: WXWork may have been on Calendar / Meetings / Approval tab where Ctrl+F behaved differently
                AppServices.Logs.Info("WECOM-RPA", $"首次检索未命中「{cleanTitle}」，先强制切回企微「消息」页签后重试一次...");
                await EnsureMessageTabActiveAsync(hwnd, rawRect, scale, slowPad, ct);
                var (foundRetry, usedClipRetry) = await SearchAndOpenInCurrentCorpAsync(
                    hwnd, rawRect, scale, cleanKey, cleanTitle, isGroup, slowPad, ct);
                if (foundRetry) return (true, string.Empty, usedClip || usedClipRetry, hwnd, rawRect, scale);
            }

            DismissWeComPopupSafely(hwnd, rawRect, scale);
            return (false, $"未能在企业微信中定位「{cleanTitle}」，已中止操作。", usedClip, hwnd, rawRect, scale);
        }

        private async Task<(bool Success, string Message, nint Hwnd, Win32WindowHelper.RECT Rect, double Scale)> SwitchEnterpriseInWindowAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            string targetCorpName,
            int slowPad,
            CancellationToken ct)
        {
            if (Win32WindowHelper.IsEscapePressed()) return (false, "用户按下 ESC 中止。", hwnd, rawRect, scale);
            if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale)) return (false, "企业微信主窗口不可见。", hwnd, rawRect, scale);

            // WXWork left rail (~56px wide): bottom-left building icon（「我的企业」）sits around x=26*scale, y=bottom-26*scale
            // NEVER send VK_ESCAPE here — pressing ESC in WXWork closes the main window to system tray!
            int railBtnX = rawRect.Left + (int)Math.Round(Math.Clamp(26 * scale, 16, Math.Max(24, rawRect.Width * 0.04)));
            int railBtnY = rawRect.Bottom - (int)Math.Round(Math.Clamp(26 * scale, 16, Math.Max(24, rawRect.Height * 0.05)));

            var railClick = Win32WindowHelper.LeftClickAt(railBtnX, railBtnY, hwnd, "点击企微左下角「我的企业」", skipReactivate: true);
            if (!railClick.HitTargetProcess)
            {
                return (false, "点击「我的企业」未命中企业微信窗口。", hwnd, rawRect, scale);
            }
            await Task.Delay(340 + slowPad, ct);

            // Popover floats right next to bottom-left rail (fx: 0.035..0.38, fy: 0.36..1.0)
            var popCap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.035, 0.36, 0.36, 0.64, "企微多企业弹窗", ct);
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

            // Ensure「消息」tab on left rail is active after workspace switch
            await EnsureMessageTabActiveAsync(hwnd, rawRect, scale, slowPad, ct);
            AppServices.Logs.Success("WECOM-RPA", $"已切换企业微信工作空间至「{best.Text.Trim()}」。");
            return (true, $"已切换到企业「{best.Text.Trim()}」。", hwnd, rawRect, scale);
        }

        private static async Task EnsureMessageTabActiveAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            int slowPad,
            CancellationToken ct)
        {
            var railCap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.0, 0.06, 0.08, 0.28, "企微定位消息页签", ct);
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

            // DPI-scaled fallback for WXWork left rail top「消息」icon (below avatar)
            int fallbackX = rawRect.Left + (int)Math.Round(Math.Clamp(28 * scale, 16, Math.Max(28, rawRect.Width * 0.04)));
            int fallbackY = rawRect.Top + (int)Math.Round(86 * scale);
            Win32WindowHelper.LeftClickAt(fallbackX, fallbackY, hwnd, "点击企微左侧「消息」图标(坐标兜底)", skipReactivate: true);
            await Task.Delay(180 + slowPad / 2, ct);
        }

        private async Task<(bool Found, bool TouchedClipboard)> SearchAndOpenInCurrentCorpAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            string cleanKey,
            string cleanTitle,
            bool isGroup,
            int slowPad,
            CancellationToken ct)
        {
            bool touchedClipboard = false;
            var keysToTry = new List<string>(2) { cleanKey };
            if (!cleanTitle.Equals(cleanKey, StringComparison.OrdinalIgnoreCase))
            {
                keysToTry.Add(cleanTitle);
            }

            foreach (string query in keysToTry)
            {
                if (Win32WindowHelper.IsEscapePressed()) return (false, touchedClipboard);
                if (!EnsureWeComWindowStillForeground(ref hwnd, ref rawRect, ref scale)) return (false, touchedClipboard);

                // Focus WXWork top-left search box directly via Ctrl+F (NEVER send VK_ESCAPE — ESC hides WXWork to tray!)
                Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_F);
                await Task.Delay(160 + slowPad, ct);

                if (query != keysToTry[0])
                {
                    await TryClickWeComSearchBoxAsync(hwnd, rawRect, scale, ct);
                    await Task.Delay(100, ct);
                }

                Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_A);
                await Task.Delay(40, ct);
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_BACK);
                await Task.Delay(50, ct);

                // Snapshot dropdown region right before pasting keyword so we react dynamically as soon as WXWork paints results!
                var dropScreenRect = new Win32WindowHelper.RECT
                {
                    Left = rawRect.Left + (int)Math.Floor(rawRect.Width * 0.05),
                    Top = rawRect.Top + (int)Math.Floor(rawRect.Height * 0.06),
                    Right = Math.Min(rawRect.Right, rawRect.Left + (int)Math.Ceiling(rawRect.Width * 0.67)),
                    Bottom = Math.Min(rawRect.Bottom, rawRect.Top + (int)Math.Ceiling(rawRect.Height * 0.90))
                };
                byte[]? baselineDropBgra = Win32WindowHelper.CaptureScreenRectBgra(
                    dropScreenRect.Left, dropScreenRect.Top, dropScreenRect.Width, dropScreenRect.Height);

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

                // Dynamic pixel-driven dropdown polling — cropped starting at fx=0.05 (past left ~56px rail) so left nav labels
                // like「邮件」「文档」「日程」「会议」never falsely trigger DropdownStopHeaders!
                const int maxDynamicPolls = 4;
                OcrLineResult? matchedLine = null;
                Win32WindowHelper.RECT matchedRect = default;
                OcrRecognitionResult? matchedOcr = null;

                for (int p = 0; p < maxDynamicPolls; p++)
                {
                    int maxWaitMs = p == 0 ? (600 + slowPad) : (420 + slowPad);
                    var (_, latestBgra, _) = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                        dropScreenRect, baselineDropBgra,
                        minDiffPixels: p == 0 ? 45 : 30,
                        maxWaitMs: maxWaitMs,
                        pollIntervalMs: 35,
                        settleMs: 50,
                        pixelStep: 2,
                        ct: ct);
                    if (latestBgra is not null) baselineDropBgra = latestBgra;
                    if (Win32WindowHelper.IsEscapePressed()) return (false, touchedClipboard);

                    // Broad capture (fx=0.05..0.67, fy=0.06..0.90) so wide overhanging dropdowns & tall lists never clip
                    var dropCap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.05, 0.06, 0.62, 0.84, $"企微搜索下拉({p + 1})", ct);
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

                    var (verified, detected) = await VerifyWeComHeaderWithEscalationAsync(hwnd, rawRect, cleanTitle, isGroup, "企微核验标题", ct);
                    if (verified)
                    {
                        AppServices.Logs.Success("WECOM-RPA", $"企微已切换到目标会话「{detected}」。");
                        return (true, touchedClipboard);
                    }

                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                    await Task.Delay(300 + slowPad, ct);
                    var (verified2, detected2) = await VerifyWeComHeaderWithEscalationAsync(hwnd, rawRect, cleanTitle, isGroup, "企微二次核验", ct);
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
            string stageLabel,
            CancellationToken ct)
        {
            var verify = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.27, 0.0, 0.73, 0.16, stageLabel, ct);
            if (verify is not null)
            {
                var (ok, header) = VerifyWeComTitle(verify.Value.Ocr, expectedTitle, isGroup);
                if (ok) return (true, header);

                // Auto-escalate once to whole-window global OCR if the cropped strip couldn't read any header
                // (e.g., user dragged WeCom's left sidebar narrower/wider than default)
                if (header.Contains("未识别", StringComparison.Ordinal))
                {
                    var fullCap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.0, 0.0, 1.0, 1.0, "企微整窗全局核验", ct);
                    if (fullCap is not null)
                    {
                        return VerifyWeComTitle(fullCap.Value.Ocr, expectedTitle, isGroup, isFullWindow: true);
                    }
                }
                return (false, header);
            }
            return (false, "(未识别到标题)");
        }

        private static async Task TryClickWeComSearchBoxAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            CancellationToken ct)
        {
            var cap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.05, 0.0, 0.26, 0.10, "企微定位搜索框", ct);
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

            // Geometric fallback matching WXWork search box position (right of ~56px rail, top ~30px)
            int fallbackX = rawRect.Left + (int)Math.Round(Math.Clamp(128 * scale, rawRect.Width * 0.09, rawRect.Width * 0.20));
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
                : ["联系人", "外部联系人", "客户", "同事", "微信联系人", "应用提醒", "机器人"];

            // Only cut off below true non-conversation footers (「进入全局搜索」「查找所有聊天」「聊天记录」「网络搜索」)
            var hardStop = lines.FirstOrDefault(l =>
                DropdownStopHeaders.Any(h => l.Text.Trim().Contains(h, StringComparison.Ordinal)));
            double maxAllowedY = hardStop is not null ? hardStop.Bounds.Y - 4 : ocr.ImageHeight * 0.94;

            // Optional preferred-section band gets a ranking bonus (never hard-excludes valid results in other sections like「应用提醒」/「最常使用」!)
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
                    return true;
                })
                .OrderBy(l => l.Bounds.Y)
                .ThenBy(l => l.Bounds.X)
                .ToList();

            var mergedRows = OcrTextMatcher.MergeSameRowFragments(bandBoxes);

            OcrLineResult? bestLine = null;
            double bestWeightedScore = 0;

            foreach (var row in mergedRows)
            {
                double cy = row.Bounds.Y + row.Bounds.Height * 0.5;
                string t = row.Text.Trim();
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (!isGroup && OcrTextMatcher.LooksLikeGroupHeader(t, expectedTitle)) continue;

                string remarkPrefix = OcrTextMatcher.ExtractRemarkPrefix(t);
                double sTitle = Math.Max(
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(expectedTitle, t),
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(expectedTitle, remarkPrefix));
                double sKey = Math.Max(
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(searchKey, t),
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(searchKey, remarkPrefix));
                double baseScore = Math.Max(sTitle, sKey);
                if (baseScore < 0.70) continue;

                bool inPreferred = prefHeader is not null && cy >= prefTop && cy <= prefBottom;
                // Prefer results inside the dropdown popup (upper half) and preferred section
                double weighted = baseScore + (inPreferred ? 0.15 : 0.0) + (cy < ocr.ImageHeight * 0.55 ? 0.04 : 0.0);
                if (weighted > bestWeightedScore)
                {
                    bestWeightedScore = weighted;
                    bestLine = new OcrLineResult { Text = t, Bounds = row.Bounds };
                }
            }

            return bestLine;
        }

        private static (bool Ok, string Header) VerifyWeComTitle(
            OcrRecognitionResult topOcr,
            string expectedTitle,
            bool isGroup,
            bool isFullWindow = false)
        {
            double minX = isFullWindow ? topOcr.ImageWidth * 0.24 : 0;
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
            CancellationToken ct)
        {
            if (UiAutomationHelper.TryLocateInputAndSendControls(
                    hwnd, rawRect, out int uInX, out int uInY, out int uSendX, out int uSendY, out bool uHasSend) &&
                uHasSend)
            {
                AppServices.Logs.Info("WECOM-RPA", $"企微 UIA 免 OCR 定位输入框({uInX},{uInY})与发送按钮({uSendX},{uSendY})。");
                return (uInX, uInY, uSendX, uSendY, true);
            }

            var cap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.65, 0.72, 0.35, 0.28, "企微定位发送按钮", ct);
            if (cap is not null)
            {
                var (ocr, cropRect) = cap.Value;
                var sendLine = OcrTextMatcher.LocateSendButtonInRoi(ocr);

                if (sendLine is not null)
                {
                    var (sx, sy) = OcrRpaHelper.ImageCenterToScreen(cropRect, ocr, sendLine.Bounds);

                    // Target squarely inside WXWork 5.x's white text input box (below the icon toolbar, above the Send row)
                    int ix = (int)Math.Round(Math.Clamp(
                        rawRect.Left + rawRect.Width * 0.56,
                        rawRect.Left + rawRect.Width * 0.42,
                        sx - 50 * scale));
                    int iy = (int)Math.Round(Math.Clamp(
                        sy - 44 * scale,
                        rawRect.Top + rawRect.Height * 0.80,
                        sy - 26 * scale));
                    return (ix, iy, sx, sy, true);
                }
            }

            return (
                rawRect.Left + (int)Math.Round(rawRect.Width * 0.56),
                rawRect.Top + (int)Math.Round(rawRect.Height * 0.88),
                0, 0, false);
        }
    }
}
