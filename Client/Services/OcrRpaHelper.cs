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
        /// Unified group @mention automation for both Personal WeChat and Enterprise WeCom:
        /// types "@" + target display name, OCR-scans the floating candidate popup above the input box,
        /// clicks the best matching candidate (with HUD highlight), or falls back to Enter confirmation.
        /// </summary>
        internal static async Task TypeVerifiedAtMentionAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            int inputX,
            int inputY,
            string rawAtName,
            int slowPad,
            double minLeftFraction,
            string stageLabel,
            string logTag,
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

            int roiLeft = Math.Max(rawRect.Left + (int)Math.Round(rawRect.Width * minLeftFraction), inputX - 180);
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
                    ClickVisualOverlay.HideImmediately();
                    using var bmp = await Task.Run(
                        () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(popupRect.Left, popupRect.Top, popupRect.Width, popupRect.Height),
                        ct);
                    var ocr = await AppServices.Ocr.RapidEngine.RecognizeAsync(bmp, ct);
                    if (ocr.Lines.Count > 0)
                    {
                        string targetNorm = OcrTextMatcher.NormalizeChatTitle(targetLabel);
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

                            double score = OcrTextMatcher.ComputeFuzzyTokenSimilarity(
                                targetNorm,
                                OcrTextMatcher.NormalizeChatTitle(t));
                            if (score > bestScore)
                            {
                                bestScore = score;
                                best = line;
                            }
                        }

                        if (best is not null && bestScore >= 0.55)
                        {
                            OcrVisualOverlay.ShowOcrResult(
                                popupRect, ocr, stageLabel,
                                verdictText: $"✓ 命中 @{best.Text.Trim()}",
                                tone: OcrVisualTone.Success,
                                matchedBounds: best.Bounds,
                                matchedTag: "@成员");
                            var (cx, cy) = ImageCenterToScreen(popupRect, ocr, best.Bounds);
                            Win32WindowHelper.LeftClickAt(cx, cy, hwnd, $"OCR核验点击@候选「{best.Text.Trim()}」", skipReactivate: true);
                            clickedPopup = true;
                            AppServices.Logs.Success(logTag,
                                $"群内 @ 弹窗 OCR 命中「{best.Text.Trim()}」（目标=「{targetLabel}」，匹配分={bestScore:F2}）。");
                            await Task.Delay(140 + slowPad / 2, ct);
                        }
                        else
                        {
                            OcrVisualOverlay.ShowOcrResult(popupRect, ocr, stageLabel);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn(logTag, $"群内 @ 弹窗 OCR 识别异常，回退回车确认：{ex.Message}");
                }
            }

            if (!clickedPopup)
            {
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                AppServices.Logs.Info(logTag, $"群内 @「{targetLabel}」已使用回车确认候选（未显式捕捉到独立弹窗项）。");
                await Task.Delay(120 + slowPad / 2, ct);
            }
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
                int halfH = Math.Clamp((int)Math.Round(24 * scale), 18, 44);
                int top = Math.Clamp(inputY - halfH, winRect.Top + 40, winRect.Bottom - halfH * 2 - 4);
                int height = Math.Max(24, halfH * 2);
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
