using Client.Models;

namespace Client.Services
{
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

        private static readonly string[] ContactDropdownStopHeaders =
        [
            "群聊", "聊天记录", "搜索网络结果", "公众号", "服务号", "视频号",
            "功能", "文章", "搜一搜", "小程序", "朋友圈", "找人"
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

        // =========================================================================
        // 1. WeChat Generous Upper-Zone & Full-Window Global OCR Capture
        // =========================================================================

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

            var visRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: true);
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
            var (dividerX, headerBottomY) = OcrRpaHelper.DetectWeChatLayoutDividers(bmp, ocr, visRect.Height, effectiveScale);

            OcrVisualOverlay.ShowOcrResult(
                cropRect,
                ocr,
                stageLabel,
                guideVerticalScreenX: cropRect.Left + dividerX,
                guideHorizontalScreenY: cropRect.Top + headerBottomY);
            return new TopBarCaptureResult(ocr, cropRect, dividerX, headerBottomY, IsFullWindow: fullWindow);
        }

        private static Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureLeftDropdownRoiAsync(
            nint hwnd, Win32WindowHelper.RECT rawRect, string stageLabel, CancellationToken ct) =>
            OcrRpaHelper.CaptureWindowCropAndOcrAsync(hwnd, rawRect, 0.0, 0.05, 0.54, 0.84, stageLabel, ct, settleDelayMs: 40);

        private static Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureBottomRightRoiAsync(
            nint hwnd, Win32WindowHelper.RECT rawRect, string stageLabel, CancellationToken ct) =>
            OcrRpaHelper.CaptureWindowCropAndOcrAsync(hwnd, rawRect, 0.65, 0.74, 0.35, 0.26, stageLabel, ct, settleDelayMs: 40);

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

        // =========================================================================
        // 2. Unified Tab Recovery, Search Bar Localization & Post-Click Title Gate
        // =========================================================================

        /// <summary>
        /// Ensures WeChat is on the main「聊天」tab with an idle, unobstructed search bar (dismissing stale dropdowns
        /// or switching back from Contacts/Favorites, escalating to full-window OCR if needed) and returns the
        /// refreshed top-bar snapshot along with search bar click coordinates.
        /// </summary>
        private static async Task<(TopBarCaptureResult TopBar, int SearchX, int SearchY, int SearchBottomY)> EnsureCleanTopBarAndSearchBoxAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            TopBarCaptureResult topBar,
            int slowPad,
            CancellationToken ct)
        {
            topBar = await EnsureOnMainChatTabIfNeededAsync(hwnd, rawRect, scale, topBar, slowPad, ct);

            if (!HasIdleSearchPlaceholder(topBar))
            {
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                await Task.Delay(170 + slowPad, ct);
                var cleanTop = await CaptureTopBarRoiAsync(hwnd, rawRect, "清理搜索栏后重定位", ct);
                if (cleanTop is not null)
                {
                    topBar = cleanTop;
                    if (!HasIdleSearchPlaceholder(topBar))
                    {
                        topBar = await ForceSwitchToMainChatTabAsync(hwnd, rawRect, scale, topBar, slowPad, ct);
                    }
                    if (!HasIdleSearchPlaceholder(topBar))
                    {
                        var fullProbe = await CaptureFullWeChatWindowRoiAsync(hwnd, rawRect, "整窗全局定位搜索栏", ct);
                        if (fullProbe is not null) topBar = fullProbe;
                    }
                }
            }

            var (searchX, searchY, searchBottomY) = LocateSearchBarInTopBar(
                topBar.Ocr, topBar.CropRect, rawRect, scale, topBar.DividerX, topBar.HeaderBottomY);
            return (topBar, searchX, searchY, searchBottomY);
        }

        /// <summary>
        /// Verifies the opened chat header after clicking a search result:
        /// 1. Fast generous top-zone capture (~60ms)
        /// 2. One brief settle retry if WeChat is still transitioning
        /// 3. Automatic escalation to whole-WeChat-window global OCR if the top strip failed to read any title text
        /// </summary>
        private static async Task<(TopBarCaptureResult? Capture, bool TitleOk, bool IdleAfter, string DetectedHeader, PixelRect? MatchedBounds)> VerifyChatTitleWithSettleAndEscalationAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            string targetName,
            bool isGroup,
            string firstStageLabel,
            string retryStageLabel,
            string fullStageLabel,
            int settleDelayMs,
            bool requireIdleBeforeSkipSettle,
            CancellationToken ct)
        {
            var verifyTop = await CaptureTopBarRoiAsync(hwnd, rawRect, firstStageLabel, ct);
            bool titleOk = false;
            bool idleAfter = false;
            string detectedHeader = string.Empty;
            PixelRect? matchedBounds = null;

            if (verifyTop is not null)
            {
                (titleOk, detectedHeader, matchedBounds) = VerifyOpenedChatTitle(verifyTop, targetName, isGroup);
                idleAfter = HasIdleSearchPlaceholder(verifyTop);
            }

            bool satisfied = requireIdleBeforeSkipSettle ? (titleOk && idleAfter) : titleOk;
            if (!satisfied)
            {
                await Task.Delay(settleDelayMs, ct);
                var retryTop = await CaptureTopBarRoiAsync(hwnd, rawRect, retryStageLabel, ct);
                if (retryTop is not null)
                {
                    verifyTop = retryTop;
                    (titleOk, detectedHeader, matchedBounds) = VerifyOpenedChatTitle(verifyTop, targetName, isGroup);
                    idleAfter = HasIdleSearchPlaceholder(verifyTop);
                }

                // Escalate once to full-window global OCR if top strip failed to read any title text at all
                if (!titleOk && (verifyTop is null || detectedHeader.Contains("未识别", StringComparison.Ordinal)))
                {
                    var fullVerify = await CaptureFullWeChatWindowRoiAsync(hwnd, rawRect, fullStageLabel, ct);
                    if (fullVerify is not null)
                    {
                        verifyTop = fullVerify;
                        (titleOk, detectedHeader, matchedBounds) = VerifyOpenedChatTitle(verifyTop, targetName, isGroup);
                        idleAfter = HasIdleSearchPlaceholder(verifyTop);
                    }
                }
            }

            return (verifyTop, titleOk, idleAfter, detectedHeader, matchedBounds);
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
        /// captures a generous 17.5% upper zone,「通讯录管理」/「全部收藏」are already visible in topBar.Ocr!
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
                    if (!IsLikelyOnNonChatTab(topBar.Ocr) && HasIdleSearchPlaceholder(topBar))
                    {
                        AppServices.Logs.Success("AUTO", $"已自动切回微信「聊天」主界面 ({cx},{cy})。");
                        return topBar;
                    }
                }
            }

            return topBar;
        }

        private static bool HasIdleSearchPlaceholder(TopBarCaptureResult cap) =>
            HasIdleSearchPlaceholder(cap.Ocr, cap.DividerX, cap.HeaderBottomY);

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
                var (sx, sy) = OcrRpaHelper.ImageToScreen(topRect, topOcr, cx, cy);
                var (_, bottomSy) = OcrRpaHelper.ImageToScreen(topRect, topOcr, cx, candidate.Bounds.Y + candidate.Bounds.Height);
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

        private static async Task InputSearchKeywordAsync(string keyword, CancellationToken ct)
        {
            Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_A);
            await Task.Delay(50, ct);
            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_BACK);
            await Task.Delay(65, ct);

            if (!Win32WindowHelper.SetClipboardUnicodeText(keyword))
            {
                AppServices.Logs.Warn("AUTO", "写入搜索词到剪贴板失败，回退为 Unicode 逐字输入。");
                Win32WindowHelper.SendUnicodeText(keyword);
            }
            else
            {
                await Task.Delay(40, ct);
                Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
            }
        }

        // =========================================================================
        // 3. Unified Search Dropdown Polling, Matching & Whole-Window Escalation
        // =========================================================================

        /// <summary>
        /// Polls up to 5 times with cropped Left-Dropdown BitBlt + OCR (up to ~2.3s for large 8,000+ contact accounts)
        /// until the floating search dropdown renders and matches the target group or contact.
        /// Includes Ctrl+F self-healing if Poll #1 sees an unfocused search box, and automatically escalates to
        /// whole-WeChat-window global OCR if cropped polls miss an overhanging dropdown!
        /// </summary>
        private static async Task<(OcrRecognitionResult? Ocr, Win32WindowHelper.RECT CropRect, MatchedDropdownLine? Match)> WaitForTargetInDropdownAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            string searchKey,
            string expectedTitle,
            bool isGroup,
            int searchBottomScreenY,
            int slowPad,
            CancellationToken ct)
        {
            int[] pollDelaysMs = [260, 340, 440, 560, 720];
            bool retriedFocusWithCtrlF = false;
            string kindLabel = isGroup ? "群聊" : "联系人";
            string matchedTag = isGroup ? "目标群" : "联系人";

            for (int poll = 0; poll < pollDelaysMs.Length; poll++)
            {
                await Task.Delay(pollDelaysMs[poll] + slowPad, ct);
                if (Win32WindowHelper.IsEscapePressed()) return (null, default, null);

                string stageLabel = isGroup
                    ? $"确认搜索下拉框({poll + 1}/{pollDelaysMs.Length})"
                    : $"定位联系人下拉框({poll + 1}/{pollDelaysMs.Length})";
                var cap = await CaptureLeftDropdownRoiAsync(hwnd, rawRect, stageLabel, ct);
                if (cap is null) continue;

                var (ocr, cropRect) = cap.Value;
                var match = isGroup
                    ? LocateGroupInSearchDropdown(ocr, cropRect, expectedTitle, searchBottomScreenY)
                    : LocateContactInSearchDropdown(ocr, cropRect, searchKey, expectedTitle, searchBottomScreenY);

                if (match is not null && match.ConfirmedDropdownVisible)
                {
                    OcrVisualOverlay.ShowOcrResult(
                        cropRect, ocr, $"定位{kindLabel}下拉框",
                        verdictText: $"✓ 命中{kindLabel}：{match.Text}",
                        tone: OcrVisualTone.Success,
                        matchedBounds: match.Bounds,
                        matchedTag: matchedTag);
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
                string fullLabel = $"整窗全局扫描{kindLabel}结果";
                var full = await CaptureFullWeChatWindowRoiAsync(hwnd, rawRect, fullLabel, ct);
                if (full is not null)
                {
                    double fullMaxX = Math.Max(full.DividerX + 90, full.Ocr.ImageWidth * 0.56);
                    var fullMatch = isGroup
                        ? LocateGroupInSearchDropdown(full.Ocr, full.CropRect, expectedTitle, searchBottomScreenY, overrideMaxX: fullMaxX)
                        : LocateContactInSearchDropdown(full.Ocr, full.CropRect, searchKey, expectedTitle, searchBottomScreenY, overrideMaxX: fullMaxX);

                    if (fullMatch is not null && fullMatch.ConfirmedDropdownVisible)
                    {
                        ShowTopBarVerdict(
                            full, fullLabel,
                            verdictText: $"✓ 整窗命中{kindLabel}：{fullMatch.Text}",
                            tone: OcrVisualTone.Success,
                            matchedBounds: fullMatch.Bounds,
                            matchedTag: matchedTag);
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
            if (activeSectionHeader is null) return null;

            bool insideGroupSection = groupHeader is not null;
            double bandTop = activeSectionHeader.Bounds.Y + activeSectionHeader.Bounds.Height * 0.6;
            var nextHeader = otherHeaders.FirstOrDefault(h => h.Bounds.Y > activeSectionHeader.Bounds.Y + 6);
            if (!insideGroupSection && groupHeader is null)
            {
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
                if (OcrTextMatcher.IsUnsearchableRawWeChatId(txt)) continue;

                double score = OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetGroupName, txt);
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

            var otherHeaders = dropdownLines
                .Where(l => ContactDropdownStopHeaders.Any(h => l.Text.Trim().StartsWith(h, StringComparison.Ordinal)))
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
                if (ContactDropdownStopHeaders.Any(h => txt.StartsWith(h, StringComparison.Ordinal))) continue;
                if (txt.StartsWith("搜索", StringComparison.Ordinal) || txt.StartsWith("Q ", StringComparison.Ordinal)) continue;
                if (txt.StartsWith("包含:", StringComparison.Ordinal) || txt.StartsWith("包含：", StringComparison.Ordinal)) continue;
                if (OcrTextMatcher.IsUnsearchableRawWeChatId(txt)) continue;
                if (OcrTextMatcher.LooksLikeGroupHeader(txt, expectedTitle)) continue;

                string cleanCand = txt
                    .Replace("微信号:", "", StringComparison.Ordinal)
                    .Replace("微信号：", "", StringComparison.Ordinal)
                    .Replace("昵称:", "", StringComparison.Ordinal)
                    .Replace("昵称：", "", StringComparison.Ordinal)
                    .Trim();

                string remarkPrefix = OcrTextMatcher.ExtractRemarkPrefix(cleanCand);

                double s1 = Math.Max(
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(expectedTitle, cleanCand),
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(expectedTitle, remarkPrefix));
                double s2 = Math.Max(
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(searchKey, cleanCand),
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(searchKey, remarkPrefix));
                double best = Math.Max(s1, s2);
                if (best >= 0.70)
                {
                    scored.Add(new MatchedDropdownLine(txt, line.Bounds, best, ConfirmedDropdownVisible: true, InsideGroupSection: true));
                }
            }

            return scored.OrderByDescending(x => x.Score).ThenBy(x => x.Bounds.Y).FirstOrDefault();
        }

        // =========================================================================
        // 4. Right-Pane Chat Header Verification, Send Button & Session List Fallback
        // =========================================================================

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

            var orderedCandidates = OcrTextMatcher.MergeSameRowFragments(rightHeaderBoxes)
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
                double score = OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetName, cand.Text);
                if (score <= 0) continue;

                if (!isGroup && OcrTextMatcher.LooksLikeGroupHeader(cand.Text, targetName))
                {
                    rejectedByPolarity = true;
                    rejectedPolarityText = cand.Text;
                    continue;
                }

                // On the fast-path before searching, if targeting a short-named GROUP chat and the currently opened
                // header has NO trailing member count "(N)", NO ellipsis "...", and NO WeCom badge, decline the fast-path
                // so we explicitly search under the「群聊」section (guards against same-named friend vs group!).
                if (isGroup && requireGroupHint &&
                    !OcrTextMatcher.HasTrailingMemberCount(cand.Text) &&
                    !OcrTextMatcher.HasTrailingEllipsis(cand.Text) &&
                    !OcrTextMatcher.HasWeComBadge(cand.Text) &&
                    OcrTextMatcher.ExtractTitleCore(targetName).Length <= 8)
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
                var sendBtnLine = OcrTextMatcher.LocateSendButtonInRoi(sendOcr);
                if (sendBtnLine is not null)
                {
                    OcrVisualOverlay.ShowOcrResult(
                        sendRect, sendOcr, "定位发送按钮",
                        verdictText: $"✓ 命中：{sendBtnLine.Text.Trim()}",
                        tone: OcrVisualTone.Success,
                        matchedBounds: sendBtnLine.Bounds,
                        matchedTag: "发送按钮");
                    var (sendX, sendY) = OcrRpaHelper.ImageCenterToScreen(sendRect, sendOcr, sendBtnLine.Bounds);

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
                string targetCore = OcrTextMatcher.ExtractTitleCore(targetGroupName);
                if (string.IsNullOrEmpty(targetCore)) return (false, string.Empty);

                var visRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: true);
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
                        if (line.Bounds.X > ocr.ImageWidth * 0.66 && OcrTextMatcher.IsSessionTimestamp(rawText))
                        {
                            continue;
                        }
                        // Skip obvious last-message preview lines unless the target itself contains those tokens
                        if (OcrTextMatcher.LooksLikeSessionPreviewLine(rawText, targetGroupName)) continue;

                        double score = OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetGroupName, rawText);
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
                        var (cx, cy) = OcrRpaHelper.ImageCenterToScreen(cropRect, ocr, bestLine.Bounds);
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
    }
}
