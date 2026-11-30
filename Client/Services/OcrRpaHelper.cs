using Client.Models;
using Windows.Graphics.Imaging;

namespace Client.Services
{
    /// <summary>
    /// Shared desktop OCR-RPA runtime primitives used across Personal WeChat, Enterprise WeCom,
    /// and Friend Auto-Accept executors:
    /// - RAII overlay &amp; clipboard backup/restore scopes
    /// - Screen/image coordinate mapping
    /// - Unified cropped window BitBlt + RapidOCR + HUD overlay capture
    /// - WeChat dual-divider pixel detector (vertical pane splitter + horizontal header divider)
    /// - Unified group @mention candidate popup OCR helper
    /// </summary>
    internal static class OcrRpaHelper
    {
        /// <summary>
        /// Temporarily applies click/OCR desktop overlay visibility settings and guarantees restoring
        /// the previous values on scope exit.
        /// </summary>
        internal readonly struct RpaOverlayScope : IDisposable
        {
            private readonly bool _prevClick;
            private readonly bool _prevOcr;

            public RpaOverlayScope(bool enableClickOverlay, bool enableOcrOverlay)
            {
                _prevClick = ClickVisualOverlay.IsEnabled;
                _prevOcr = OcrVisualOverlay.IsEnabled;
                ClickVisualOverlay.IsEnabled = enableClickOverlay;
                OcrVisualOverlay.IsEnabled = enableOcrOverlay;
            }

            public static RpaOverlayScope FromSettings(AppSettingsData cfg, bool clickOverlayFactor = true) =>
                new(cfg.RpaShowClickOverlay && clickOverlayFactor, cfg.RpaShowOcrOverlay);

            public void Dispose()
            {
                ClickVisualOverlay.IsEnabled = _prevClick;
                OcrVisualOverlay.IsEnabled = _prevOcr;
            }
        }

        /// <summary>
        /// Optionally snapshots the user's Unicode clipboard text at the start of an RPA flow and
        /// restores it once the flow ends if the clipboard was touched.
        /// </summary>
        internal sealed class ClipboardBackupScope : IDisposable
        {
            private readonly bool _shouldRestore;
            private readonly string? _savedText;
            private bool _touched;
            private bool _restored;

            public ClipboardBackupScope(bool shouldRestore)
            {
                _shouldRestore = shouldRestore;
                _savedText = shouldRestore ? Win32WindowHelper.TryGetClipboardUnicodeText() : null;
            }

            public void MarkTouched() => _touched = true;

            public async Task RestoreAsync(int delayMs = 0)
            {
                if (_restored || !_touched || !_shouldRestore || _savedText is null) return;
                _restored = true;
                try
                {
                    if (delayMs > 0)
                    {
                        await Task.Delay(delayMs, CancellationToken.None);
                    }
                    _ = Win32WindowHelper.SetClipboardUnicodeText(_savedText);
                }
                catch { }
            }

            public void Dispose()
            {
                if (_restored || !_touched || !_shouldRestore || _savedText is null) return;
                _restored = true;
                try
                {
                    _ = Win32WindowHelper.SetClipboardUnicodeText(_savedText);
                }
                catch { }
            }
        }

        internal static (int ScreenX, int ScreenY) ImageToScreen(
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

        internal static (int ScreenX, int ScreenY) ImageCenterToScreen(
            Win32WindowHelper.RECT cropRect,
            OcrRecognitionResult ocr,
            PixelRect bounds) =>
            ImageToScreen(cropRect, ocr, bounds.X + bounds.Width * 0.5, bounds.Y + bounds.Height * 0.5);

        /// <summary>
        /// Resolves the freshest live window rectangle (preferring DWM extended visible bounds when requested)
        /// with safe fallback to <paramref name="fallbackRect"/>.
        /// </summary>
        internal static Win32WindowHelper.RECT GetEffectiveWindowRect(
            nint hwnd,
            Win32WindowHelper.RECT fallbackRect,
            bool preferVisibleBounds = true,
            int minWidth = 300,
            int minHeight = 250)
        {
            if (preferVisibleBounds &&
                Win32WindowHelper.GetVisibleWindowRect(hwnd, out var visRect) &&
                visRect.Width >= minWidth && visRect.Height >= minHeight)
            {
                return visRect;
            }
            if (Win32WindowHelper.GetWindowRect(hwnd, out var curRect) &&
                curRect.Width >= minWidth && curRect.Height >= minHeight)
            {
                return curRect;
            }
            return fallbackRect;
        }

        /// <summary>
        /// Hides click ripples, captures a fractional ROI over <paramref name="hwnd"/> via screen-composited BitBlt,
        /// runs RapidOCR PP-OCRv5, and optionally displays the result on the desktop OCR HUD.
        /// </summary>
        internal static async Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureWindowCropAndOcrAsync(
            nint hwnd,
            Win32WindowHelper.RECT fallbackRect,
            double fracX,
            double fracY,
            double fracW,
            double fracH,
            string stageLabel,
            CancellationToken ct,
            int settleDelayMs = 35,
            bool showOverlay = true,
            bool preferVisibleBounds = false)
        {
            ClickVisualOverlay.HideImmediately();
            if (settleDelayMs > 0)
            {
                await Task.Delay(settleDelayMs, ct);
            }

            var rawRect = GetEffectiveWindowRect(hwnd, fallbackRect, preferVisibleBounds);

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
            if (showOverlay)
            {
                OcrVisualOverlay.ShowOcrResult(cropRect, ocr, stageLabel);
            }
            return (ocr, cropRect);
        }

        /// <summary>
        /// Dynamically locates BOTH WeChat's vertical left/right pane splitter (<c>DividerX</c>) and
        /// horizontal right-pane header divider (<c>HeaderBottomY</c>) directly from captured bitmap pixels.
        /// Works identically on generous 17.5% upper strips AND 100% full-window captures across Light/Dark themes,
        /// 100%~200% DPI, and narrow/wide user-dragged sidebars.
        /// </summary>
        internal static (int DividerX, int HeaderBottomY) DetectWeChatLayoutDividers(
            SoftwareBitmap bmp,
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

        /// <summary>
        /// Pixel-verified native group @mention automation (Plan B) for Personal WeChat 4.x and Enterprise WeCom 5.x:
        /// 1. Captures a before-typing BGRA baseline over a wide left-anchored ROI (5.5%..68% window width) that covers
        ///    WeChat 4.x's overhanging @ popup above the left edge of the composer.
        /// 2. Types "@" (with Shift+2 fallback if KEYEVENTF_UNICODE didn't open a popup) + target name.
        /// 3. Uses before/after pixel diff strictly ABOVE the typed "@xxx" line to isolate ONLY the floating popup card
        ///    (immune to left-sidebar rows and chat history bubbles!).
        /// 4. Clicks the best matching (or first) candidate strictly inside the popup card, confirms the popup closed,
        ///    and NEVER blindly presses Enter when no popup is visible (eliminating standalone "@xxx" misfires!).
        /// 5. If no popup appears (e.g. special symbol / renamed member), cleanly clears the partial "@xxx" and returns
        ///    <c>false</c> so the caller falls back to plain-text "@name " prepended onto the reply body.
        /// </summary>
        internal static async Task<bool> TryInsertNativeAtMentionAsync(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            double scale,
            int inputY,
            string rawAtName,
            int slowPad,
            bool hasPriorContentInInput,
            string stageLabel,
            string logTag,
            CancellationToken ct)
        {
            string trimmed = (rawAtName ?? string.Empty).Trim();
            string targetLabel = trimmed.Equals("notify@all", StringComparison.OrdinalIgnoreCase)
                ? "所有人"
                : trimmed.TrimStart('@', '＠').Trim();
            if (string.IsNullOrWhiteSpace(targetLabel)) return false;

            int roiLeft = visRect.Left + (int)Math.Round(visRect.Width * 0.055);
            int roiRight = Math.Min(visRect.Right - 16, visRect.Left + (int)Math.Round(visRect.Width * 0.68));
            int roiTop = Math.Max(visRect.Top + (int)Math.Round(visRect.Height * 0.16), inputY - (int)Math.Round(400 * scale));
            int roiBottom = Math.Max(roiTop + 64, inputY - (int)Math.Round(6 * scale));
            int roiW = roiRight - roiLeft;
            int roiH = roiBottom - roiTop;
            if (roiW < 100 || roiH < 60) return false;

            var popupRect = new Win32WindowHelper.RECT
            {
                Left = roiLeft,
                Top = roiTop,
                Right = roiRight,
                Bottom = roiBottom
            };

            ClickVisualOverlay.HideImmediately();
            byte[]? beforePopupBgra = Win32WindowHelper.CaptureScreenRectBgra(roiLeft, roiTop, roiW, roiH);

            // Step 1: Type "@" and verify whether a candidate popup actually appeared; if not, retry with Shift+2
            Win32WindowHelper.SendUnicodeText("@");
            await Task.Delay(200 + slowPad / 2, ct);

            if (beforePopupBgra is not null)
            {
                byte[]? afterAtBgra = Win32WindowHelper.CaptureScreenRectBgra(roiLeft, roiTop, roiW, roiH);
                if (afterAtBgra is not null)
                {
                    var probe = DetectChangedPopupRegion(beforePopupBgra, afterAtBgra, roiW, roiH, roiH, scale);
                    if (!probe.Found)
                    {
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_BACK);
                        await Task.Delay(60, ct);
                        Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_SHIFT, Win32WindowHelper.VK_2);
                        await Task.Delay(220 + slowPad / 2, ct);
                    }
                }
            }

            // Step 2: Type target display name to filter the popup
            Win32WindowHelper.SendUnicodeText(targetLabel);
            await Task.Delay(260 + slowPad / 2, ct);

            // Step 3: Capture popup ROI, run OCR, and isolate ONLY the pixel-changed popup card above the typed "@xxx" line
            try
            {
                ClickVisualOverlay.HideImmediately();
                using var afterBmp = await Task.Run(
                    () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(roiLeft, roiTop, roiW, roiH),
                    ct);
                byte[] afterPopupBgra = AvatarImageService.CopyBgraPixels(afterBmp);
                var ocr = await AppServices.Ocr.RapidEngine.RecognizeAsync(afterBmp, ct);

                // If OCR spotted the typed "@xxx" inside the bottom of the ROI (top of input box),
                // clamp popup detection strictly ABOVE it so we never confuse the input box with the popup!
                int maxPopupY = roiH;
                var typedAtLine = ocr.Lines
                    .Where(l =>
                    {
                        string t = l.Text.Trim();
                        return (t.StartsWith('@') || t.StartsWith('＠')) &&
                               (l.Bounds.Y + l.Bounds.Height * 0.5) >= ocr.ImageHeight * 0.55;
                    })
                    .OrderBy(l => l.Bounds.Y)
                    .FirstOrDefault();
                if (typedAtLine is not null && ocr.ImageHeight > 0)
                {
                    double yScale = roiH / (double)ocr.ImageHeight;
                    maxPopupY = Math.Clamp((int)Math.Floor(typedAtLine.Bounds.Y * yScale) - 4, 28, roiH);
                }

                var popupRegion = beforePopupBgra is not null
                    ? DetectChangedPopupRegion(beforePopupBgra, afterPopupBgra, roiW, roiH, maxPopupY, scale)
                    : (Found: false, Bounds: default(PixelRect), ChangedPixels: 0);

                if (popupRegion.Found)
                {
                    double scaleX = ocr.ImageWidth > 0 ? ocr.ImageWidth / (double)roiW : 1.0;
                    double scaleY = ocr.ImageHeight > 0 ? ocr.ImageHeight / (double)roiH : 1.0;
                    double pLeft = popupRegion.Bounds.X * scaleX - 6;
                    double pTop = popupRegion.Bounds.Y * scaleY - 6;
                    double pRight = (popupRegion.Bounds.X + popupRegion.Bounds.Width) * scaleX + 6;
                    double pBottom = (popupRegion.Bounds.Y + popupRegion.Bounds.Height) * scaleY + 6;

                    var inPopupLines = ocr.Lines
                        .Where(l =>
                        {
                            string t = l.Text.Trim();
                            if (string.IsNullOrWhiteSpace(t) || t.StartsWith('@') || t.StartsWith('＠')) return false;
                            double cx = l.Bounds.X + l.Bounds.Width * 0.5;
                            double cy = l.Bounds.Y + l.Bounds.Height * 0.5;
                            return cx >= pLeft && cx <= pRight && cy >= pTop && cy <= pBottom;
                        })
                        .OrderBy(l => l.Bounds.Y)
                        .ToList();

                    string targetNorm = OcrTextMatcher.NormalizeChatTitle(targetLabel);
                    OcrLineResult? bestLine = null;
                    double bestScore = 0;
                    foreach (var line in inPopupLines)
                    {
                        double score = OcrTextMatcher.ComputeFuzzyTokenSimilarity(
                            targetNorm,
                            OcrTextMatcher.NormalizeChatTitle(line.Text.Trim()));
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestLine = line;
                        }
                    }

                    int clickX;
                    int clickY;
                    string clickDesc;
                    PixelRect highlightBounds;

                    if (bestLine is not null && bestScore >= 0.45)
                    {
                        (clickX, clickY) = ImageCenterToScreen(popupRect, ocr, bestLine.Bounds);
                        clickDesc = $"点击@候选「{bestLine.Text.Trim()}」(匹配分={bestScore:F2})";
                        highlightBounds = bestLine.Bounds;
                    }
                    else if (inPopupLines.Count > 0)
                    {
                        // Popup is already filtered by WeChat to the matching member(s); click its first entry
                        var firstLine = inPopupLines[0];
                        (clickX, clickY) = ImageCenterToScreen(popupRect, ocr, firstLine.Bounds);
                        clickDesc = $"点击@候选首项「{firstLine.Text.Trim()}」";
                        highlightBounds = firstLine.Bounds;
                    }
                    else
                    {
                        // Pure emoji/icon name that OCR couldn't read, but pixel diff proved the popup card is open
                        clickX = roiLeft + (int)Math.Round(popupRegion.Bounds.X + popupRegion.Bounds.Width * 0.55);
                        clickY = roiTop + (int)Math.Round(popupRegion.Bounds.Y + Math.Min(popupRegion.Bounds.Height * 0.5, 26 * scale));
                        clickDesc = $"点击@弹窗首行(像素定位 {popupRegion.Bounds.Width:F0}x{popupRegion.Bounds.Height:F0})";
                        highlightBounds = new PixelRect(
                            popupRegion.Bounds.X * scaleX,
                            popupRegion.Bounds.Y * scaleY,
                            popupRegion.Bounds.Width * scaleX,
                            Math.Min(popupRegion.Bounds.Height, 48 * scale) * scaleY);
                    }

                    // Click FIRST before showing HUD overlay so transient Qt6 popup never races
                    Win32WindowHelper.LeftClickAt(clickX, clickY, hwnd, clickDesc, skipReactivate: true);
                    OcrVisualOverlay.ShowOcrResult(
                        popupRect, ocr, stageLabel,
                        verdictText: $"✓ {clickDesc}",
                        tone: OcrVisualTone.Success,
                        matchedBounds: highlightBounds,
                        matchedTag: "@成员");

                    await Task.Delay(170 + slowPad / 2, ct);

                    // Verify popup actually closed; ONLY if pixel diff proves the popup is STILL open, press Enter once
                    if (beforePopupBgra is not null)
                    {
                        byte[]? verifyBgra = Win32WindowHelper.CaptureScreenRectBgra(roiLeft, roiTop, roiW, roiH);
                        if (verifyBgra is not null)
                        {
                            var stillOpen = DetectChangedPopupRegion(beforePopupBgra, verifyBgra, roiW, roiH, maxPopupY, scale);
                            if (stillOpen.Found)
                            {
                                AppServices.Logs.Info(logTag, $"群内 @「{targetLabel}」点击后弹窗仍在，补发一次回车确认选中...");
                                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                                await Task.Delay(150 + slowPad / 2, ct);

                                byte[]? verify2 = Win32WindowHelper.CaptureScreenRectBgra(roiLeft, roiTop, roiW, roiH);
                                if (verify2 is not null && DetectChangedPopupRegion(beforePopupBgra, verify2, roiW, roiH, maxPopupY, scale).Found)
                                {
                                    // Still stuck -> dismiss popup with ESC so it never swallows the upcoming Ctrl+V!
                                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                                    await Task.Delay(100, ct);
                                }
                            }
                        }
                    }

                    AppServices.Logs.Success(logTag, $"群内原生 @「{targetLabel}」已选中（{clickDesc}）。");
                    return true;
                }

                OcrVisualOverlay.ShowOcrResult(
                    popupRect, ocr, stageLabel,
                    verdictText: $"未见 @{targetLabel} 候选弹窗，自动回退纯文本",
                    tone: OcrVisualTone.Warning);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppServices.Logs.Warn(logTag, $"群内 @ 弹窗识别异常，自动回退纯文本：{ex.Message}");
            }

            // Safe fallback when NO popup appeared (never press VK_RETURN here — that would send "@xxx" alone!)
            AppServices.Logs.Warn(logTag, $"群内 @「{targetLabel}」未检测到候选弹窗（已禁止盲按回车），自动回退纯文本拼接。");
            if (!hasPriorContentInInput)
            {
                Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_A);
                await Task.Delay(40, ct);
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_BACK);
                await Task.Delay(70, ct);
                return false; // Caller prepends "@targetLabel " into cleanReply for atomic Ctrl+V
            }
            else
            {
                // A previous real @mention is already in the input box: keep "@targetLabel " inline with a trailing space
                Win32WindowHelper.SendUnicodeText(" ");
                await Task.Delay(50, ct);
                return true;
            }
        }

        /// <summary>
        /// Isolates the floating @mention candidate popup card by comparing BGRA pixels before vs after typing "@xxx"
        /// strictly above <paramref name="maxYExclusive"/>, returning the bottom-most dense changed rectangle.
        /// </summary>
        internal static (bool Found, PixelRect Bounds, int ChangedPixels) DetectChangedPopupRegion(
            byte[] beforeBgra,
            byte[] afterBgra,
            int width,
            int height,
            int maxYExclusive,
            double scale)
        {
            int limitY = Math.Clamp(maxYExclusive, 0, height);
            if (width <= 0 || limitY <= 0 || beforeBgra.Length < width * limitY * 4 || afterBgra.Length < width * limitY * 4)
            {
                return (false, default, 0);
            }

            int minRowChanged = Math.Max(22, (int)Math.Round(38 * scale));
            int minBandHeight = Math.Max(26, (int)Math.Round(30 * scale));
            int minBandWidth = Math.Max(70, (int)Math.Round(90 * scale));
            int maxVerticalGap = Math.Max(3, (int)Math.Round(4 * scale));

            var rowCounts = new int[limitY];
            var rowMinX = new int[limitY];
            var rowMaxX = new int[limitY];

            for (int y = 0; y < limitY; y++)
            {
                int rowOff = y * width * 4;
                int count = 0;
                int minX = width;
                int maxX = -1;
                for (int x = 0; x < width; x++)
                {
                    int idx = rowOff + x * 4;
                    int delta = Math.Abs(beforeBgra[idx] - afterBgra[idx]) +
                                Math.Abs(beforeBgra[idx + 1] - afterBgra[idx + 1]) +
                                Math.Abs(beforeBgra[idx + 2] - afterBgra[idx + 2]);
                    if (delta > 18)
                    {
                        count++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                    }
                }
                rowCounts[y] = count;
                rowMinX[y] = minX;
                rowMaxX[y] = maxX;
            }

            // Collect contiguous vertical bands of dense changed rows (bottom-most qualifying band = floating @ popup)
            bool found = false;
            PixelRect bestBounds = default;
            int bestChanged = 0;

            int yStart = -1;
            int yLast = -1;
            int gap = 0;
            int bandMinX = width;
            int bandMaxX = -1;
            int bandChanged = 0;

            void FlushBand()
            {
                if (yStart < 0) return;
                int bh = yLast - yStart + 1;
                int bw = bandMaxX - bandMinX + 1;
                if (bh >= minBandHeight && bw >= minBandWidth && bandChanged >= 450)
                {
                    // Prefer the bottom-most qualifying band (closest to the top border of the composer)
                    found = true;
                    bestBounds = new PixelRect(bandMinX, yStart, bw, bh);
                    bestChanged = bandChanged;
                }
                yStart = -1;
                yLast = -1;
                gap = 0;
                bandMinX = width;
                bandMaxX = -1;
                bandChanged = 0;
            }

            for (int y = 0; y < limitY; y++)
            {
                if (rowCounts[y] >= minRowChanged)
                {
                    if (yStart < 0) yStart = y;
                    yLast = y;
                    gap = 0;
                    if (rowMinX[y] < bandMinX) bandMinX = rowMinX[y];
                    if (rowMaxX[y] > bandMaxX) bandMaxX = rowMaxX[y];
                    bandChanged += rowCounts[y];
                }
                else if (yStart >= 0)
                {
                    gap++;
                    if (gap > maxVerticalGap)
                    {
                        FlushBand();
                    }
                }
            }
            FlushBand();

            return (found, bestBounds, bestChanged);
        }

        /// <summary>
        /// Captures a tiny horizontal BGRA strip inside the right-pane chat input box (&lt;5ms)
        /// so callers can verify whether pasted text actually rendered and retry focusing once if unchanged.
        /// </summary>
        internal static byte[]? TryCaptureInputStripBgra(
            Win32WindowHelper.RECT winRect,
            int inputY,
            double scale,
            double leftFraction = 0.28)
        {
            try
            {
                int left = winRect.Left + (int)Math.Round(winRect.Width * leftFraction);
                int width = Math.Clamp((int)Math.Round(winRect.Width * 0.50), 120, Math.Max(120, winRect.Right - left - 16));
                int topPad = Math.Clamp((int)Math.Round(42 * scale), 30, 68);
                int botPad = Math.Clamp((int)Math.Round(26 * scale), 18, 44);
                int top = Math.Clamp(inputY - topPad, winRect.Top + 40, winRect.Bottom - (topPad + botPad) - 4);
                int height = Math.Max(36, Math.Min(topPad + botPad, winRect.Bottom - top - 4));
                return Win32WindowHelper.CaptureScreenRectBgra(left, top, width, height);
            }
            catch
            {
                return null;
            }
        }

        internal static int CountDifferingPixels(byte[] a, byte[] b)
        {
            int len = Math.Min(a.Length, b.Length);
            int diffCount = 0;
            for (int i = 0; i + 2 < len; i += 4)
            {
                int delta = Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
                if (delta > 36)
                {
                    diffCount++;
                    if (diffCount >= 32) return diffCount;
                }
            }
            return diffCount;
        }
    }
}
