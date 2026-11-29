using System.Diagnostics;
using System.Text.RegularExpressions;
using Client.Models;

namespace Client.Services
{
    /// <summary>
    /// Visual OCR + Win32 hardware-input RPA executor for Windows WeCom (企业微信 / WXWork 4.x &amp; 5.x).
    /// Calibrated to actual WXWork UI geometry:
    /// - Left rail (~56px): 消息 tab + bottom-left「我的企业」multi-enterprise switcher popup
    /// - Top-left search box (Ctrl+F with OCR click fallback) + dropdown (cropped past left rail to avoid nav labels)
    /// - Private &amp; group chats, OCR-verified group @mentions, image/video/file delivery via CF_HDROP paste,
    ///   top-bar title verification, and post-send message.db WAL delivery confirmation.
    /// </summary>
    public sealed partial class WeComAutoReplyExecutor
    {
        private static readonly string[] DropdownStopHeaders =
        [
            "聊天记录", "功能", "微盘", "文档", "邮件", "应用", "收藏", "网络搜索", "日程", "会议"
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
            AppServices.Logs.Info("WECOM-RPA",
                $"企微主窗口已就绪：PID={ensure.Window.ProcessId}, 前台={(activated ? "是" : "否")}{(normalized ? " · 已规整固定窗口" : "")}, 坐标=({rawRect.Left},{rawRect.Top}), 尺寸={rawRect.Width}x{rawRect.Height}, DPI={dpi}({scale:F2}x)");
            return (true, hwnd, rawRect, scale, string.Empty);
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

            int slowPad = AppServices.GroupAutoReply.Config.SlowStableMode ? 220 : 0;
            var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeComWindowReadyAsync(slowPad, ct);
            if (!readyOk) return (false, readyErr);

            bool prevOverlay = ClickVisualOverlay.IsEnabled;
            ClickVisualOverlay.IsEnabled = AppServices.GroupAutoReply.Config.ShowClickOverlay;
            try
            {
                return await SwitchEnterpriseInWindowAsync(hwnd, rawRect, scale, cleanCorp, slowPad, ct);
            }
            finally
            {
                ClickVisualOverlay.IsEnabled = prevOverlay;
            }
        }

        /// <summary>
        /// Brings WXWork to foreground, switches enterprise if needed, locates and opens the target
        /// contact or group conversation (parity with personal WeChat's OpenChatInWeChatAsync).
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

            var cfg = AppServices.GroupAutoReply.Config;
            int slowPad = cfg.SlowStableMode ? 220 : 0;
            bool prevOverlay = ClickVisualOverlay.IsEnabled;
            ClickVisualOverlay.IsEnabled = cfg.ShowClickOverlay;
            string? savedClipboard = cfg.RestoreClipboardAfterSend ? Win32WindowHelper.TryGetClipboardUnicodeText() : null;
            bool touchedClipboard = false;

            try
            {
                var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeComWindowReadyAsync(slowPad, ct);
                if (!readyOk) return (false, readyErr);

                var (ok, err, usedClip) = await NavigateToConversationAsync(
                    hwnd, rawRect, scale, cleanKey, cleanTitle, isGroup, targetCorpName, slowPad, ct);
                touchedClipboard = usedClip;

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
                ClickVisualOverlay.IsEnabled = prevOverlay;
                if (touchedClipboard && cfg.RestoreClipboardAfterSend && savedClipboard is not null)
                {
                    try { _ = Win32WindowHelper.SetClipboardUnicodeText(savedClipboard); } catch { }
                }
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

            var cfg = AppServices.GroupAutoReply.Config;
            int slowPad = cfg.SlowStableMode ? 240 : 0;
            bool prevOverlay = ClickVisualOverlay.IsEnabled;
            ClickVisualOverlay.IsEnabled = cfg.ShowClickOverlay;
            string? savedClipboard = cfg.RestoreClipboardAfterSend
                ? Win32WindowHelper.TryGetClipboardUnicodeText()
                : null;
            bool touchedClipboard = false;

            try
            {
                if (Win32WindowHelper.IsEscapePressed()) return (false, false, "用户按下 ESC 中止发送。");

                var (readyOk, hwnd, rawRect, scale, readyErr) = await EnsureWeComWindowReadyAsync(slowPad, ct);
                if (!readyOk) return (false, false, readyErr);

                // Step 1-2: Switch enterprise (if multi-corp) and navigate to target conversation
                var (navOk, navErr, navClip) = await NavigateToConversationAsync(
                    hwnd, rawRect, scale, cleanKey, cleanTitle, isGroup, targetCorpName, slowPad, ct);
                if (navClip) touchedClipboard = true;
                if (!navOk)
                {
                    return (false, false, navErr);
                }

                // Step 3: Locate input box & send button
                var (inputX, inputY, sendX, sendY, hasSendBtn) = await LocateWeComInputAndSendAsync(hwnd, rawRect, scale, ct);
                Win32WindowHelper.LeftClickAt(inputX, inputY, hwnd, "点击企微输入框", skipReactivate: true);
                await Task.Delay(120 + slowPad, ct);

                DateTimeOffset sentWindowStartUtc = DateTimeOffset.UtcNow;

                // Step 4A: Send image/audio/video/file attachments via CF_HDROP paste
                if (hasFiles)
                {
                    foreach (string fp in allFiles)
                    {
                        touchedClipboard = true;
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

                // Step 4B: Send text (with optional OCR-verified @mentions in group)
                if (!string.IsNullOrWhiteSpace(cleanText))
                {
                    if (isGroup && atDisplayNames is { Count: > 0 })
                    {
                        foreach (string rawAt in atDisplayNames)
                        {
                            string atName = (rawAt ?? string.Empty).Trim();
                            if (string.IsNullOrWhiteSpace(atName)) continue;
                            await TypeVerifiedWeComAtMentionAsync(hwnd, rawRect, inputX, inputY, atName, slowPad, ct);
                        }
                    }

                    touchedClipboard = true;
                    if (Win32WindowHelper.SetClipboardUnicodeText(cleanText))
                    {
                        await Task.Delay(50, ct);
                        Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                    }
                    else
                    {
                        Win32WindowHelper.SendUnicodeText(cleanText);
                    }
                    await Task.Delay(180 + slowPad, ct);

                    if (autoSend)
                    {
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

                // Step 5: Post-send WAL confirmation in WeCom message.db
                bool walConfirmed = false;
                if (!string.IsNullOrWhiteSpace(verifyConversationId) && !string.IsNullOrWhiteSpace(cleanText))
                {
                    walConfirmed = await AppServices.WeComSync.VerifyOutgoingMessageDeliveredAsync(
                        verifyConversationId,
                        cleanText,
                        sentWindowStartUtc,
                        ct);
                }

                sw.Stop();
                AppServices.Logs.Success("WECOM-RPA",
                    $"企微消息发送完成（目标=「{cleanTitle}」，耗时 {sw.ElapsedMilliseconds} ms，WAL={(walConfirmed ? "已确权" : "已触发")}）。");
                return (true, walConfirmed, walConfirmed
                    ? $"已发送到「{cleanTitle}」（已落库确权）。"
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
                ClickVisualOverlay.IsEnabled = prevOverlay;
                if (touchedClipboard && cfg.RestoreClipboardAfterSend && savedClipboard is not null)
                {
                    try { _ = Win32WindowHelper.SetClipboardUnicodeText(savedClipboard); } catch { }
                }
            }
        }

        // =========================================================================
        // Multi-Enterprise Switching & Conversation Search (Calibrated to WXWork UI)
        // =========================================================================

        private async Task<(bool Ok, string Error, bool TouchedClipboard)> NavigateToConversationAsync(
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
            string desiredCorp = (targetCorpName ?? string.Empty).Trim();
            string activeCorp = AppServices.WeComSync.ActiveReader?.SelfCorpName ?? string.Empty;
            bool needPreSwitchCorp = !string.IsNullOrWhiteSpace(desiredCorp) &&
                                     AppServices.WeComSync.LoadedAccounts.Count > 1 &&
                                     !string.Equals(desiredCorp, activeCorp, StringComparison.OrdinalIgnoreCase);

            bool switchedCorpAlready = false;
            if (needPreSwitchCorp)
            {
                var (corpOk, corpMsg) = await SwitchEnterpriseInWindowAsync(hwnd, rawRect, scale, desiredCorp, slowPad, ct);
                switchedCorpAlready = corpOk;
                if (!corpOk)
                {
                    AppServices.Logs.Warn("WECOM-RPA", $"预切换企业「{desiredCorp}」未命中（{corpMsg}），继续在当前企业检索。");
                }
            }

            bool clickedMsgTab = false;
            // Fast check: already opened on target conversation?
            var topCap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.25, 0.0, 0.75, 0.14, "企微顶部快检", ct);
            if (topCap is not null)
            {
                var (alreadyIn, header) = VerifyWeComTitle(topCap.Value.Ocr, cleanTitle);
                if (alreadyIn)
                {
                    AppServices.Logs.Info("WECOM-RPA", $"企微免搜索直达：当前会话已是「{header}」。");
                    return (true, string.Empty, false);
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

            // First search pass
            var (found, usedClip) = await SearchAndOpenInCurrentCorpAsync(
                hwnd, rawRect, scale, cleanKey, cleanTitle, isGroup, slowPad, ct);
            if (found) return (true, string.Empty, usedClip);

            // If target enterprise was specified and we hadn't switched yet, switch via bottom-left「我的企业」and retry once!
            if (!string.IsNullOrWhiteSpace(desiredCorp) && !switchedCorpAlready)
            {
                AppServices.Logs.Info("WECOM-RPA", $"当前企业未搜到「{cleanTitle}」，尝试通过左下角切换至企业「{desiredCorp}」...");
                var (corpOk, _) = await SwitchEnterpriseInWindowAsync(hwnd, rawRect, scale, desiredCorp, slowPad, ct);
                if (corpOk)
                {
                    var (found2, usedClip2) = await SearchAndOpenInCurrentCorpAsync(
                        hwnd, rawRect, scale, cleanKey, cleanTitle, isGroup, slowPad, ct);
                    if (found2) return (true, string.Empty, usedClip || usedClip2);
                }
            }
            else if (!clickedMsgTab && !Win32WindowHelper.IsEscapePressed())
            {
                // Fallback: WXWork may have been on Calendar / Meetings / Approval tab where Ctrl+F behaved differently
                AppServices.Logs.Info("WECOM-RPA", $"首次检索未命中「{cleanTitle}」，先强制切回企微「消息」页签后重试一次...");
                await EnsureMessageTabActiveAsync(hwnd, rawRect, scale, slowPad, ct);
                var (foundRetry, usedClipRetry) = await SearchAndOpenInCurrentCorpAsync(
                    hwnd, rawRect, scale, cleanKey, cleanTitle, isGroup, slowPad, ct);
                if (foundRetry) return (true, string.Empty, usedClip || usedClipRetry);
            }

            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
            return (false, $"未能在企业微信中定位「{cleanTitle}」，已中止操作。", usedClip);
        }

        private async Task<(bool Success, string Message)> SwitchEnterpriseInWindowAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            string targetCorpName,
            int slowPad,
            CancellationToken ct)
        {
            if (Win32WindowHelper.IsEscapePressed()) return (false, "用户按下 ESC 中止。");

            // WXWork left rail (~56px wide): bottom-left building icon（「我的企业」）sits around x=26*scale, y=bottom-26*scale
            int railBtnX = rawRect.Left + (int)Math.Round(Math.Clamp(26 * scale, 16, Math.Max(24, rawRect.Width * 0.04)));
            int railBtnY = rawRect.Bottom - (int)Math.Round(Math.Clamp(26 * scale, 16, Math.Max(24, rawRect.Height * 0.05)));

            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
            await Task.Delay(100 + slowPad / 2, ct);
            Win32WindowHelper.LeftClickAt(railBtnX, railBtnY, hwnd, "点击企微左下角「我的企业」", skipReactivate: true);
            await Task.Delay(340 + slowPad, ct);

            // Popover floats right next to bottom-left rail (fx: 0.035..0.38, fy: 0.36..1.0)
            var popCap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.035, 0.36, 0.36, 0.64, "企微多企业弹窗", ct);
            if (popCap is null || popCap.Value.Ocr.Lines.Count == 0)
            {
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                return (false, "未识别到企业切换列表弹窗。");
            }

            var (ocr, cropRect) = popCap.Value;
            var footerLine = ocr.Lines
                .FirstOrDefault(l => l.Text.Contains("创建", StringComparison.Ordinal) ||
                                     l.Text.Contains("加入企业", StringComparison.Ordinal));
            double maxY = footerLine is not null ? footerLine.Bounds.Y - 6 : ocr.ImageHeight * 0.94;

            string normTarget = NormalizeCorpName(targetCorpName);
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

                double score = ComputeSimilarity(normTarget, NormalizeCorpName(txt));
                if (score > bestScore)
                {
                    bestScore = score;
                    best = line;
                }
            }

            if (best is null || bestScore < 0.58)
            {
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                return (false, $"企业列表中未找到「{targetCorpName}」。");
            }

            var (cx, cyScreen) = ImageToScreen(
                cropRect, ocr,
                best.Bounds.X + best.Bounds.Width * 0.5,
                best.Bounds.Y + best.Bounds.Height * 0.5);
            Win32WindowHelper.LeftClickAt(cx, cyScreen, hwnd, $"切换企业「{best.Text.Trim()}」", skipReactivate: true);
            await Task.Delay(1050 + slowPad, ct);

            // Ensure「消息」tab on left rail is active after workspace switch
            await EnsureMessageTabActiveAsync(hwnd, rawRect, scale, slowPad, ct);
            AppServices.Logs.Success("WECOM-RPA", $"已切换企业微信工作空间至「{best.Text.Trim()}」。");
            return (true, $"已切换到企业「{best.Text.Trim()}」。");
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
                    var (mx, my) = ImageToScreen(
                        railCap.Value.CropRect, railCap.Value.Ocr,
                        msgLine.Bounds.X + msgLine.Bounds.Width * 0.5,
                        msgLine.Bounds.Y + msgLine.Bounds.Height * 0.5);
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

                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                await Task.Delay(110 + slowPad, ct);

                // Focus WXWork top-left search box: try Ctrl+F first; if second query, also click top search box directly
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

                // Poll search dropdown — cropped starting at fx=0.05 (past left ~56px rail) so left nav labels
                // like「邮件」「文档」「日程」「会议」never falsely trigger DropdownStopHeaders!
                int[] polls = [260, 320, 420, 520];
                OcrLineResult? matchedLine = null;
                Win32WindowHelper.RECT matchedRect = default;
                OcrRecognitionResult? matchedOcr = null;

                for (int p = 0; p < polls.Length; p++)
                {
                    await Task.Delay(polls[p] + slowPad, ct);
                    if (Win32WindowHelper.IsEscapePressed()) return (false, touchedClipboard);

                    var dropCap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.05, 0.06, 0.46, 0.76, $"企微搜索下拉({p + 1})", ct);
                    if (dropCap is null) continue;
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
                    var (cx, cy) = ImageToScreen(
                        matchedRect, matchedOcr,
                        matchedLine.Bounds.X + matchedLine.Bounds.Width * 0.5,
                        matchedLine.Bounds.Y + matchedLine.Bounds.Height * 0.5);
                    Win32WindowHelper.LeftClickAt(cx, cy, hwnd, $"点击企微目标「{cleanTitle}」", skipReactivate: true);
                    await Task.Delay(320 + slowPad, ct);

                    var verify = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.25, 0.0, 0.75, 0.14, "企微核验标题", ct);
                    if (verify is not null)
                    {
                        var (okTitle, detected) = VerifyWeComTitle(verify.Value.Ocr, cleanTitle);
                        if (okTitle)
                        {
                            AppServices.Logs.Success("WECOM-RPA", $"企微已切换到目标会话「{detected}」。");
                            return (true, touchedClipboard);
                        }
                    }

                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                    await Task.Delay(300 + slowPad, ct);
                    var verify2 = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.25, 0.0, 0.75, 0.14, "企微二次核验", ct);
                    if (verify2 is not null && VerifyWeComTitle(verify2.Value.Ocr, cleanTitle).Ok)
                    {
                        return (true, touchedClipboard);
                    }
                }
            }

            return (false, touchedClipboard);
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
                    var (sx, sy) = ImageToScreen(
                        cap.Value.CropRect, cap.Value.Ocr,
                        line.Bounds.X + line.Bounds.Width * 0.5,
                        line.Bounds.Y + line.Bounds.Height * 0.5);
                    Win32WindowHelper.LeftClickAt(sx, sy, hwnd, "点击企微搜索框", skipReactivate: true);
                    return;
                }
            }

            // Geometric fallback matching WXWork search box position (right of ~56px rail, top ~30px)
            int fallbackX = rawRect.Left + (int)Math.Round(Math.Clamp(128 * scale, rawRect.Width * 0.09, rawRect.Width * 0.20));
            int fallbackY = rawRect.Top + (int)Math.Round(Math.Clamp(30 * scale, 18, rawRect.Height * 0.07));
            Win32WindowHelper.LeftClickAt(fallbackX, fallbackY, hwnd, "点击企微搜索框(坐标)", skipReactivate: true);
        }

        private static async Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureCropAndOcrAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double fx,
            double fy,
            double fw,
            double fh,
            string label,
            CancellationToken ct)
        {
            ClickVisualOverlay.HideImmediately();
            await Task.Delay(35, ct);
            if (Win32WindowHelper.GetWindowRect(hwnd, out var cur) && cur.Width >= 320 && cur.Height >= 250)
            {
                rawRect = cur;
            }
            int left = rawRect.Left + (int)Math.Floor(rawRect.Width * fx);
            int top = rawRect.Top + (int)Math.Floor(rawRect.Height * fy);
            int width = Math.Max(64, (int)Math.Ceiling(rawRect.Width * fw));
            int height = Math.Max(48, (int)Math.Ceiling(rawRect.Height * fh));
            if (left + width > rawRect.Right) width = Math.Max(64, rawRect.Right - left);
            if (top + height > rawRect.Bottom) height = Math.Max(48, rawRect.Bottom - top);

            var rect = new Win32WindowHelper.RECT { Left = left, Top = top, Right = left + width, Bottom = top + height };
            using var bmp = await Task.Run(() => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(left, top, width, height), ct);
            var ocr = await AppServices.Ocr.RapidEngine.RecognizeAsync(bmp, ct);
            AppServices.Logs.Info("OCR", $"[{label}] {ocr.ImageWidth}x{ocr.ImageHeight}, {ocr.Lines.Count} 行, {ocr.ElapsedMilliseconds} ms");
            return (ocr, rect);
        }

        private static OcrLineResult? LocateTargetInWeComDropdown(
            OcrRecognitionResult ocr,
            string searchKey,
            string expectedTitle,
            bool isGroup)
        {
            var lines = ocr.Lines
                .Where(l => l.Bounds.Y >= ocr.ImageHeight * 0.04)
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            string[] sectionKeywords = isGroup
                ? ["群聊", "客户群", "外部群"]
                : ["联系人", "外部联系人", "客户", "同事", "微信联系人"];

            var preferredHeader = lines.FirstOrDefault(l =>
                sectionKeywords.Any(k => l.Text.Trim().StartsWith(k, StringComparison.Ordinal)));

            var stopHeaders = lines
                .Where(l => DropdownStopHeaders.Any(h => l.Text.Trim().StartsWith(h, StringComparison.Ordinal)))
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            double bandTop = preferredHeader is not null
                ? preferredHeader.Bounds.Y + preferredHeader.Bounds.Height * 0.6
                : ocr.ImageHeight * 0.06;
            var nextStop = stopHeaders.FirstOrDefault(h => h.Bounds.Y > bandTop + 6);
            double bandBottom = nextStop is not null ? nextStop.Bounds.Y - 4 : ocr.ImageHeight * 0.92;

            string normTitle = NormalizeTitle(expectedTitle);
            string normKey = NormalizeTitle(searchKey);

            OcrLineResult? bestLine = null;
            double bestScore = 0;

            foreach (var line in lines)
            {
                double cy = line.Bounds.Y + line.Bounds.Height * 0.5;
                if (cy < bandTop || cy > bandBottom) continue;
                string t = line.Text.Trim();
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (sectionKeywords.Any(k => t == k) || DropdownStopHeaders.Any(h => t.StartsWith(h, StringComparison.Ordinal)))
                {
                    continue;
                }

                string norm = NormalizeTitle(t);
                double score = Math.Max(ComputeSimilarity(normTitle, norm), ComputeSimilarity(normKey, norm));
                if (score >= 0.55 && score > bestScore)
                {
                    bestScore = score;
                    bestLine = line;
                }
            }

            return bestLine;
        }

        private static (bool Ok, string Header) VerifyWeComTitle(OcrRecognitionResult topOcr, string expectedTitle)
        {
            double maxX = topOcr.ImageWidth * 0.88;
            string targetNorm = NormalizeTitle(expectedTitle);
            double bestScore = 0;
            string bestHeader = string.Empty;

            foreach (var line in topOcr.Lines.Where(l => l.Bounds.X <= maxX))
            {
                double s = ComputeSimilarity(targetNorm, NormalizeTitle(line.Text));
                if (s > bestScore)
                {
                    bestScore = s;
                    bestHeader = line.Text.Trim();
                }
            }

            return (bestScore >= 0.58, bestHeader);
        }

        private static async Task<(int InputX, int InputY, int SendX, int SendY, bool HasSend)> LocateWeComInputAndSendAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            CancellationToken ct)
        {
            var cap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.65, 0.72, 0.35, 0.28, "企微定位发送按钮", ct);
            if (cap is not null)
            {
                var (ocr, cropRect) = cap.Value;
                var sendLine = ocr.Lines
                    .Where(l => l.Text.Trim().Equals("发送", StringComparison.Ordinal) ||
                                l.Text.Trim().Equals("Send", StringComparison.OrdinalIgnoreCase) ||
                                l.Text.Trim().Contains("发送", StringComparison.Ordinal))
                    .OrderByDescending(l => l.Bounds.Y)
                    .ThenByDescending(l => l.Bounds.X)
                    .FirstOrDefault();

                if (sendLine is not null)
                {
                    var (sx, sy) = ImageToScreen(
                        cropRect, ocr,
                        sendLine.Bounds.X + sendLine.Bounds.Width * 0.5,
                        sendLine.Bounds.Y + sendLine.Bounds.Height * 0.5);

                    int ix = (int)Math.Round(Math.Clamp(
                        rawRect.Left + rawRect.Width * 0.56,
                        rawRect.Left + rawRect.Width * 0.40,
                        sx - 45 * scale));
                    int iy = (int)Math.Round(Math.Clamp(
                        sy - 78 * scale,
                        rawRect.Top + rawRect.Height * 0.72,
                        sy - 34 * scale));
                    return (ix, iy, sx, sy, true);
                }
            }

            return (
                rawRect.Left + (int)Math.Round(rawRect.Width * 0.58),
                rawRect.Top + (int)Math.Round(rawRect.Height * 0.85),
                0, 0, false);
        }

        private static (int ScreenX, int ScreenY) ImageToScreen(
            Win32WindowHelper.RECT cropRect,
            OcrRecognitionResult ocr,
            double imgX,
            double imgY)
        {
            double sxRatio = ocr.ImageWidth > 0 ? (double)cropRect.Width / ocr.ImageWidth : 1.0;
            double syRatio = ocr.ImageHeight > 0 ? (double)cropRect.Height / ocr.ImageHeight : 1.0;
            return (
                cropRect.Left + (int)Math.Round(imgX * sxRatio),
                cropRect.Top + (int)Math.Round(imgY * syRatio));
        }

        private async Task TypeVerifiedWeComAtMentionAsync(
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

            int roiLeft = Math.Max(rawRect.Left + (int)Math.Round(rawRect.Width * 0.25), inputX - 180);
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
                        string targetNorm = NormalizeTitle(targetLabel);
                        OcrLineResult? best = null;
                        double bestScore = 0;
                        double cutoffY = ocr.ImageHeight * 0.84;

                        foreach (var line in ocr.Lines)
                        {
                            double cyImg = line.Bounds.Y + line.Bounds.Height * 0.5;
                            if (cyImg >= cutoffY) continue;
                            string t = line.Text.Trim();
                            if (string.IsNullOrWhiteSpace(t) || t.StartsWith('@')) continue;

                            double score = ComputeSimilarity(targetNorm, NormalizeTitle(t));
                            if (score > bestScore)
                            {
                                bestScore = score;
                                best = line;
                            }
                        }

                        if (best is not null && bestScore >= 0.55)
                        {
                            var (cx, cy) = ImageToScreen(
                                popupRect, ocr,
                                best.Bounds.X + best.Bounds.Width * 0.5,
                                best.Bounds.Y + best.Bounds.Height * 0.5);
                            Win32WindowHelper.LeftClickAt(cx, cy, hwnd, $"点击企微@候选「{best.Text.Trim()}」", skipReactivate: true);
                            clickedPopup = true;
                            AppServices.Logs.Success("WECOM-RPA",
                                $"企微群 @ 弹窗 OCR 命中「{best.Text.Trim()}」（目标=「{targetLabel}」，匹配分={bestScore:F2}）。");
                            await Task.Delay(140 + slowPad / 2, ct);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("WECOM-RPA", $"企微 @ 弹窗 OCR 异常，回退回车：{ex.Message}");
                }
            }

            if (!clickedPopup)
            {
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                AppServices.Logs.Info("WECOM-RPA", $"企微群 @「{targetLabel}」已回车确认。");
                await Task.Delay(120 + slowPad / 2, ct);
            }
        }

        private static string NormalizeCorpName(string raw) =>
            new string((raw ?? string.Empty).Trim().Where(c => !char.IsWhiteSpace(c) && c != '✓' && c != '✔').ToArray()).ToLowerInvariant();

        private static string NormalizeTitle(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = TrailingCountRegex().Replace(raw.Trim(), string.Empty);
            s = TrailingWeComTagRegex().Replace(s, string.Empty);
            s = TrailingCountRegex().Replace(s.Trim(), string.Empty);
            return new string(s.Where(c => !char.IsWhiteSpace(c) && c != '\u2005' && c != '·').ToArray()).ToLowerInvariant();
        }

        private static double ComputeSimilarity(string targetNorm, string candidateNorm)
        {
            if (string.IsNullOrEmpty(targetNorm) || string.IsNullOrEmpty(candidateNorm)) return 0;
            if (targetNorm == candidateNorm) return 1.0;
            if (candidateNorm.Contains(targetNorm, StringComparison.Ordinal))
                return 0.88 + 0.11 * ((double)targetNorm.Length / candidateNorm.Length);
            if (targetNorm.Contains(candidateNorm, StringComparison.Ordinal) && candidateNorm.Length >= 2)
                return 0.75 + 0.15 * ((double)candidateNorm.Length / targetNorm.Length);

            var tSet = new HashSet<char>(targetNorm);
            var cSet = new HashSet<char>(candidateNorm);
            int inter = tSet.Count(cSet.Contains);
            if (inter == 0) return 0;
            double recall = (double)inter / tSet.Count;
            double precision = (double)inter / cSet.Count;
            return 2.0 * recall * precision / (recall + precision);
        }

        [GeneratedRegex(@"\s*[（(]\s*\d+\s*[)）]\s*$")]
        private static partial Regex TrailingCountRegex();

        [GeneratedRegex(@"(\s*@[^\s()（）]{1,24}|\s*外部)+$")]
        private static partial Regex TrailingWeComTagRegex();
    }
}
