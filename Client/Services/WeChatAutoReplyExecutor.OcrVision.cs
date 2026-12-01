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
            "搜索网络结果", "网络查找微信号", "聊天记录", "联系人", "企业微信联系人", "公众号", "服务号", "视频号",
            "最近使用过的小程序", "查看全部", "更多", "功能", "文章", "搜一搜", "小程序", "最常使用", "朋友圈"
        ];

        private static readonly string[] ContactDropdownStopHeaders =
        [
            "群聊", "企业微信群", "外部群", "聊天记录", "搜索网络结果", "网络查找微信号",
            "最近使用过的小程序", "查看全部", "更多", "公众号", "服务号", "视频号", "功能", "文章", "搜一搜", "小程序", "朋友圈", "找人"
        ];

        private static readonly string[] DropdownPresenceMarkers =
        [
            "群聊", "企业微信群", "企业联系人群聊", "外部群", "企业微信",
            "搜索网络结果", "网络查找微信号", "查看全部", "最近使用过的小程序",
            "聊天记录", "联系人", "最常使用", "搜一搜", "功能", "微信号"
        ];

        // Markers that ONLY appear in an open WeChat search dropdown (never as a normal left-sidebar chat name like "群聊")
        private static readonly string[] StrongDropdownOnlyMarkers =
        [
            "搜索网络结果", "网络查找微信号", "查看全部", "最近使用过的小程序",
            "聊天记录", "最常使用", "搜一搜", "微信号", "企业微信群", "企业联系人群聊", "企业微信联系人"
        ];

        private static readonly string[] ContainsStopMarkers =
        [
            "搜索网络结果", "网络查找微信号", "查看全部", "最近使用过的小程序", "聊天记录"
        ];

        // Cache bottom-right Send/Input relative offsets per (IsStandalone, VisWidth, VisHeight, Dpi) so repeated sends
        // on both the fixed 1040x720 main window AND standalone pop-out chat windows skip redundant ~90ms bottom-right OCR!
        private readonly record struct ComposerGeomCacheKey(bool IsStandalone, int VisW, int VisH, uint Dpi);
        private readonly record struct ComposerGeomCacheValue(int RelInputX, int RelInputY, int RelSendX, int RelSendY);
        private static readonly object ComposerGeomLock = new();
        private static readonly Dictionary<ComposerGeomCacheKey, ComposerGeomCacheValue> ComposerGeomCache = new();

        private sealed record MatchedDropdownLine(
            string Text,
            PixelRect Bounds,
            double Score,
            bool ConfirmedDropdownVisible);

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

        private static Win32WindowHelper.RECT ComputeLeftDropdownScreenRect(
            nint hwnd, Win32WindowHelper.RECT rawRect, int detectedDividerX)
        {
            var visRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: true);
            double fracW = detectedDividerX > 0 && visRect.Width >= 300
                ? Math.Clamp((detectedDividerX + 6.0) / visRect.Width, 0.28, 0.46)
                : 0.44;
            int left = visRect.Left;
            int top = visRect.Top + (int)Math.Floor(visRect.Height * 0.05);
            int width = Math.Max(64, (int)Math.Ceiling(visRect.Width * fracW));
            int height = Math.Max(48, (int)Math.Ceiling(visRect.Height * 0.84));
            if (left + width > visRect.Right) width = Math.Max(64, visRect.Right - left);
            if (top + height > visRect.Bottom) height = Math.Max(48, visRect.Bottom - top);
            return new Win32WindowHelper.RECT
            {
                Left = left,
                Top = top,
                Right = left + width,
                Bottom = top + height
            };
        }

        private static Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureLeftDropdownRoiAsync(
            nint hwnd, Win32WindowHelper.RECT rawRect, int detectedDividerX, string stageLabel, CancellationToken ct)
        {
            var visRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: true);
            // Strictly bound the dropdown crop to the LEFT pane (up to pixel-detected DividerX + 6px) so chat bubble
            // sender names in the right pane can NEVER leak into dropdown search results!
            double fracW = detectedDividerX > 0 && visRect.Width >= 300
                ? Math.Clamp((detectedDividerX + 6.0) / visRect.Width, 0.28, 0.46)
                : 0.44;
            return OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                hwnd, visRect, 0.0, 0.05, fracW, 0.84, stageLabel, ct,
                settleDelayMs: 0, preferVisibleBounds: true);
        }

        private static Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureBottomRightRoiAsync(
            nint hwnd, Win32WindowHelper.RECT rawRect, string stageLabel, CancellationToken ct, bool isStandalone = false) =>
            isStandalone
                ? OcrRpaHelper.CaptureWindowCropAndOcrAsync(hwnd, rawRect, 0.55, 0.72, 0.45, 0.28, stageLabel, ct, settleDelayMs: 0)
                : OcrRpaHelper.CaptureWindowCropAndOcrAsync(hwnd, rawRect, 0.65, 0.74, 0.35, 0.26, stageLabel, ct, settleDelayMs: 0);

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

        private static async Task InputSearchKeywordAsync(string keyword, CancellationToken ct, bool alreadyEmpty = false)
        {
            if (!alreadyEmpty)
            {
                Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_A);
                await Task.Delay(35, ct);
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_BACK);
                await Task.Delay(45, ct);
            }

            if (!Win32WindowHelper.SetClipboardUnicodeText(keyword))
            {
                AppServices.Logs.Warn("AUTO", "写入搜索词到剪贴板失败，回退为 Unicode 逐字输入。");
                Win32WindowHelper.SendUnicodeText(keyword);
            }
            else
            {
                await Task.Delay(30, ct);
                Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
            }
        }

        // =========================================================================
        // 3. Dynamic Pixel-Driven Search Dropdown Polling, Matching & Escalation
        // =========================================================================

        /// <summary>
        /// Dynamically waits for WeChat's floating search dropdown to visually paint &amp; settle (via &lt;3ms BGRA pixel diff)
        /// before running RapidOCR, instead of sleeping fixed long delays.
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
            int detectedDividerX,
            int slowPad,
            CancellationToken ct,
            string? secondaryKey = null,
            byte[]? beforeSearchLeftBgra = null)
        {
            const int maxDynamicPolls = 4;
            bool retriedFocusWithCtrlF = false;
            string kindLabel = isGroup ? "群聊" : "联系人";
            string matchedTag = isGroup ? "目标群" : "联系人";
            var leftDropRect = ComputeLeftDropdownScreenRect(hwnd, rawRect, detectedDividerX);
            byte[]? baselineBgra = beforeSearchLeftBgra;

            for (int poll = 0; poll < maxDynamicPolls; poll++)
            {
                int maxWaitMs = poll == 0 ? (620 + slowPad) : (420 + slowPad);
                var (_, latestBgra, _) = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                    leftDropRect,
                    baselineBgra,
                    minDiffPixels: poll == 0 ? 45 : 30,
                    maxWaitMs: maxWaitMs,
                    pollIntervalMs: 35,
                    settleMs: 50,
                    pixelStep: 2,
                    ct: ct);
                if (latestBgra is not null)
                {
                    baselineBgra = latestBgra;
                }
                if (Win32WindowHelper.IsEscapePressed()) return (null, default, null);

                string stageLabel = isGroup
                    ? $"动态识别搜索下拉框({poll + 1}/{maxDynamicPolls})"
                    : $"动态定位联系人下拉框({poll + 1}/{maxDynamicPolls})";
                var cap = await CaptureLeftDropdownRoiAsync(hwnd, rawRect, detectedDividerX, stageLabel, ct);
                if (cap is null) continue;

                var (ocr, cropRect) = cap.Value;
                double? maxAllowedX = detectedDividerX > 0 ? Math.Min(ocr.ImageWidth * 0.94, detectedDividerX - 2.0) : null;
                var match = isGroup
                    ? LocateGroupInSearchDropdown(ocr, cropRect, expectedTitle, searchBottomScreenY, overrideMaxX: maxAllowedX)
                    : LocateContactInSearchDropdown(ocr, cropRect, searchKey, expectedTitle, searchBottomScreenY, overrideMaxX: maxAllowedX, secondaryKey: secondaryKey);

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
                    baselineBgra = Win32WindowHelper.CaptureScreenRectBgra(
                        leftDropRect.Left, leftDropRect.Top, leftDropRect.Width, leftDropRect.Height);
                    Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_F);
                    await Task.Delay(120 + slowPad, ct);
                    await InputSearchKeywordAsync(searchKey, ct, alreadyEmpty: false);
                }
            }

            // Whole-WeChat-Window Global OCR escalation if cropped dropdown polls didn't catch it (e.g. wide overhanging dropdown)
            if (!Win32WindowHelper.IsEscapePressed())
            {
                string fullLabel = $"整窗全局扫描{kindLabel}结果";
                var full = await CaptureFullWeChatWindowRoiAsync(hwnd, rawRect, fullLabel, ct);
                if (full is not null)
                {
                    // Never allow right-pane chat bubbles into dropdown search hits!
                    double fullMaxX = full.DividerX > 0
                        ? Math.Min(full.DividerX - 2.0, full.Ocr.ImageWidth * 0.48)
                        : full.Ocr.ImageWidth * 0.45;
                    var fullMatch = isGroup
                        ? LocateGroupInSearchDropdown(full.Ocr, full.CropRect, expectedTitle, searchBottomScreenY, overrideMaxX: fullMaxX)
                        : LocateContactInSearchDropdown(full.Ocr, full.CropRect, searchKey, expectedTitle, searchBottomScreenY, overrideMaxX: fullMaxX, secondaryKey: secondaryKey);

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
                MatchesDropdownPresenceMarker(l.Text));
            return !hasAnyDropdownHeader;
        }

        /// <summary>
        /// Distinguishes a normal left-sidebar chat session row (e.g. a chat literally named「群聊」with a right-aligned
        /// timestamp like「昨天 22:50」or preview like「你已退出该群聊」) from a real search-dropdown section header.
        /// </summary>
        private static bool IsSessionListChatRow(OcrLineResult candidate, IReadOnlyList<OcrLineResult> allLines)
        {
            double cy = candidate.Bounds.Y + candidate.Bounds.Height * 0.5;
            foreach (var other in allLines)
            {
                if (ReferenceEquals(other, candidate)) continue;
                string ot = other.Text.Trim();
                if (string.IsNullOrEmpty(ot)) continue;

                // Same horizontal row with a session timestamp to the right (e.g. "00:11", "昨天 22:50", "星期六")
                double ocy = other.Bounds.Y + other.Bounds.Height * 0.5;
                if (Math.Abs(ocy - cy) <= Math.Max(14.0, candidate.Bounds.Height * 0.85) &&
                    other.Bounds.X > candidate.Bounds.X + 36 &&
                    OcrTextMatcher.IsSessionTimestamp(ot))
                {
                    return true;
                }

                // Immediate chat-preview subtitle directly underneath (e.g. "你已退出该群聊", "[语音]", "[图片]")
                double dy = other.Bounds.Y - candidate.Bounds.Y;
                if (dy > 8 && dy <= 42 &&
                    Math.Abs(other.Bounds.X - candidate.Bounds.X) <= 36 &&
                    (ot.Contains("已退出", StringComparison.Ordinal) ||
                     ot.StartsWith("[语音", StringComparison.Ordinal) ||
                     ot.StartsWith("[图片", StringComparison.Ordinal) ||
                     ot.StartsWith("[动画表情", StringComparison.Ordinal) ||
                     ot.StartsWith("[视频", StringComparison.Ordinal) ||
                     ot.StartsWith("[文件", StringComparison.Ordinal)))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool MatchesStrongDropdownMarker(string raw)
        {
            string t = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(t)) return false;
            return StrongDropdownOnlyMarkers.Any(m => t.StartsWith(m, StringComparison.Ordinal)) ||
                   ContainsStopMarkers.Any(m => t.Contains(m, StringComparison.Ordinal));
        }

        private static bool MatchesDropdownPresenceMarker(string raw)
        {
            string t = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(t)) return false;
            return DropdownPresenceMarkers.Any(m => t.StartsWith(m, StringComparison.Ordinal)) ||
                   ContainsStopMarkers.Any(m => t.Contains(m, StringComparison.Ordinal));
        }

        private static bool MatchesStopHeader(string raw, string[] prefixStopHeaders)
        {
            string t = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(t)) return false;
            return prefixStopHeaders.Any(h => t.StartsWith(h, StringComparison.Ordinal)) ||
                   ContainsStopMarkers.Any(m => t.Contains(m, StringComparison.Ordinal));
        }

        private static bool IsSearchDropdownStillOpen(
            OcrRecognitionResult leftOcr,
            Win32WindowHelper.RECT cropRect,
            int searchBottomScreenY)
        {
            double syRatio = leftOcr.ImageHeight > 0 ? (double)cropRect.Height / leftOcr.ImageHeight : 1.0;
            double minLocalY = Math.Max(0, (searchBottomScreenY - cropRect.Top) / syRatio - 4);
            double minX = leftOcr.ImageWidth * 0.06;
            double maxX = leftOcr.ImageWidth * 0.92;

            var belowLines = leftOcr.Lines
                .Where(l => l.Bounds.X >= minX && l.Bounds.X <= maxX && l.Bounds.Y >= minLocalY)
                .ToList();

            foreach (var l in belowLines)
            {
                if (MatchesStrongDropdownMarker(l.Text)) return true;
                if (MatchesDropdownPresenceMarker(l.Text) && !IsSessionListChatRow(l, belowLines))
                {
                    return true;
                }
            }
            return false;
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
            double maxX = overrideMaxX ?? (leftOcr.ImageWidth * 0.92);

            var dropdownLines = leftOcr.Lines
                .Where(l => l.Bounds.X >= minX && l.Bounds.X <= maxX && l.Bounds.Y >= searchBottomLocalY - 2)
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            var groupHeader = dropdownLines.FirstOrDefault(l =>
            {
                string t = l.Text.Trim();
                bool matchesHdr = GroupDropdownHeaders.Any(h =>
                    t.Equals(h, StringComparison.Ordinal) ||
                    (t.StartsWith(h, StringComparison.Ordinal) && t.Length <= h.Length + 3));
                return matchesHdr && !IsSessionListChatRow(l, dropdownLines);
            });

            var recentHeader = dropdownLines.FirstOrDefault(l => l.Text.Trim() == "最常使用");

            var otherHeaders = dropdownLines
                .Where(l => MatchesStopHeader(l.Text, NonGroupDropdownHeaders))
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            // STRICT section scoping: prefer「群聊」section, else「最常使用」;
            // if WeChat's faint-gray top「群聊」label wasn't read by OCR yet the dropdown itself is unmistakably visible
            // (strong search-only markers below), scan ONLY the top band before the first stop header!
            OcrLineResult? activeSectionHeader = groupHeader ?? recentHeader;
            bool dropdownConfirmedByMarkers = dropdownLines.Any(l => MatchesStrongDropdownMarker(l.Text));
            if (activeSectionHeader is null && !dropdownConfirmedByMarkers) return null;

            bool insideGroupSection = groupHeader is not null;
            double bandTop = activeSectionHeader is not null
                ? activeSectionHeader.Bounds.Y + activeSectionHeader.Bounds.Height * 0.6
                : searchBottomLocalY + 2;
            double nextSearchAnchorY = activeSectionHeader is not null
                ? activeSectionHeader.Bounds.Y + 6
                : searchBottomLocalY + 2;

            var nextHeader = otherHeaders.FirstOrDefault(h => h.Bounds.Y > nextSearchAnchorY);
            if (!insideGroupSection && groupHeader is null)
            {
                nextHeader = dropdownLines.FirstOrDefault(h =>
                    h.Bounds.Y > nextSearchAnchorY &&
                    (MatchesStopHeader(h.Text, NonGroupDropdownHeaders) ||
                     GroupDropdownHeaders.Any(gh => h.Text.Trim().StartsWith(gh, StringComparison.Ordinal))));
            }
            double bandBottom = nextHeader is not null ? nextHeader.Bounds.Y - 4 : leftOcr.ImageHeight * 0.92;

            // Collect Y coordinates of private-contact subtitles ("微信号:...") so we never click a contact card in group search
            var privateSubtitleYs = dropdownLines
                .Where(l => l.Text.Trim().StartsWith("微信号", StringComparison.Ordinal))
                .Select(l => l.Bounds.Y)
                .ToList();

            // Merge horizontally adjacent OCR fragments on the same row inside the valid band so spaced group names
            // (e.g. "大数据25" + "刘德康" or "销售部" + "一组") are evaluated as one complete title!
            var bandBoxes = dropdownLines
                .Where(l =>
                {
                    double cy = l.Bounds.Y + l.Bounds.Height * 0.5;
                    if (cy < bandTop || cy > bandBottom) return false;
                    string txt = l.Text.Trim();
                    if (string.IsNullOrWhiteSpace(txt) || GroupDropdownHeaders.Contains(txt, StringComparer.Ordinal)) return false;
                    if (MatchesStopHeader(txt, NonGroupDropdownHeaders)) return false;
                    // Exclude right-edge row info icon "(i)" misread as single char "I"/"国"
                    if (l.Bounds.X > maxX * 0.80 && txt.Length <= 1) return false;
                    return true;
                })
                .OrderBy(l => l.Bounds.Y)
                .ThenBy(l => l.Bounds.X)
                .ToList();

            var mergedRows = OcrTextMatcher.MergeSameRowFragments(bandBoxes);

            // Real dropdown row titles always start to the RIGHT of the ~40px avatar thumbnail (skip avatar-mosaic noise like "AAA"/"PAM")
            double avatarRightMinX = activeSectionHeader is not null
                ? Math.Max(minX, activeSectionHeader.Bounds.X + 20)
                : Math.Max(minX, maxX * 0.24);

            var scored = new List<MatchedDropdownLine>();
            var validRows = new List<(string Text, PixelRect Bounds)>();
            foreach (var row in mergedRows)
            {
                string txt = row.Text.Trim();
                if (string.IsNullOrWhiteSpace(txt) || GroupDropdownHeaders.Contains(txt, StringComparer.Ordinal)) continue;
                if (MatchesStopHeader(txt, NonGroupDropdownHeaders)) continue;
                if (txt.StartsWith("包含", StringComparison.Ordinal)) continue;
                if (txt.StartsWith("微信号", StringComparison.Ordinal)) continue;
                if (txt.StartsWith("搜索", StringComparison.Ordinal) || txt.StartsWith("Q ", StringComparison.Ordinal)) continue;
                if (OcrTextMatcher.IsUnsearchableRawWeChatId(txt)) continue;
                // Skip rows whose immediate subtitle right below is "微信号:..." (private contact card under 最常使用 / fallback)
                if (!insideGroupSection && privateSubtitleYs.Any(sy => sy > row.Bounds.Y + 8 && sy - row.Bounds.Y <= 48)) continue;

                // Track valid title-column rows in top-to-bottom order for direct #1-result fallback
                if (row.Bounds.X >= avatarRightMinX &&
                    !(txt.Length == 1 && !char.IsLetterOrDigit(txt[0])))
                {
                    validRows.Add((txt, row.Bounds));
                }

                double score = OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetGroupName, txt);
                if (score >= 0.70)
                {
                    scored.Add(new MatchedDropdownLine(txt, row.Bounds, score, ConfirmedDropdownVisible: true));
                }
            }

            if (scored.Count > 0)
            {
                return scored
                    .OrderByDescending(x => x.Score)
                    .ThenBy(x => x.Bounds.Y)
                    .First();
            }

            // Trust WeChat's own top search ranking ONLY inside the actual filtered「群聊」section!
            // NEVER blindly click the #1 item under「最常使用」(which shows unfiltered recent chats before search finishes!).
            if (validRows.Count > 0 && insideGroupSection)
            {
                var first = validRows.OrderBy(r => r.Bounds.Y).First();
                AppServices.Logs.Info("OCR", $"下拉框「群聊」区按微信默认排序选取首条结果：「{first.Text}」（目标=「{targetGroupName}」）");
                return new MatchedDropdownLine(first.Text, first.Bounds, 0.75, ConfirmedDropdownVisible: true);
            }

            string preview = string.Join(" | ", dropdownLines.Take(10).Select(l => $"{l.Text}@{l.Bounds.Y:F0}"));
            AppServices.Logs.Warn("OCR", $"下拉框「群聊」区未找到结果「{targetGroupName}」，识别内容：{preview}");
            return null;
        }

        private static MatchedDropdownLine? LocateContactInSearchDropdown(
            OcrRecognitionResult leftOcr,
            Win32WindowHelper.RECT cropRect,
            string searchKey,
            string expectedTitle,
            int searchBottomScreenY,
            double? overrideMaxX = null,
            string? secondaryKey = null)
        {
            double syRatio = leftOcr.ImageHeight > 0 ? (double)cropRect.Height / leftOcr.ImageHeight : 1.0;
            double searchBottomLocalY = Math.Max(0, (searchBottomScreenY - cropRect.Top) / syRatio);
            double minX = leftOcr.ImageWidth * 0.06;
            double maxX = overrideMaxX ?? (leftOcr.ImageWidth * 0.92);

            var dropdownLines = leftOcr.Lines
                .Where(l => l.Bounds.X >= minX && l.Bounds.X <= maxX && l.Bounds.Y >= searchBottomLocalY - 2)
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            var explicitContactHeader = dropdownLines.FirstOrDefault(l =>
            {
                string t = l.Text.Trim();
                bool isHdr = t == "联系人" ||
                             t == "企业微信联系人" ||
                             (t.StartsWith("联系人", StringComparison.Ordinal) && t.Length <= 5);
                return isHdr && !IsSessionListChatRow(l, dropdownLines);
            });
            var recentContactHeader = dropdownLines.FirstOrDefault(l => l.Text.Trim() == "最常使用");
            var contactHeader = explicitContactHeader ?? recentContactHeader;

            var otherHeaders = dropdownLines
                .Where(l => MatchesStopHeader(l.Text, ContactDropdownStopHeaders))
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            bool dropdownConfirmedByMarkers = dropdownLines.Any(l => MatchesStrongDropdownMarker(l.Text));
            if (contactHeader is null && !dropdownConfirmedByMarkers) return null;

            double bandTop = contactHeader is not null
                ? contactHeader.Bounds.Y + contactHeader.Bounds.Height * 0.6
                : searchBottomLocalY + 2;
            double anchorY = contactHeader is not null
                ? contactHeader.Bounds.Y + 6
                : searchBottomLocalY + 2;

            var nextHeader = otherHeaders.FirstOrDefault(h => h.Bounds.Y > anchorY);
            double bandBottom = nextHeader is not null ? nextHeader.Bounds.Y - 4 : leftOcr.ImageHeight * 0.90;

            // Even if faint-gray「群聊」header was misread by OCR, group cards ALWAYS carry a "包含..." subtitle
            // (e.g. "包含:文羽(微信号:...)"). Collect their Y positions so group cards are NEVER mistaken for contacts!
            var groupContainsYs = dropdownLines
                .Where(l => l.Bounds.Y >= bandTop && l.Text.Trim().StartsWith("包含", StringComparison.Ordinal))
                .Select(l => l.Bounds.Y)
                .ToList();
            if (groupContainsYs.Count > 0)
            {
                double inferredGroupSectionTop = groupContainsYs[0] - 52;
                if (inferredGroupSectionTop > bandTop + 16)
                {
                    bandBottom = Math.Min(bandBottom, inferredGroupSectionTop);
                }
            }

            // Merge horizontally adjacent OCR fragments on the same row so spaced contact names
            // (e.g. "大数据25" + "刘德康") evaluate as one complete name!
            var bandBoxes = dropdownLines
                .Where(l =>
                {
                    double cy = l.Bounds.Y + l.Bounds.Height * 0.5;
                    if (cy < bandTop || cy > bandBottom) return false;
                    string txt = l.Text.Trim();
                    if (string.IsNullOrWhiteSpace(txt) || txt == "联系人" || txt == "最常使用") return false;
                    if (MatchesStopHeader(txt, ContactDropdownStopHeaders)) return false;
                    if (l.Bounds.X > maxX * 0.80 && txt.Length <= 1) return false;
                    return true;
                })
                .OrderBy(l => l.Bounds.Y)
                .ThenBy(l => l.Bounds.X)
                .ToList();

            var mergedRows = OcrTextMatcher.MergeSameRowFragments(bandBoxes);
            string altKey = (secondaryKey ?? string.Empty).Trim();
            double avatarRightMinX = contactHeader is not null
                ? Math.Max(minX, contactHeader.Bounds.X + 20)
                : Math.Max(minX, maxX * 0.24);

            var scored = new List<MatchedDropdownLine>();
            var validContactRows = new List<(string Text, PixelRect Bounds, bool IsSubtitle)>();
            foreach (var row in mergedRows)
            {
                string txt = row.Text.Trim();
                if (string.IsNullOrWhiteSpace(txt) || txt == "联系人" || txt == "最常使用") continue;
                if (MatchesStopHeader(txt, ContactDropdownStopHeaders)) continue;
                if (txt.StartsWith("搜索", StringComparison.Ordinal) || txt.StartsWith("Q ", StringComparison.Ordinal)) continue;
                if (txt.StartsWith("包含", StringComparison.Ordinal)) continue;
                if (OcrTextMatcher.IsUnsearchableRawWeChatId(txt)) continue;
                if (OcrTextMatcher.LooksLikeGroupHeader(txt, expectedTitle)) continue;
                if (groupContainsYs.Any(gy => gy > row.Bounds.Y + 6 && gy - row.Bounds.Y <= 52)) continue;

                bool isWeChatIdSubtitle = txt.StartsWith("微信号", StringComparison.Ordinal);

                if (row.Bounds.X >= avatarRightMinX &&
                    !(txt.Length == 1 && !char.IsLetterOrDigit(txt[0])))
                {
                    validContactRows.Add((txt, row.Bounds, isWeChatIdSubtitle));
                }

                string cleanCand = txt
                    .Replace("微信号:", "", StringComparison.Ordinal)
                    .Replace("微信号：", "", StringComparison.Ordinal)
                    .Replace("微信号", "", StringComparison.Ordinal)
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
                double sId = 0;
                if (isWeChatIdSubtitle)
                {
                    sId = OcrTextMatcher.ComputeWeChatIdSimilarity(searchKey, cleanCand);
                    if (!string.IsNullOrEmpty(altKey))
                    {
                        sId = Math.Max(sId, OcrTextMatcher.ComputeWeChatIdSimilarity(altKey, cleanCand));
                    }
                }

                double best = Math.Max(Math.Max(s1, s2), sId);
                if (best >= 0.70 || sId >= 0.78)
                {
                    // Prefer the primary contact name row slightly over its subtitle when both match equally
                    double rankScore = isWeChatIdSubtitle ? best - 0.01 : best;
                    scored.Add(new MatchedDropdownLine(txt, row.Bounds, rankScore, ConfirmedDropdownVisible: true));
                }
            }

            if (scored.Count > 0)
            {
                return scored.OrderByDescending(x => x.Score).ThenBy(x => x.Bounds.Y).First();
            }

            // Trust WeChat's #1 contact search result ONLY inside the filtered「联系人」section!
            // NEVER blindly click the #1 item under「最常使用」(unfiltered recent chats before search finishes).
            if (validContactRows.Count > 0 && explicitContactHeader is not null)
            {
                var first = validContactRows
                    .OrderBy(r => r.IsSubtitle ? 1 : 0)
                    .ThenBy(r => r.Bounds.Y)
                    .First();
                AppServices.Logs.Info("OCR", $"下拉框「联系人」区按微信默认排序选取首条结果：「{first.Text}」（搜索键=「{searchKey}」）");
                return new MatchedDropdownLine(first.Text, first.Bounds, 0.75, ConfirmedDropdownVisible: true);
            }

            return null;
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
        /// Verifies the right-pane chat header using <see cref="VerifyOpenedChatTitle"/>; if the broad strip reads a
        /// suspiciously short or partially matching title (e.g. 2-char CJK「文羽」collapsed to single-char「文」on
        /// wide monitors), runs an automatic ~20ms zoomed sub-crop OCR of ONLY the right-pane header strip
        /// (<c>[DividerX+2 .. +74% right pane] × [0.16*HeaderBottomY .. HeaderBottomY-1]</c>) before deciding.
        /// Never relaxes matching strictness — still requires full strict title + group/private polarity match.
        /// </summary>
        private static async Task<(bool Ok, string DetectedHeader, PixelRect? MatchedBounds)> VerifyOpenedChatTitleWithPrecisionZoomAsync(
            TopBarCaptureResult cap,
            string targetName,
            bool isGroup,
            bool requireGroupHint,
            CancellationToken ct)
        {
            var initial = VerifyOpenedChatTitle(cap, targetName, isGroup, requireGroupHint);
            if (initial.Ok || cap.DividerX <= 0 || cap.HeaderBottomY <= 24)
            {
                return initial;
            }

            string detectedCore = OcrTextMatcher.ExtractTitleCore(initial.DetectedHeader);
            string targetCore = OcrTextMatcher.ExtractTitleCore(targetName);
            bool worthZoom = initial.DetectedHeader.Contains("未识别", StringComparison.Ordinal) ||
                             detectedCore.Length <= 3 ||
                             (!string.IsNullOrEmpty(detectedCore) && detectedCore.Any(ch => targetCore.Contains(ch)));
            if (!worthZoom)
            {
                return initial;
            }

            try
            {
                int rightPaneW = cap.CropRect.Width - cap.DividerX;
                if (rightPaneW < 140) return initial;

                int localX = cap.DividerX + 2;
                int localY = Math.Max(0, (int)Math.Round(cap.HeaderBottomY * 0.16));
                int subW = Math.Clamp((int)Math.Round(rightPaneW * 0.74), 120, Math.Max(120, cap.CropRect.Width - localX - 4));
                int subH = Math.Clamp(cap.HeaderBottomY - localY - 1, 24, 120);
                if (subW < 80 || subH < 20) return initial;

                int screenLeft = cap.CropRect.Left + localX;
                int screenTop = cap.CropRect.Top + localY;

                using var subBmp = await Task.Run(
                    () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(screenLeft, screenTop, subW, subH),
                    ct);
                var subOcr = await AppServices.Ocr.RapidEngine.RecognizeTightTitleAsync(subBmp, ct);
                if (subOcr.Lines.Count == 0) return initial;

                // Map tight-crop boxes back into cap's image coordinate system and evaluate with the exact same strict verifier
                double sxScale = cap.CropRect.Width > 0 ? (double)cap.Ocr.ImageWidth / cap.CropRect.Width : 1.0;
                double syScale = cap.CropRect.Height > 0 ? (double)cap.Ocr.ImageHeight / cap.CropRect.Height : 1.0;
                var projectedLines = subOcr.Lines
                    .Select(l => new OcrLineResult
                    {
                        Index = l.Index,
                        Text = l.Text,
                        Confidence = l.Confidence,
                        Bounds = new PixelRect(
                            (localX + l.Bounds.X) * sxScale,
                            (localY + l.Bounds.Y) * syScale,
                            l.Bounds.Width * sxScale,
                            l.Bounds.Height * syScale)
                    })
                    .ToList();

                var projectedOcr = new OcrRecognitionResult
                {
                    EngineId = subOcr.EngineId,
                    EngineName = subOcr.EngineName,
                    LanguageTag = subOcr.LanguageTag,
                    ImageWidth = cap.Ocr.ImageWidth,
                    ImageHeight = cap.Ocr.ImageHeight,
                    ElapsedMilliseconds = subOcr.ElapsedMilliseconds,
                    Lines = projectedLines,
                    FullText = subOcr.FullText
                };

                var zoomed = VerifyOpenedChatTitle(projectedOcr, targetName, isGroup, cap.DividerX, cap.HeaderBottomY, requireGroupHint);
                if (zoomed.Ok)
                {
                    AppServices.Logs.Info("OCR",
                        $"右侧标题栏局部放大精扫命中「{zoomed.DetectedHeader}」（主视图原识别=「{initial.DetectedHeader}」，耗时 {subOcr.ElapsedMilliseconds} ms）");
                    return zoomed;
                }

                // If still mismatch, prefer the clearer non-empty zoomed header for diagnostics
                if (!zoomed.DetectedHeader.Contains("未识别", StringComparison.Ordinal) &&
                    zoomed.DetectedHeader.Length > initial.DetectedHeader.Length)
                {
                    return zoomed;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            return initial;
        }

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
            CancellationToken ct,
            bool isStandalone = false)
        {
            var visRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: true);
            uint dpi = Win32WindowHelper.GetDpiForWindow(hwnd);
            lock (ComposerGeomLock)
            {
                foreach (var kv in ComposerGeomCache)
                {
                    if (kv.Key.IsStandalone == isStandalone &&
                        kv.Key.Dpi == dpi &&
                        Math.Abs(kv.Key.VisW - visRect.Width) <= 8 &&
                        Math.Abs(kv.Key.VisH - visRect.Height) <= 8)
                    {
                        return (
                            visRect.Left + kv.Value.RelInputX,
                            visRect.Top + kv.Value.RelInputY,
                            visRect.Left + kv.Value.RelSendX,
                            visRect.Top + kv.Value.RelSendY,
                            true);
                    }
                }
            }

            static void StoreComposerGeom(bool standalone, int visW, int visH, uint winDpi, int relInX, int relInY, int relSX, int relSY)
            {
                lock (ComposerGeomLock)
                {
                    if (ComposerGeomCache.Count >= 16)
                    {
                        ComposerGeomCache.Clear();
                    }
                    ComposerGeomCache[new ComposerGeomCacheKey(standalone, visW, visH, winDpi)] =
                        new ComposerGeomCacheValue(relInX, relInY, relSX, relSY);
                }
            }

            // UIA-First (~5ms, 0 OCR): locate composer Edit &「发送」button directly from Windows UI Automation tree
            if (UiAutomationHelper.TryLocateInputAndSendControls(
                    hwnd, visRect, out int uInX, out int uInY, out int uSendX, out int uSendY, out bool uHasSend) &&
                uHasSend)
            {
                StoreComposerGeom(isStandalone, visRect.Width, visRect.Height, dpi,
                    uInX - visRect.Left, uInY - visRect.Top, uSendX - visRect.Left, uSendY - visRect.Top);
                AppServices.Logs.Info("AUTO", $"UIA 免 OCR 定位输入框({uInX},{uInY})与发送按钮({uSendX},{uSendY})。");
                return (uInX, uInY, uSendX, uSendY, true);
            }

            double effectiveScale = Math.Max(scale, Math.Min(visRect.Width / 1040.0, visRect.Height / 720.0));

            var sendCapture = await CaptureBottomRightRoiAsync(hwnd, visRect, isStandalone ? "独立窗定位发送按钮" : "定位发送按钮", ct, isStandalone);
            if (sendCapture is not null)
            {
                var (sendOcr, sendRect) = sendCapture.Value;
                var sendBtnLine = OcrTextMatcher.LocateSendButtonInRoi(sendOcr);
                if (sendBtnLine is not null)
                {
                    OcrVisualOverlay.ShowOcrResult(
                        sendRect, sendOcr, isStandalone ? "独立窗定位发送按钮" : "定位发送按钮",
                        verdictText: $"✓ 命中：{sendBtnLine.Text.Trim()}",
                        tone: OcrVisualTone.Success,
                        matchedBounds: sendBtnLine.Bounds,
                        matchedTag: "发送按钮");
                    var (sendX, sendY) = OcrRpaHelper.ImageCenterToScreen(sendRect, sendOcr, sendBtnLine.Bounds);

                    // Measured WeChat 4.x composer geometry: top border sits at ~83.5%-84.3% height, toolbar/Send row
                    // sits at ~95.9% height, so text input sweet spot is squarely at sendY - 48*effectiveScale (~89.2% height).
                    // Standalone pop-out chat windows have NO left sidebar, so inputX spans the full window width (~40%).
                    int inputX = isStandalone
                        ? (int)Math.Round(Math.Clamp(
                            visRect.Left + visRect.Width * 0.40,
                            visRect.Left + visRect.Width * 0.12,
                            Math.Max(visRect.Left + visRect.Width * 0.14, sendX - 45 * effectiveScale)))
                        : (int)Math.Round(Math.Clamp(
                            visRect.Left + visRect.Width * 0.58,
                            visRect.Left + visRect.Width * 0.46,
                            sendX - 50 * effectiveScale));
                    int minInputY = visRect.Top + (int)Math.Round(visRect.Height * (isStandalone ? 0.840 : 0.870));
                    int maxInputY = Math.Max(minInputY, sendY - (int)Math.Round(28 * effectiveScale));
                    int inputY = Math.Clamp(sendY - (int)Math.Round(48 * effectiveScale), minInputY, maxInputY);

                    StoreComposerGeom(isStandalone, visRect.Width, visRect.Height, dpi,
                        inputX - visRect.Left, inputY - visRect.Top, sendX - visRect.Left, sendY - visRect.Top);

                    return (inputX, inputY, sendX, sendY, true);
                }
            }

            // Fallback when「发送」is faint gray (empty input box)
            int fbInputX = visRect.Left + (int)Math.Round(visRect.Width * (isStandalone ? 0.40 : 0.58));
            int fbInputY = visRect.Top + (int)Math.Round(visRect.Height * (isStandalone ? 0.885 : 0.892));
            return (fbInputX, fbInputY, 0, 0, false);
        }

        private async Task<(bool Ok, string DetectedHeader, nint PoppedStandaloneHwnd)> TryLocateGroupInSessionListAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            string targetGroupName,
            bool isGroup,
            bool verifyTitle,
            int detectedDividerX,
            int slowPad,
            CancellationToken ct,
            int maxPasses = 2,
            double minMatchScore = 0.74,
            bool tryAutoPopout = false)
        {
            try
            {
                string targetCore = OcrTextMatcher.ExtractTitleCore(targetGroupName);
                if (string.IsNullOrEmpty(targetCore)) return (false, string.Empty, nint.Zero);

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

                // Right-pane header rect for fast dynamic visual-change wait after clicking a session row
                int hdrLeft = Math.Min(visRect.Right - 80, maxRight + 12);
                int hdrH = Math.Clamp((int)Math.Round(visRect.Height * 0.12), 54, 130);
                var rightHeaderRect = new Win32WindowHelper.RECT
                {
                    Left = hdrLeft,
                    Top = visRect.Top,
                    Right = visRect.Right,
                    Bottom = Math.Min(visRect.Bottom, visRect.Top + hdrH)
                };

                async Task<WeChatWindowService.StandaloneChatWindowMatch?> WaitForPoppedStandaloneAsync()
                {
                    bool hasCollision = HasCollidingPrivateFriend(targetGroupName, isGroup);
                    int waited = 0;
                    int maxPopWait = 360 + slowPad / 2;
                    while (waited < maxPopWait && !ct.IsCancellationRequested)
                    {
                        await Task.Delay(45, ct);
                        waited += 45;
                        var popped = AppServices.WeChatWindows.FindStandaloneWeChatChatWindow(targetGroupName, isGroup, hasCollision);
                        if (popped is not null)
                        {
                            return popped;
                        }
                    }
                    return null;
                }

                int totalPasses = Math.Clamp(maxPasses, 1, 2);
                for (int pass = 0; pass < totalPasses; pass++)
                {
                    if (Win32WindowHelper.IsEscapePressed()) return (false, string.Empty, nint.Zero);

                    // UIA-First (~5ms, 0 OCR): locate target session row directly in left pane before capturing & running RapidOCR
                    if (UiAutomationHelper.TryFindLeftPaneTarget(
                            hwnd, visRect, targetGroupName, isGroup, minMatchScore, out string uiaHitName, out var uiaBounds))
                    {
                        int ucx = uiaBounds.Left + uiaBounds.Width / 2;
                        int ucy = uiaBounds.Top + uiaBounds.Height / 2;
                        AppServices.Logs.Info("AUTO",
                            $"UIA 免 OCR 命中左侧会话列表「{uiaHitName}」-> {(tryAutoPopout ? "双击弹独立窗" : "点击")} ({ucx},{ucy})");

                        byte[]? beforeUiaHdrBgra = Win32WindowHelper.CaptureScreenRectBgra(
                            rightHeaderRect.Left, rightHeaderRect.Top, rightHeaderRect.Width, rightHeaderRect.Height);

                        if (tryAutoPopout)
                        {
                            Win32WindowHelper.DoubleClickAt(ucx, ucy, hwnd, $"UIA双击弹出独立窗「{targetGroupName}」", skipReactivate: true);
                            var popped = await WaitForPoppedStandaloneAsync();
                            if (popped is not null)
                            {
                                return (true, popped.Title, popped.Hwnd);
                            }
                        }
                        else
                        {
                            Win32WindowHelper.LeftClickAt(ucx, ucy, hwnd, $"UIA点击会话列表{(isGroup ? "群" : "私聊")}「{targetGroupName}」", skipReactivate: true);
                        }

                        _ = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                            rightHeaderRect, beforeUiaHdrBgra,
                            minDiffPixels: 24, maxWaitMs: 360 + slowPad, pollIntervalMs: 35, settleMs: 45, pixelStep: 2, ct: ct);

                        if (UiAutomationHelper.TryConfirmAlreadyInTargetChat(
                                hwnd, visRect, targetGroupName, isGroup, requireGroupHint: false, out string uiaAfterHeader))
                        {
                            return (true, uiaAfterHeader, nint.Zero);
                        }

                        var verifyUiaTop = await CaptureTopBarRoiAsync(hwnd, rawRect, "UIA点击会话后核验标题", ct);
                        if (verifyUiaTop is not null)
                        {
                            var (okUiaTitle, headerUia, hdrBoundsUia) = await VerifyOpenedChatTitleWithPrecisionZoomAsync(
                                verifyUiaTop, targetGroupName, isGroup, requireGroupHint: false, ct);
                            if (okUiaTitle || !verifyTitle)
                            {
                                ShowTopBarVerdict(
                                    verifyUiaTop, "UIA点击会话后核验标题",
                                    verdictText: $"✓ 标题核验通过：{headerUia}",
                                    tone: OcrVisualTone.Success,
                                    matchedBounds: hdrBoundsUia,
                                    matchedTag: isGroup ? "目标群" : "目标私聊");
                                return (true, headerUia, nint.Zero);
                            }
                        }
                    }

                    using var bmp = await Task.Run(
                        () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(cropRect.Left, cropRect.Top, cropRect.Width, cropRect.Height),
                        ct);
                    var ocr = await AppServices.Ocr.RapidEngine.RecognizeAsync(bmp, ct);
                    if (ocr.Lines.Count == 0) continue;

                    // Filter out right-aligned timestamps and obvious preview lines FIRST, then merge same-row fragments
                    // so spaced titles like "大数据25" + "刘德康" evaluate as one complete row!
                    var sessionBoxes = ocr.Lines
                        .Where(line =>
                        {
                            string rawText = line.Text.Trim();
                            if (string.IsNullOrWhiteSpace(rawText)) return false;
                            if (line.Bounds.X > ocr.ImageWidth * 0.66 && OcrTextMatcher.IsSessionTimestamp(rawText)) return false;
                            if (OcrTextMatcher.LooksLikeSessionPreviewLine(rawText, targetGroupName)) return false;
                            return true;
                        })
                        .OrderBy(l => l.Bounds.Y)
                        .ThenBy(l => l.Bounds.X)
                        .ToList();

                    var mergedSessions = OcrTextMatcher.MergeSameRowFragments(sessionBoxes);

                    (string Text, PixelRect Bounds)? bestRow = null;
                    double bestScore = 0;
                    foreach (var row in mergedSessions)
                    {
                        double score = OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetGroupName, row.Text);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestRow = row;
                        }
                    }

                    if (bestRow is { } hit && bestScore >= minMatchScore)
                    {
                        OcrVisualOverlay.ShowOcrResult(
                            cropRect, ocr, totalPasses == 1 ? "左侧最近会话直点快切" : "左侧会话列表兜底定位",
                            verdictText: $"✓ 命中：{hit.Text}",
                            tone: OcrVisualTone.Success,
                            matchedBounds: hit.Bounds,
                            matchedTag: "会话命中");
                        var (cx, cy) = OcrRpaHelper.ImageCenterToScreen(cropRect, ocr, hit.Bounds);
                        AppServices.Logs.Info("AUTO",
                            $"左侧会话列表{(totalPasses == 1 ? "直点快切" : "兜底")}命中「{hit.Text}」(匹配分={bestScore:F2}) -> {(tryAutoPopout ? "双击弹独立窗" : "点击")} ({cx},{cy})");

                        byte[]? beforeHdrBgra = Win32WindowHelper.CaptureScreenRectBgra(
                            rightHeaderRect.Left, rightHeaderRect.Top, rightHeaderRect.Width, rightHeaderRect.Height);

                        if (tryAutoPopout)
                        {
                            Win32WindowHelper.DoubleClickAt(cx, cy, hwnd, $"双击弹出独立窗「{targetGroupName}」", skipReactivate: true);
                            var popped = await WaitForPoppedStandaloneAsync();
                            if (popped is not null)
                            {
                                return (true, popped.Title, popped.Hwnd);
                            }
                        }
                        else
                        {
                            Win32WindowHelper.LeftClickAt(cx, cy, hwnd, $"点击会话列表{(isGroup ? "群" : "私聊")}「{targetGroupName}」", skipReactivate: true);
                        }

                        _ = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                            rightHeaderRect, beforeHdrBgra,
                            minDiffPixels: 24, maxWaitMs: 360 + slowPad, pollIntervalMs: 35, settleMs: 45, pixelStep: 2, ct: ct);

                        var verifyTop = await CaptureTopBarRoiAsync(hwnd, rawRect, "会话列表点击后核验标题", ct);
                        if (verifyTop is not null)
                        {
                            var (okTitle, header, hdrBounds) = await VerifyOpenedChatTitleWithPrecisionZoomAsync(
                                verifyTop, targetGroupName, isGroup, requireGroupHint: false, ct);
                            if (okTitle || !verifyTitle)
                            {
                                ShowTopBarVerdict(
                                    verifyTop, "会话列表点击后核验标题",
                                    verdictText: $"✓ 标题核验通过：{header}",
                                    tone: OcrVisualTone.Success,
                                    matchedBounds: hdrBounds,
                                    matchedTag: isGroup ? "目标群" : "目标私聊");
                                return (true, header, nint.Zero);
                            }
                            OcrVisualOverlay.AnnotateLastResult(
                                $"⚠ 点击后标题「{header}」≠「{targetGroupName}」",
                                OcrVisualTone.Warning);
                        }
                    }

                    if (pass == 0 && totalPasses > 1)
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
            return (false, string.Empty, nint.Zero);
        }
    }
}
