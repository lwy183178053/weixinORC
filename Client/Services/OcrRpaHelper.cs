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
    /// - Dynamic pixel-driven UI change &amp; paste-guard polling helpers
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
            int settleDelayMs = 0,
            bool showOverlay = true,
            bool preferVisibleBounds = false)
        {
            if (settleDelayMs > 0)
            {
                ClickVisualOverlay.HideImmediately();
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
        /// Captures a tiny horizontal BGRA strip inside the right-pane chat input box (&lt;5ms)
        /// so callers can verify whether pasted text actually rendered and retry focusing once if unchanged.
        /// </summary>
        internal static byte[]? TryCaptureInputStripBgra(
            Win32WindowHelper.RECT winRect,
            int inputY,
            double scale,
            double leftFraction = 0.28) =>
            TryCaptureInputStripWithDims(winRect, inputY, scale, leftFraction)?.Pixels;

        internal static (byte[] Pixels, int Width, int Height)? TryCaptureInputStripWithDims(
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
                byte[]? px = Win32WindowHelper.CaptureScreenRectBgra(left, top, width, height);
                return px is not null ? (px, width, height) : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Checks whether WeChat 4.x's bottom-right「发送」button is currently rendered in active green (<c>#07C160</c>),
        /// which WeChat toggles synchronously whenever ANY text exists in the input box (light gray / dark gray when empty).
        /// </summary>
        internal static bool IsWeChatSendButtonActiveGreen(int sendX, int sendY)
        {
            try
            {
                const int w = 32;
                const int h = 18;
                byte[]? bgra = Win32WindowHelper.CaptureScreenRectBgra(sendX - w / 2, sendY - h / 2, w, h);
                return bgra is not null && IsSendButtonPatchActiveGreen(bgra);
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsSendButtonPatchActiveGreen(byte[] bgra)
        {
            int greenHits = 0;
            for (int i = 0; i + 2 < bgra.Length; i += 4)
            {
                int b = bgra[i];
                int g = bgra[i + 1];
                int r = bgra[i + 2];
                if (g >= 130 && g - r >= 45 && g - b >= 30)
                {
                    greenHits++;
                    if (greenHits >= 30) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Checks a tight interior horizontal band strictly inside the chat input box (excluding top divider &amp; bottom toolbar)
        /// for visible text ink while ignoring thin 1~3px blinking cursor carets. Works on both Light and Dark themes.
        /// </summary>
        internal static bool HasVisibleInkInInputBox(
            Win32WindowHelper.RECT winRect,
            int inputY,
            double scale,
            double leftFraction = 0.30)
        {
            try
            {
                double startFrac = Math.Max(leftFraction, 0.32);
                int left = winRect.Left + (int)Math.Round(winRect.Width * startFrac);
                int maxRight = winRect.Left + (int)Math.Round(winRect.Width * 0.88);
                int width = Math.Clamp(maxRight - left, 120, Math.Max(120, winRect.Right - left - 24));
                int halfH = Math.Clamp((int)Math.Round(16 * scale), 12, 26);
                int top = Math.Clamp(inputY - halfH, winRect.Top + 48, winRect.Bottom - halfH * 2 - 20);
                int height = Math.Max(20, Math.Min(halfH * 2, winRect.Bottom - top - 16));
                byte[]? bgra = Win32WindowHelper.CaptureScreenRectBgra(left, top, width, height);
                return bgra is not null && HasVisibleInkInBgra(bgra, width, height);
            }
            catch
            {
                return false;
            }
        }

        internal static bool HasVisibleInkInBgra(byte[] bgra, int width, int height)
        {
            if (width < 16 || height < 8 || bgra.Length < width * height * 4) return false;

            // Sample background color from the bottom interior row (near-guaranteed pure editor background)
            int bgRow = (height - 1) * width * 4;
            long sumB = 0, sumG = 0, sumR = 0;
            int bgSamples = 0;
            int xStepBg = Math.Max(1, width / 24);
            for (int x = 2; x < width - 2; x += xStepBg)
            {
                int idx = bgRow + x * 4;
                sumB += bgra[idx];
                sumG += bgra[idx + 1];
                sumR += bgra[idx + 2];
                bgSamples++;
            }
            if (bgSamples == 0) return false;
            int bgB = (int)(sumB / bgSamples);
            int bgG = (int)(sumG / bgSamples);
            int bgR = (int)(sumR / bgSamples);

            // Count distinct X columns that contain ink differing sharply from the editor background.
            // A blinking cursor caret spans at most 1~3 X columns, whereas even a single character spans >= 6 columns & >= 24 pixels.
            int inkColumns = 0;
            int totalInkPixels = 0;
            for (int x = 2; x < width - 2; x++)
            {
                int colInk = 0;
                for (int y = 1; y < height - 1; y++)
                {
                    int idx = (y * width + x) * 4;
                    int delta = Math.Abs(bgra[idx] - bgB) + Math.Abs(bgra[idx + 1] - bgG) + Math.Abs(bgra[idx + 2] - bgR);
                    if (delta > 45)
                    {
                        colInk++;
                    }
                }
                if (colInk >= 2)
                {
                    inkColumns++;
                    totalInkPixels += colInk;
                    if (inkColumns >= 6 && totalInkPixels >= 24)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        internal static int CountDifferingPixels(byte[] a, byte[] b, int threshold = 36, int stopAt = 32, int pixelStep = 1)
        {
            int len = Math.Min(a.Length, b.Length);
            int byteStep = Math.Max(1, pixelStep) * 4;
            int diffCount = 0;
            for (int i = 0; i + 2 < len; i += byteStep)
            {
                int delta = Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
                if (delta > threshold)
                {
                    diffCount++;
                    if (diffCount >= stopAt) return diffCount;
                }
            }
            return diffCount;
        }

        /// <summary>
        /// Dynamically waits for a target screen region to visually change relative to <paramref name="baselineBgra"/>
        /// and briefly settle (no longer mid-animation), instead of sleeping for a fixed blind delay.
        /// Uses subsampled BGRA diffs (&lt;3ms per poll) so UI updates (search dropdown rendering, dropdown closing,
        /// chat switching, paste rendering) are detected as soon as Qt6 / WXWork actually paints them.
        /// </summary>
        internal static async Task<(bool Changed, byte[]? LatestBgra, long ElapsedMs)> WaitForRegionVisualChangeAndSettleAsync(
            Win32WindowHelper.RECT screenRect,
            byte[]? baselineBgra,
            int minDiffPixels,
            int maxWaitMs,
            int pollIntervalMs = 35,
            int settleMs = 50,
            int pixelStep = 2,
            CancellationToken ct = default)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (baselineBgra is null || screenRect.Width <= 8 || screenRect.Height <= 8)
            {
                int fbDelay = Math.Clamp(maxWaitMs / 3, 60, 220);
                await Task.Delay(fbDelay, ct);
                return (false, null, sw.ElapsedMilliseconds);
            }

            byte[]? latest = null;
            bool changed = false;
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                await Task.Delay(pollIntervalMs, ct);
                if (Win32WindowHelper.IsEscapePressed())
                {
                    return (false, latest, sw.ElapsedMilliseconds);
                }

                latest = Win32WindowHelper.CaptureScreenRectBgra(
                    screenRect.Left, screenRect.Top, screenRect.Width, screenRect.Height);
                if (latest is null) continue;

                int diff = CountDifferingPixels(baselineBgra, latest, threshold: 28, stopAt: minDiffPixels, pixelStep: pixelStep);
                if (diff >= minDiffPixels)
                {
                    changed = true;
                    break;
                }
            }

            if (changed && settleMs > 0 && latest is not null)
            {
                // Brief settle check so mid-animation Qt6 frames finish painting before OCR reads them
                await Task.Delay(settleMs, ct);
                byte[]? settled = Win32WindowHelper.CaptureScreenRectBgra(
                    screenRect.Left, screenRect.Top, screenRect.Width, screenRect.Height);
                if (settled is not null)
                {
                    int animDiff = CountDifferingPixels(latest, settled, threshold: 28, stopAt: Math.Max(12, minDiffPixels / 2), pixelStep: pixelStep);
                    latest = settled;
                    if (animDiff >= Math.Max(12, minDiffPixels / 2))
                    {
                        await Task.Delay(settleMs, ct);
                        latest = Win32WindowHelper.CaptureScreenRectBgra(
                            screenRect.Left, screenRect.Top, screenRect.Width, screenRect.Height) ?? latest;
                    }
                }
            }

            return (changed, latest, sw.ElapsedMilliseconds);
        }

        /// <summary>
        /// Dynamically polls the input-box BGRA strip after Ctrl+V until pasted text visibly renders
        /// (typically 40~80ms instead of a blind 280ms sleep), returning false if unchanged within <paramref name="maxWaitMs"/>.
        /// </summary>
        internal static async Task<bool> WaitForInputStripChangeAsync(
            Win32WindowHelper.RECT winRect,
            int inputY,
            double scale,
            byte[]? beforeInputPixels,
            double leftFraction,
            int minDiffPixels,
            int maxWaitMs,
            CancellationToken ct)
        {
            if (beforeInputPixels is null)
            {
                await Task.Delay(Math.Min(180, maxWaitMs), ct);
                return true;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                await Task.Delay(35, ct);
                if (Win32WindowHelper.IsEscapePressed()) return false;

                byte[]? after = TryCaptureInputStripBgra(winRect, inputY, scale, leftFraction);
                if (after is not null && CountDifferingPixels(beforeInputPixels, after, threshold: 36, stopAt: minDiffPixels) >= minDiffPixels)
                {
                    // Short 30ms settle so WeChat's Send button activates right after text appears
                    await Task.Delay(30, ct);
                    return true;
                }
            }
            return false;
        }
    }
}
