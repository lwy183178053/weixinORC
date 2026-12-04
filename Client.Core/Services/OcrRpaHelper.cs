using Client.Models;
using Windows.Graphics;
using Windows.Graphics.Imaging;

namespace Client.Services
{
    public sealed record GroupAtMentionTarget(
        string PublicLabel,
        IReadOnlyList<string> SearchTokens,
        IReadOnlyList<string>? AlternateMatchNames = null);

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
            private readonly Func<string, bool> _setClipboardText;
            private readonly string? _savedText;
            private bool _touched;
            private int _restored;

            public ClipboardBackupScope(bool shouldRestore)
                : this(shouldRestore, Win32WindowHelper.TryGetClipboardUnicodeText, Win32WindowHelper.SetClipboardUnicodeText)
            {
            }

            internal ClipboardBackupScope(
                bool shouldRestore,
                Func<string?> getClipboardText,
                Func<string, bool> setClipboardText)
            {
                _shouldRestore = shouldRestore;
                _setClipboardText = setClipboardText;
                _savedText = shouldRestore ? getClipboardText() : null;
            }

            public void MarkTouched() => _touched = true;

            public async Task RestoreAsync(int delayMs = 0)
            {
                if (!_touched || !_shouldRestore || _savedText is null) return;
                if (Interlocked.Exchange(ref _restored, 1) != 0) return;
                try
                {
                    if (delayMs > 0)
                    {
                        await Task.Delay(delayMs, CancellationToken.None);
                    }
                    _ = _setClipboardText(_savedText);
                }
                catch { }
            }

            public void Dispose()
            {
                if (!_touched || !_shouldRestore || _savedText is null) return;
                if (Interlocked.Exchange(ref _restored, 1) != 0) return;
                try
                {
                    _ = _setClipboardText(_savedText);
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
            if (bmp is null) return null;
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
            double s = scale > 0.4 ? scale : 1.0;
            int fallbackX = (int)Math.Round(w * 0.26);
            int fallbackHeaderY = Math.Clamp(
                Math.Max((int)Math.Round(winH * 0.102), (int)Math.Round(56 * s)),
                54,
                Math.Max(54, h - 2));
            if (w < 260 || h < 48) return (fallbackX, fallbackHeaderY);

            var searchLine = ocr.Lines
                .Where(l =>
                    l.Bounds.X <= w * 0.36 &&
                    l.Bounds.Y <= winH * 0.12 &&
                    l.Text.Contains("搜索", StringComparison.Ordinal) &&
                    !l.Text.Contains("网络", StringComparison.Ordinal))
                .OrderBy(l => l.Bounds.Y)
                .FirstOrDefault();

            int railRight = DetectRailRightBoundary(bmp, scale);
            double minAnchoredX = Math.Max(w * 0.20, railRight + 36.0 * scale);
            if (searchLine is not null)
            {
                minAnchoredX = Math.Max(minAnchoredX, searchLine.Bounds.X + searchLine.Bounds.Width + 24 * scale);
            }

            int dividerX = fallbackX;
            int headerBottomY = fallbackHeaderY;

            try
            {
                byte[] pixels = CoreMediaImagingService.CopyBgraPixels(bmp);

                // 1. Vertical pane splitter DividerX across x past left-rail boundary up to ~50%+ of width
                int y0 = Math.Clamp((int)Math.Round(h * 0.15), 2, Math.Max(2, h - 10));
                int y1 = Math.Clamp((int)Math.Round(h * 0.92), y0 + 8, h - 1);
                int rows = y1 - y0;
                // Also evaluate upper header sub-band alone so an overhanging open search dropdown doesn't pull DividerX right
                int hdrSubY1 = Math.Clamp((int)Math.Round(winH * 0.095), y0 + 6, y1);

                int x0 = Math.Clamp((int)Math.Round(minAnchoredX), (int)(w * 0.20), (int)(w * 0.46));
                int minSearchRight = railRight + Math.Clamp((int)Math.Round(240 * scale), 160, w / 3) + 12;
                int x1 = Math.Clamp(Math.Max((int)Math.Round(w * 0.50), minSearchRight), x0 + 8, w - 4);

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
                        int minFbX = Math.Clamp((int)Math.Round(minAnchoredX), (int)(w * 0.21), (int)(w * 0.44));
                        dividerX = Math.Clamp((int)Math.Round(Math.Max(fallbackX, minAnchoredX)), minFbX, (int)(w * 0.45));
                    }
                }

                // 2. Horizontal header divider HeaderBottomY across the RIGHT pane (x in [dividerX+16 .. w-24])
                int ry0 = Math.Clamp(Math.Min((int)Math.Round(winH * 0.080), (int)Math.Round(42 * s)), 20, Math.Max(20, h - 6));
                int ry1 = Math.Clamp(Math.Max((int)Math.Round(winH * 0.132), (int)Math.Round(76 * s)), ry0 + 4, h - 3);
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

        internal static int NextJitterMs(int minInclusive, int maxInclusive) =>
            maxInclusive <= minInclusive
                ? minInclusive
                : Random.Shared.Next(minInclusive, maxInclusive + 1);

        internal static Task DelayJitteredAsync(int minMs, int maxMs, CancellationToken ct = default)
        {
            int ms = NextJitterMs(minMs, maxMs);
            return ms > 0 ? Task.Delay(ms, ct) : Task.CompletedTask;
        }

        internal static Win32WindowHelper.RECT ComputeUnionClampedToDesktop(
            Win32WindowHelper.RECT a,
            Win32WindowHelper.RECT b)
        {
            int left = Math.Min(a.Left, b.Left);
            int top = Math.Min(a.Top, b.Top);
            int right = Math.Max(a.Right, b.Right);
            int bottom = Math.Max(a.Bottom, b.Bottom);

            var desk = Win32WindowHelper.GetVirtualDesktopRect();
            if (desk.Width >= 64 && desk.Height >= 64)
            {
                left = Math.Clamp(left, desk.Left, desk.Right - 64);
                top = Math.Clamp(top, desk.Top, desk.Bottom - 64);
                right = Math.Clamp(right, left + 64, desk.Right);
                bottom = Math.Clamp(bottom, top + 64, desk.Bottom);
            }

            return new Win32WindowHelper.RECT
            {
                Left = left,
                Top = top,
                Right = Math.Max(left + 64, right),
                Bottom = Math.Max(top + 64, bottom)
            };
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
            CancellationToken ct = default,
            bool jitterTiming = false)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (baselineBgra is null || screenRect.Width <= 8 || screenRect.Height <= 8)
            {
                int fbBase = Math.Clamp(maxWaitMs / 3, 60, 220);
                int fbDelay = jitterTiming
                    ? NextJitterMs(Math.Max(50, fbBase - 20), Math.Min(260, fbBase + 35))
                    : fbBase;
                await Task.Delay(fbDelay, ct);
                return (false, null, sw.ElapsedMilliseconds);
            }

            byte[]? latest = null;
            bool changed = false;
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                int pollDelay = jitterTiming
                    ? NextJitterMs(Math.Max(20, pollIntervalMs - 10), pollIntervalMs + 16)
                    : pollIntervalMs;
                await Task.Delay(pollDelay, ct);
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
                int sDelay1 = jitterTiming
                    ? NextJitterMs(Math.Max(25, settleMs - 15), settleMs + 30)
                    : settleMs;
                await Task.Delay(sDelay1, ct);
                byte[]? settled = Win32WindowHelper.CaptureScreenRectBgra(
                    screenRect.Left, screenRect.Top, screenRect.Width, screenRect.Height);
                if (settled is not null)
                {
                    int animDiff = CountDifferingPixels(latest, settled, threshold: 28, stopAt: Math.Max(12, minDiffPixels / 2), pixelStep: pixelStep);
                    latest = settled;
                    if (animDiff >= Math.Max(12, minDiffPixels / 2))
                    {
                        int sDelay2 = jitterTiming
                            ? NextJitterMs(Math.Max(25, settleMs - 15), settleMs + 30)
                            : settleMs;
                        await Task.Delay(sDelay2, ct);
                        latest = Win32WindowHelper.CaptureScreenRectBgra(
                            screenRect.Left, screenRect.Top, screenRect.Width, screenRect.Height) ?? latest;
                    }
                }
            }

            return (changed, latest, sw.ElapsedMilliseconds);
        }

        internal sealed record TopSessionRowTarget(
            int ScreenX,
            int ScreenY,
            RectInt32 ScreenRect,
            bool FoundRedBadge);

        internal sealed record WeChatHeaderButtonsTarget(
            int ChatHistoryX,
            int ChatHistoryY,
            RectInt32 ChatHistoryRect,
            int MoreX,
            int MoreY,
            RectInt32 MoreRect,
            bool MatchedOcrText);

        internal static int DetectRailRightBoundary(SoftwareBitmap bmp, double scale)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int w = bmp.PixelWidth;
            int h = bmp.PixelHeight;
            int fallback = Math.Clamp((int)Math.Round(56 * s), 40, Math.Max(44, w / 4));
            if (w < 120 || h < 120) return fallback;

            try
            {
                byte[] pixels = CoreMediaImagingService.CopyBgraPixels(bmp);
                int sampleX = Math.Clamp((int)Math.Round(5 * s), 2, Math.Max(2, w / 20));
                int yStart = (int)(h * 0.25);
                int yEnd = (int)(h * 0.75);
                int step = Math.Max(1, (yEnd - yStart) / 48);

                var bSamples = new List<byte>(64);
                var gSamples = new List<byte>(64);
                var rSamples = new List<byte>(64);
                for (int y = yStart; y < yEnd; y += step)
                {
                    int idx = (y * w + sampleX) * 4;
                    bSamples.Add(pixels[idx]);
                    gSamples.Add(pixels[idx + 1]);
                    rSamples.Add(pixels[idx + 2]);
                }
                bSamples.Sort();
                gSamples.Sort();
                rSamples.Sort();
                byte bgB = bSamples[bSamples.Count / 2];
                byte bgG = gSamples[gSamples.Count / 2];
                byte bgR = rSamples[rSamples.Count / 2];

                int minRailW = Math.Clamp((int)Math.Round(42 * s), 30, w / 5);
                int maxRailW = Math.Clamp((int)Math.Round(78 * s), minRailW + 10, w / 4);
                for (int x = minRailW; x <= maxRailW; x++)
                {
                    int diffRows = 0;
                    int checkedRows = 0;
                    for (int y = yStart; y < yEnd; y += step)
                    {
                        checkedRows++;
                        int idx = (y * w + x) * 4;
                        int diff = Math.Abs(pixels[idx] - bgB) + Math.Abs(pixels[idx + 1] - bgG) + Math.Abs(pixels[idx + 2] - bgR);
                        if (diff > 14) diffRows++;
                    }
                    if (checkedRows > 0 && diffRows >= checkedRows * 0.72)
                    {
                        return x;
                    }
                }
            }
            catch { }
            return fallback;
        }

        internal enum SessionRowMatchKind
        {
            MatchedByTitle,
            MatchedByPreview,
            AcceptedNoTargetFilter,
            RejectedNonChatRow,
            Mismatch
        }

        internal sealed record SessionRowMatchEvaluation(
            SessionRowMatchKind Kind,
            double Score,
            string ObservedTitle,
            string ObservedSummary,
            string RowSignature)
        {
            public bool IsMatch => Kind is SessionRowMatchKind.MatchedByTitle
                or SessionRowMatchKind.MatchedByPreview
                or SessionRowMatchKind.AcceptedNoTargetFilter;
        }

        private static readonly HashSet<string> BlockedNonChatSessionCores = new(StringComparer.OrdinalIgnoreCase)
        {
            "订阅号消息",
            "订阅号",
            "公众号",
            "服务号",
            "服务通知",
            "微信支付",
            "微信团队",
            "企业微信团队",
            "腾讯新闻",
            "微信运动",
            "折叠的群聊",
            "折叠置顶聊天",
            "折叠的聊天",
            "qq邮箱提醒",
            "微信安全中心",
            "微信收款助手",
            "腾讯客服",
            "视频号",
            "微信游戏",
            "文件传输助手",
            "新朋友",
            "新的朋友",
            "群聊助手",
            "腾讯安全中心",
            "公众号安全助手"
        };

        private static readonly string[] BlockedNonChatPrefixes =
        [
            "订阅号",
            "公众号",
            "服务号",
            "服务通知",
            "折叠的群聊",
            "折叠置顶",
            "折叠的聊天"
        ];

        private static readonly HashSet<string> GenericMediaPreviewCores = new(StringComparer.OrdinalIgnoreCase)
        {
            "图片",
            "语音",
            "视频",
            "文件",
            "动画表情",
            "表情",
            "位置",
            "链接",
            "聊天记录",
            "小程序",
            "转账",
            "红包",
            "名片",
            "语音通话",
            "视频通话"
        };

        internal static TopSessionRowTarget ComputeFirstSessionRowTarget(
            Win32WindowHelper.RECT visRect,
            SoftwareBitmap bmp,
            int dividerX,
            int headerBottomY,
            double scale) =>
            ComputeIndexedSessionRowTarget(visRect, bmp, dividerX, headerBottomY, scale, rowIndex: 0);

        internal static TopSessionRowTarget ComputeIndexedSessionRowTarget(
            Win32WindowHelper.RECT visRect,
            SoftwareBitmap bmp,
            int dividerX,
            int headerBottomY,
            double scale,
            int rowIndex)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int w = bmp.PixelWidth;
            int h = bmp.PixelHeight;
            int railRight = DetectRailRightBoundary(bmp, s);
            int safeDivider = Math.Clamp(dividerX, railRight + 80, Math.Max(railRight + 84, w - 80));

            int rowLeft = railRight + 4;
            int rowWidth = Math.Max(60, safeDivider - railRight - 8);
            int rowHeight = Math.Clamp((int)Math.Round(64 * s), 42, Math.Max(44, h / 4));
            int baseTop = Math.Clamp(headerBottomY + (int)Math.Round(2 * s), (int)Math.Round(44 * s), Math.Max(46, h - rowHeight - 4));
            int rowTopLocal = Math.Clamp(baseTop + Math.Max(0, rowIndex) * rowHeight, baseTop, Math.Max(baseTop, h - rowHeight - 4));

            int scanBottom = Math.Min(h - 2, rowTopLocal + rowHeight);
            int scanRight = Math.Min(safeDivider - 4, railRight + (int)Math.Round(78 * s));
            int redCount = 0;
            try
            {
                byte[] pixels = CoreMediaImagingService.CopyBgraPixels(bmp);
                int stride = w * 4;
                for (int y = rowTopLocal; y < scanBottom; y++)
                {
                    int rowOff = y * stride;
                    for (int x = rowLeft; x < scanRight; x++)
                    {
                        int idx = rowOff + x * 4;
                        byte b = pixels[idx];
                        byte g = pixels[idx + 1];
                        byte r = pixels[idx + 2];
                        if (r >= 200 && g <= 105 && b <= 105 && (r - Math.Max(g, b)) >= 100)
                        {
                            redCount++;
                            if (redCount >= 6) break;
                        }
                    }
                    if (redCount >= 6) break;
                }
            }
            catch { }

            int centerXLocal = railRight + Math.Max(20, (safeDivider - railRight) / 2);
            int centerYLocal = Math.Clamp(rowTopLocal + rowHeight / 2, rowTopLocal + 8, h - 12);

            return new TopSessionRowTarget(
                ScreenX: visRect.Left + centerXLocal,
                ScreenY: visRect.Top + centerYLocal,
                ScreenRect: new RectInt32(visRect.Left + rowLeft, visRect.Top + rowTopLocal, rowWidth, rowHeight),
                FoundRedBadge: redCount >= 6);
        }

        internal static Win32WindowHelper.RECT ComputeSessionListWatchRect(
            Win32WindowHelper.RECT visRect,
            SoftwareBitmap bmp,
            int dividerX,
            int headerBottomY,
            double scale)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int w = bmp.PixelWidth;
            int h = bmp.PixelHeight;
            int railRight = DetectRailRightBoundary(bmp, s);
            int safeDivider = Math.Clamp(dividerX, railRight + 80, Math.Max(railRight + 84, w - 80));
            int topLocal = Math.Clamp(headerBottomY + 2, 24, Math.Max(24, h - 48));
            int watchHeight = Math.Clamp((int)Math.Round(240 * s), 64, Math.Max(64, h - topLocal - 8));
            int left = visRect.Left + railRight + 4;
            int right = visRect.Left + Math.Max(railRight + 44, safeDivider - 4);
            int top = visRect.Top + topLocal;
            int bottom = Math.Min(visRect.Bottom - 4, top + watchHeight);
            return new Win32WindowHelper.RECT
            {
                Left = left,
                Top = top,
                Right = Math.Max(left + 40, right),
                Bottom = Math.Max(top + 40, bottom)
            };
        }

        internal static SessionRowMatchEvaluation EvaluateFirstSessionRowMatch(
            OcrRecognitionResult? rowOcr,
            string? targetDisplayName,
            IReadOnlyList<string>? alternateDisplayNames = null,
            string? expectedMessagePreview = null,
            string? sessionUsername = null)
        {
            static bool HasReadableLetterOrDigit(string s)
            {
                foreach (var rune in s.EnumerateRunes())
                {
                    if (System.Text.Rune.IsLetterOrDigit(rune)) return true;
                }
                return false;
            }

            // 1. Collect valid searchable target titles
            var targetTitles = new List<string>(4);
            var targetSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddTargetTitle(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                string trimmed = raw.Trim();
                if (OcrTextMatcher.IsUnsearchableRawWeChatId(trimmed)) return;
                if (targetSeen.Add(trimmed))
                {
                    targetTitles.Add(trimmed);
                }
            }

            AddTargetTitle(targetDisplayName);
            if (alternateDisplayNames is not null)
            {
                foreach (string alt in alternateDisplayNames)
                {
                    AddTargetTitle(alt);
                }
            }

            bool hasReadableTargetTitle = targetTitles.Any(t => HasReadableLetterOrDigit(OcrTextMatcher.ExtractTitleCore(t)));

            string cleanedExpectedPreview = OcrTextMatcher.StripSessionPreviewPrefix(expectedMessagePreview);
            string expectedPreviewCore = OcrTextMatcher.ExtractTitleCore(cleanedExpectedPreview);
            bool hasUsablePreview =
                expectedPreviewCore.Length >= 2 &&
                HasReadableLetterOrDigit(expectedPreviewCore) &&
                !GenericMediaPreviewCores.Contains(expectedPreviewCore);

            if (rowOcr is null || rowOcr.Lines.Count == 0)
            {
                return !hasReadableTargetTitle && !hasUsablePreview
                    ? new SessionRowMatchEvaluation(SessionRowMatchKind.AcceptedNoTargetFilter, 0.5, string.Empty, string.Empty, string.Empty)
                    : new SessionRowMatchEvaluation(SessionRowMatchKind.Mismatch, 0, string.Empty, string.Empty, string.Empty);
            }

            // 2. Partition row OCR lines into upper title lines vs lower preview lines
            int imgW = Math.Max(1, rowOcr.ImageWidth);
            int imgH = Math.Max(1, rowOcr.ImageHeight);
            double splitY = imgH * 0.54;

            var orderedLines = rowOcr.Lines
                .Where(l => l is not null && !string.IsNullOrWhiteSpace(l.Text))
                .OrderBy(l => l.Bounds.Y)
                .ThenBy(l => l.Bounds.X)
                .ToList();

            var upperRaw = new List<(string Raw, string Stripped, double X)>(4);
            var lowerLines = new List<string>(4);
            foreach (var line in orderedLines)
            {
                string raw = line.Text.Trim();
                if (string.IsNullOrEmpty(raw)) continue;

                // Skip unread badge digits overlapping avatar on the far left of the row
                if (OcrTextMatcher.IsPureUnreadBadgeToken(raw) &&
                    line.Bounds.X <= imgW * 0.30 &&
                    line.Bounds.Width <= imgW * 0.22)
                {
                    continue;
                }

                // Skip standalone timestamps on the right edge
                if (OcrTextMatcher.IsSessionTimestamp(raw))
                {
                    continue;
                }

                string stripped = OcrTextMatcher.StripTrailingSessionTimestamp(raw);
                double centerY = line.Bounds.Y + line.Bounds.Height * 0.5;
                if (centerY <= splitY)
                {
                    upperRaw.Add((raw, stripped, line.Bounds.X));
                }
                else
                {
                    lowerLines.Add(raw);
                }
            }

            if (upperRaw.Count == 0 && lowerLines.Count > 0)
            {
                string first = lowerLines[0];
                upperRaw.Add((first, OcrTextMatcher.StripTrailingSessionTimestamp(first), 0));
                lowerLines.RemoveAt(0);
            }

            var upperOrdered = upperRaw.OrderBy(u => u.X).ToList();
            var upperTitleCandidates = new List<string>(6);
            var candSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddUpperCandidate(string? text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                string t = text.Trim();
                if (candSeen.Add(t)) upperTitleCandidates.Add(t);
            }

            string mergedStripped = string.Join(" ", upperOrdered
                .Select(u => !string.IsNullOrEmpty(u.Stripped) ? u.Stripped : u.Raw)
                .Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
            string mergedRaw = string.Join(" ", upperOrdered
                .Select(u => u.Raw)
                .Where(s => !string.IsNullOrWhiteSpace(s))).Trim();

            AddUpperCandidate(mergedStripped);
            AddUpperCandidate(mergedRaw);
            foreach (var u in upperOrdered)
            {
                AddUpperCandidate(u.Stripped);
                AddUpperCandidate(u.Raw);
            }

            string observedTitle = !string.IsNullOrEmpty(mergedStripped) ? mergedStripped : mergedRaw;
            string firstLower = lowerLines.FirstOrDefault() ?? string.Empty;
            string observedSummary = string.IsNullOrEmpty(firstLower)
                ? observedTitle
                : $"{observedTitle} | {firstLower}";
            if (observedSummary.Length > 48)
            {
                observedSummary = observedSummary[..48];
            }

            string rowSig = $"{OcrTextMatcher.ExtractTitleCore(observedTitle)}|{OcrTextMatcher.ExtractTitleCore(string.Join(" ", lowerLines))}";

            // 3. Reject built-in official accounts / service notifications / system folders unless explicitly targeted
            bool targetExplicitlyMatchesBlock =
                string.Equals(sessionUsername?.Trim(), "filehelper", StringComparison.OrdinalIgnoreCase) &&
                OcrTextMatcher.ExtractTitleCore(observedTitle) == "文件传输助手";

            if (!targetExplicitlyMatchesBlock)
            {
                foreach (string t in targetTitles)
                {
                    string tc = OcrTextMatcher.ExtractTitleCore(t);
                    if (BlockedNonChatSessionCores.Contains(tc) ||
                        BlockedNonChatPrefixes.Any(p => tc.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    {
                        targetExplicitlyMatchesBlock = true;
                        break;
                    }
                }
            }

            if (!targetExplicitlyMatchesBlock)
            {
                foreach (string cand in upperTitleCandidates)
                {
                    string cCore = OcrTextMatcher.ExtractTitleCore(cand);
                    if (string.IsNullOrEmpty(cCore)) continue;
                    if (BlockedNonChatSessionCores.Contains(cCore) ||
                        BlockedNonChatPrefixes.Any(p => cCore.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    {
                        return new SessionRowMatchEvaluation(
                            SessionRowMatchKind.RejectedNonChatRow,
                            0,
                            observedTitle,
                            observedSummary,
                            rowSig);
                    }
                }
            }

            // 4. Strict + narrow-list-truncation title similarity check
            if (hasReadableTargetTitle)
            {
                double bestTitleScore = 0;
                foreach (string target in targetTitles)
                {
                    string tCore = OcrTextMatcher.ExtractTitleCore(target);
                    if (!HasReadableLetterOrDigit(tCore)) continue;

                    foreach (string cand in upperTitleCandidates)
                    {
                        double sim = OcrTextMatcher.ComputeStrictChatTitleSimilarity(target, cand);
                        if (sim < 0.72)
                        {
                            string cCore = OcrTextMatcher.ExtractTitleCore(cand);
                            // Narrow left session list can clip long names cleanly without OCR seeing "..."
                            if (tCore.Length >= 4 &&
                                cCore.Length >= 3 &&
                                cCore.Length < tCore.Length &&
                                tCore.StartsWith(cCore, StringComparison.Ordinal) &&
                                (double)cCore.Length / tCore.Length >= 0.55)
                            {
                                sim = Math.Max(sim, 0.80 + 0.12 * ((double)cCore.Length / tCore.Length));
                            }
                        }

                        if (sim > bestTitleScore)
                        {
                            bestTitleScore = sim;
                        }
                    }
                }

                if (bestTitleScore >= 0.72)
                {
                    return new SessionRowMatchEvaluation(
                        SessionRowMatchKind.MatchedByTitle,
                        bestTitleScore,
                        observedTitle,
                        observedSummary,
                        rowSig);
                }
            }

            // 5. Corroborating message preview check (primary for emoji-only names; distinctive >=6-char fallback otherwise)
            if (hasUsablePreview && lowerLines.Count > 0)
            {
                bool allowShortPreview = !hasReadableTargetTitle;
                int minPreviewLen = allowShortPreview ? 2 : 6;
                if (expectedPreviewCore.Length >= minPreviewLen)
                {
                    var previewCandidates = new List<string>(lowerLines.Count * 2 + 1);
                    string joinedLower = OcrTextMatcher.StripSessionPreviewPrefix(string.Join(" ", lowerLines));
                    if (!string.IsNullOrWhiteSpace(joinedLower)) previewCandidates.Add(joinedLower);

                    foreach (string rawLower in lowerLines)
                    {
                        string strippedPrefix = OcrTextMatcher.StripSessionPreviewPrefix(rawLower);
                        if (!string.IsNullOrWhiteSpace(strippedPrefix))
                        {
                            previewCandidates.Add(strippedPrefix);
                            // Group chat preview: "发件人: 消息内容"
                            int colonIdx = strippedPrefix.IndexOfAny([':', '：']);
                            if (colonIdx > 0 && colonIdx < Math.Min(18, strippedPrefix.Length - 1))
                            {
                                string afterColon = strippedPrefix[(colonIdx + 1)..].Trim();
                                if (!string.IsNullOrWhiteSpace(afterColon))
                                {
                                    previewCandidates.Add(afterColon);
                                }
                            }
                        }
                    }

                    foreach (string pCand in previewCandidates)
                    {
                        string pCore = OcrTextMatcher.ExtractTitleCore(pCand);
                        if (pCore.Length < 2) continue;

                        if (pCore.Contains(expectedPreviewCore, StringComparison.Ordinal))
                        {
                            return new SessionRowMatchEvaluation(
                                SessionRowMatchKind.MatchedByPreview,
                                0.85,
                                observedTitle,
                                observedSummary,
                                rowSig);
                        }

                        int minTruncLen = allowShortPreview ? 3 : 5;
                        if (pCore.Length >= minTruncLen &&
                            expectedPreviewCore.StartsWith(pCore, StringComparison.Ordinal) &&
                            (double)pCore.Length / expectedPreviewCore.Length >= 0.45)
                        {
                            return new SessionRowMatchEvaluation(
                                SessionRowMatchKind.MatchedByPreview,
                                0.78,
                                observedTitle,
                                observedSummary,
                                rowSig);
                        }
                    }
                }
            }

            // 6. No searchable target filter (e.g. raw wxid trigger): non-blocked regular chat row is accepted
            if (!hasReadableTargetTitle && !hasUsablePreview)
            {
                return new SessionRowMatchEvaluation(
                    SessionRowMatchKind.AcceptedNoTargetFilter,
                    0.5,
                    observedTitle,
                    observedSummary,
                    rowSig);
            }

            return new SessionRowMatchEvaluation(
                SessionRowMatchKind.Mismatch,
                0,
                observedTitle,
                observedSummary,
                rowSig);
        }

        internal static bool MatchesChatHeaderTitle(
            OcrRecognitionResult? headerOcr,
            string? targetDisplayName,
            IReadOnlyList<string>? alternateDisplayNames = null)
        {
            if (headerOcr is null || headerOcr.Lines.Count == 0) return false;
            var targets = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(targetDisplayName) && !OcrTextMatcher.IsUnsearchableRawWeChatId(targetDisplayName))
            {
                targets.Add(targetDisplayName.Trim());
            }
            if (alternateDisplayNames is not null)
            {
                foreach (string alt in alternateDisplayNames)
                {
                    if (!string.IsNullOrWhiteSpace(alt) && !OcrTextMatcher.IsUnsearchableRawWeChatId(alt))
                    {
                        targets.Add(alt.Trim());
                    }
                }
            }
            if (targets.Count == 0) return false;

            foreach (var line in headerOcr.Lines)
            {
                string raw = line.Text.Trim();
                if (string.IsNullOrEmpty(raw)) continue;
                foreach (string target in targets)
                {
                    if (OcrTextMatcher.ComputeStrictChatTitleSimilarity(target, raw) >= 0.72)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        internal static TopSessionRowTarget LocateTopUnreadSessionRow(
            Win32WindowHelper.RECT visRect,
            SoftwareBitmap bmp,
            int dividerX,
            int headerBottomY,
            double scale)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int w = bmp.PixelWidth;
            int h = bmp.PixelHeight;
            int railRight = DetectRailRightBoundary(bmp, s);
            int safeDivider = Math.Clamp(dividerX, railRight + 80, Math.Max(railRight + 84, w - 80));

            int rowLeft = railRight + 4;
            int rowWidth = Math.Max(60, safeDivider - railRight - 8);
            int rowHeight = Math.Clamp((int)Math.Round(58 * s), 38, Math.Max(40, h / 4));
            int scanTop = Math.Clamp(headerBottomY + 2, (int)Math.Round(44 * s), Math.Max(46, h - rowHeight - 4));
            int scanBottom = Math.Min(h - 4, scanTop + (int)Math.Round(200 * s));
            int scanRight = Math.Min(safeDivider - 4, railRight + (int)Math.Round(78 * s));

            int firstBadgeY = -1;
            int redCount = 0;
            try
            {
                byte[] pixels = CoreMediaImagingService.CopyBgraPixels(bmp);
                int stride = w * 4;
                for (int y = scanTop; y < scanBottom; y++)
                {
                    int rowOff = y * stride;
                    for (int x = rowLeft; x < scanRight; x++)
                    {
                        int idx = rowOff + x * 4;
                        byte b = pixels[idx];
                        byte g = pixels[idx + 1];
                        byte r = pixels[idx + 2];
                        if (r >= 200 && g <= 105 && b <= 105 && (r - Math.Max(g, b)) >= 100)
                        {
                            if (firstBadgeY < 0) firstBadgeY = y;
                            redCount++;
                        }
                    }
                }
            }
            catch { }

            bool foundRed = redCount >= 6 && firstBadgeY >= scanTop;
            int rowTopLocal = foundRed
                ? Math.Clamp(firstBadgeY - (int)Math.Round(10 * s), scanTop, Math.Max(scanTop, h - rowHeight - 4))
                : scanTop + (int)Math.Round(2 * s);
            int centerXLocal = railRight + Math.Max(20, (safeDivider - railRight) / 2);
            int centerYLocal = Math.Clamp(rowTopLocal + rowHeight / 2, scanTop + 8, h - 12);

            return new TopSessionRowTarget(
                ScreenX: visRect.Left + centerXLocal,
                ScreenY: visRect.Top + centerYLocal,
                ScreenRect: new RectInt32(visRect.Left + rowLeft, visRect.Top + rowTopLocal, rowWidth, rowHeight),
                FoundRedBadge: foundRed);
        }

        internal static (int ChatHistoryX, int ChatHistoryY, int MoreX, int MoreY) ComputeHeaderButtonTargets(
            int visLeft,
            int visTop,
            int visWidth,
            int headerBottomY,
            double scale)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int minY = (int)Math.Round(30 * s);
            int maxY = Math.Max(minY, headerBottomY - (int)Math.Round(8 * s));
            int btnY = visTop + Math.Clamp((int)Math.Round(headerBottomY * 0.72), minY, maxY);
            int chatHistoryX = visLeft + Math.Max(40, visWidth - (int)Math.Round(102 * s));
            int moreX = visLeft + Math.Max(20, visWidth - (int)Math.Round(28 * s));
            return (chatHistoryX, btnY, moreX, btnY);
        }

        private readonly record struct HeaderToken(
            OcrLineResult Line,
            string Text,
            double WinLeft,
            double WinRight,
            double WinCenterY,
            double WinWidth,
            double WinHeight);

        internal static async Task<WeChatHeaderButtonsTarget> LocateWeChatHeaderButtonsAsync(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            int dividerX,
            int headerBottomY,
            double scale,
            CancellationToken ct,
            bool? sidebarExpanded = null)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int stripH = Math.Clamp(headerBottomY + (int)Math.Round(10 * s), 48, Math.Min(Math.Max(60, visRect.Height / 4), 160));
            int expandedPaneReserve = Math.Clamp((int)Math.Round(visRect.Width * 0.26), 180, Math.Min(360, Math.Max(180, visRect.Width / 2))) + (int)Math.Round(136 * s);
            int cropStartX = Math.Min(dividerX, Math.Max((int)Math.Round(visRect.Width * 0.20), visRect.Width - expandedPaneReserve));
            double fracX = Math.Clamp((double)cropStartX / Math.Max(1, visRect.Width), 0.15, 0.55);
            double fracW = Math.Max(0.35, 1.0 - fracX);
            double fracH = Math.Clamp((double)stripH / Math.Max(1, visRect.Height), 0.08, 0.25);

            var cap = await CaptureWindowCropAndOcrAsync(
                hwnd,
                visRect,
                fracX: fracX,
                fracY: 0.0,
                fracW: fracW,
                fracH: fracH,
                stageLabel: "定位聊天顶部按钮",
                ct: ct,
                settleDelayMs: 0,
                showOverlay: false,
                preferVisibleBounds: true);

            bool? effectiveSidebarExpanded = sidebarExpanded
                ?? DetectRightSidebarExpanded(visRect, dividerX, headerBottomY, s);

            return LocateWeChatHeaderButtonsFromOcrCore(
                cap?.Ocr,
                cap?.CropRect ?? visRect,
                visRect,
                headerBottomY,
                s,
                dividerX,
                effectiveSidebarExpanded);
        }

        internal static bool? DetectRightSidebarExpanded(
            Win32WindowHelper.RECT visRect,
            int dividerX,
            int headerBottomY,
            double scale)
        {
            int w = visRect.Width;
            int h = visRect.Height;
            if (w < 480 || h < 120) return null;

            int sbWMock = Math.Clamp((int)Math.Round(w * 0.25), 180, 320);
            int sbWRpa = Math.Clamp((int)Math.Round(w * 0.26), 180, Math.Min(360, Math.Max(180, w / 2)));
            int xMin = Math.Max(dividerX + 24, w - Math.Max(sbWMock, sbWRpa) - 24);
            int xMax = Math.Min(w - 140, w - Math.Min(sbWMock, sbWRpa) + 24);
            if (xMax <= xMin + 4) return null;

            const int pad = 4;
            int capLeft = visRect.Left + Math.Max(0, xMin - pad);
            int capRight = visRect.Left + Math.Min(w, xMax + pad);
            int capW = capRight - capLeft;

            int topRel = Math.Clamp(headerBottomY + 4, 24, Math.Max(24, h - 40));
            int botRel = Math.Max(topRel + 24, h - 12);
            int capTop = visRect.Top + topRel;
            int capH = Math.Min(h - topRel, botRel - topRel);
            if (capW < 12 || capH < 16) return null;

            byte[]? pixels = Win32WindowHelper.CaptureScreenRectBgra(capLeft, capTop, capW, capH);
            if (pixels is null || pixels.Length < capW * capH * 4) return null;

            int localXStart = (visRect.Left + xMin) - capLeft;
            int localXEnd = (visRect.Left + xMax) - capLeft;
            return DetectRightSidebarExpandedFromBgra(pixels, capW, capH, localXStart, localXEnd, scale);
        }

        internal static bool? DetectRightSidebarExpandedFromBgra(
            byte[] pixels,
            int capW,
            int capH,
            int localXStart,
            int localXEnd,
            double scale)
        {
            if (pixels is null || capW < 8 || capH < 16 || pixels.Length < capW * capH * 4) return null;

            double s = scale > 0.4 ? scale : 1.0;
            int offset = s >= 1.75 ? 3 : 2;
            int minValidX = offset;
            int maxValidX = capW - 1 - offset;
            if (minValidX > maxValidX) return null;

            int x0 = Math.Max(minValidX, localXStart);
            int x1 = Math.Min(maxValidX, localXEnd);
            if (x1 < x0) return null;

            int yStep = capH > 240 ? Math.Max(1, capH / 160) : 1;
            int validLowStdCols = 0;
            double bestSepScore = 0;
            double bestStepScore = 0;
            double bestStepMaxContig = 0;
            double bestStepStdLeft = double.MaxValue;
            double bestStepStdRight = double.MaxValue;

            double sumAbsDx1 = 0;
            int noiseSamples = 0;
            int hvNoiseHits = 0;
            int dxNoiseHits = 0;
            int dyNoiseHits = 0;

            for (int x = x0; x <= x1; x++)
            {
                double sumC = 0, sumSqC = 0;
                double sumL = 0, sumSqL = 0;
                double sumR = 0, sumSqR = 0;
                int sampled = 0;
                int posSepHits = 0, negSepHits = 0;
                int posStepHits = 0, negStepHits = 0;
                int posStepCur = 0, posStepMax = 0;
                int negStepCur = 0, negStepMax = 0;

                for (int y = 0; y < capH; y += yStep)
                {
                    int rowBase = y * capW * 4;
                    int iC = rowBase + x * 4;
                    int iL = rowBase + (x - offset) * 4;
                    int iR = rowBase + (x + offset) * 4;

                    double gC = (pixels[iC] + pixels[iC + 1] + pixels[iC + 2]) / 3.0;
                    double gL = (pixels[iL] + pixels[iL + 1] + pixels[iL + 2]) / 3.0;
                    double gR = (pixels[iR] + pixels[iR + 1] + pixels[iR + 2]) / 3.0;

                    sampled++;
                    sumC += gC;
                    sumSqC += gC * gC;
                    sumL += gL;
                    sumSqL += gL * gL;
                    sumR += gR;
                    sumSqR += gR * gR;

                    if ((gC - gL) >= 3.5 && (gC - gR) >= 3.5) posSepHits++;
                    if ((gL - gC) >= 3.5 && (gR - gC) >= 3.5) negSepHits++;

                    if ((gL - gR) >= 4.5)
                    {
                        posStepHits++;
                        posStepCur++;
                        if (posStepCur > posStepMax) posStepMax = posStepCur;
                    }
                    else
                    {
                        posStepCur = 0;
                    }

                    if ((gR - gL) >= 4.5)
                    {
                        negStepHits++;
                        negStepCur++;
                        if (negStepCur > negStepMax) negStepMax = negStepCur;
                    }
                    else
                    {
                        negStepCur = 0;
                    }

                    if (x >= 1 && y >= 1)
                    {
                        int iPrevX = rowBase + (x - 1) * 4;
                        int iPrevY = (y - 1) * capW * 4 + x * 4;
                        double gPrevX = (pixels[iPrevX] + pixels[iPrevX + 1] + pixels[iPrevX + 2]) / 3.0;
                        double gPrevY = (pixels[iPrevY] + pixels[iPrevY + 1] + pixels[iPrevY + 2]) / 3.0;
                        double dx1 = Math.Abs(gC - gPrevX);
                        double dy1 = Math.Abs(gC - gPrevY);
                        sumAbsDx1 += dx1;
                        noiseSamples++;
                        bool hasDx = dx1 >= 15.0;
                        bool hasDy = dy1 >= 15.0;
                        if (hasDx) dxNoiseHits++;
                        if (hasDy) dyNoiseHits++;
                        if (hasDx && hasDy) hvNoiseHits++;
                    }
                }

                if (sampled == 0) continue;
                double meanC = sumC / sampled;
                double stdC = Math.Sqrt(Math.Max(0, sumSqC / sampled - meanC * meanC));
                if (stdC > 24.0) continue;

                validLowStdCols++;
                double sepScore = Math.Max(posSepHits, negSepHits) / (double)sampled;
                if (sepScore > bestSepScore) bestSepScore = sepScore;

                double meanL = sumL / sampled;
                double stdL = Math.Sqrt(Math.Max(0, sumSqL / sampled - meanL * meanL));
                double meanR = sumR / sampled;
                double stdR = Math.Sqrt(Math.Max(0, sumSqR / sampled - meanR * meanR));

                if (stdL <= 24.0 && stdR <= 24.0)
                {
                    double colStepScore;
                    double colStepMaxContig;
                    if (posStepHits >= negStepHits)
                    {
                        colStepScore = posStepHits / (double)sampled;
                        colStepMaxContig = posStepMax / (double)sampled;
                    }
                    else
                    {
                        colStepScore = negStepHits / (double)sampled;
                        colStepMaxContig = negStepMax / (double)sampled;
                    }

                    if (colStepScore > bestStepScore ||
                        (Math.Abs(colStepScore - bestStepScore) < 1e-9 && colStepMaxContig > bestStepMaxContig))
                    {
                        bestStepScore = colStepScore;
                        bestStepMaxContig = colStepMaxContig;
                        bestStepStdLeft = stdL;
                        bestStepStdRight = stdR;
                    }
                }
            }

            if (bestSepScore >= 0.85) return true;
            if (bestStepScore >= 0.90 &&
                bestStepMaxContig >= 0.88 &&
                bestStepStdLeft <= 24.0 &&
                bestStepStdRight <= 24.0)
            {
                return true;
            }

            if (bestSepScore >= 0.35) return null;

            if (validLowStdCols == 0)
            {
                double meanAbsDx1 = noiseSamples > 0 ? sumAbsDx1 / noiseSamples : 0;
                double hvNoiseFrac = noiseSamples > 0 ? hvNoiseHits / (double)noiseSamples : 0;
                double dxFrac = noiseSamples > 0 ? dxNoiseHits / (double)noiseSamples : 0;
                double dyFrac = noiseSamples > 0 ? dyNoiseHits / (double)noiseSamples : 0;
                if (meanAbsDx1 >= 18.0 && (hvNoiseFrac >= 0.20 || (dxFrac >= 0.30 && dyFrac >= 0.30)))
                {
                    return null;
                }
            }

            return false;
        }

        internal static WeChatHeaderButtonsTarget LocateWeChatHeaderButtonsFromOcr(
            OcrRecognitionResult? ocr,
            Win32WindowHelper.RECT cropRect,
            Win32WindowHelper.RECT visRect,
            int headerBottomY,
            double scale) =>
            LocateWeChatHeaderButtonsFromOcrCore(
                ocr,
                cropRect,
                visRect,
                headerBottomY,
                scale,
                dividerX: null,
                sidebarExpanded: null);

        internal static WeChatHeaderButtonsTarget LocateWeChatHeaderButtonsFromOcrCore(
            OcrRecognitionResult? ocr,
            Win32WindowHelper.RECT cropRect,
            Win32WindowHelper.RECT visRect,
            int headerBottomY,
            double scale,
            int? dividerX,
            bool? sidebarExpanded)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int w = visRect.Width;
            int sbWMock = Math.Clamp((int)Math.Round(w * 0.25), 180, 320);
            int sbWRpa = Math.Clamp((int)Math.Round(w * 0.26), 180, Math.Min(360, Math.Max(180, w / 2)));
            double paneRightCollapsed = w;
            double paneRightExpMin = w - Math.Max(sbWMock, sbWRpa);
            double paneRightExpMax = w - Math.Min(sbWMock, sbWRpa);

            bool allowCollapsed = sidebarExpanded != true;
            bool allowExpanded = sidebarExpanded != false;
            int fbWidth = sidebarExpanded == true ? (int)paneRightExpMax : w;

            var (fbHistX, fbHistY, fbMoreX, fbMoreY) = ComputeHeaderButtonTargets(
                visRect.Left, visRect.Top, fbWidth, headerBottomY, s);

            int btnW = Math.Max(28, (int)Math.Round(68 * s));
            int btnH = Math.Max(20, (int)Math.Round(28 * s));
            int moreW = Math.Max(24, (int)Math.Round(34 * s));

            bool IsAtRightEdgeOfPane(double x, double minDist, double maxDist, bool collapsedOk, bool expandedOk) =>
                (collapsedOk && (paneRightCollapsed - x) >= minDist && (paneRightCollapsed - x) <= maxDist) ||
                (expandedOk && (paneRightExpMax - x) >= minDist && (paneRightExpMin - x) <= maxDist);

            if (ocr is not null)
            {
                double sxRatio = ocr.ImageWidth > 0 ? (double)cropRect.Width / ocr.ImageWidth : 1.0;
                double syRatio = ocr.ImageHeight > 0 ? (double)cropRect.Height / ocr.ImageHeight : 1.0;
                double minCenterY = 10.0 * s;
                double maxCenterY = Math.Max(minCenterY + 2.0, headerBottomY - 8.0 * s);

                var rowTokens = new List<HeaderToken>(ocr.Lines.Count);
                foreach (var l in ocr.Lines)
                {
                    string t = l.Text.Trim();
                    if (string.IsNullOrEmpty(t)) continue;
                    double winLeft = (cropRect.Left - visRect.Left) + l.Bounds.X * sxRatio;
                    double winWidth = l.Bounds.Width * sxRatio;
                    double winHeight = l.Bounds.Height * syRatio;
                    double winCenterY = (cropRect.Top - visRect.Top) + (l.Bounds.Y + l.Bounds.Height * 0.5) * syRatio;
                    if (winCenterY < minCenterY || winCenterY > maxCenterY) continue;
                    rowTokens.Add(new HeaderToken(l, t, winLeft, winLeft + winWidth, winCenterY, winWidth, winHeight));
                }
                rowTokens.Sort((a, b) =>
                {
                    int cmp = a.WinLeft.CompareTo(b.WinLeft);
                    return cmp != 0 ? cmp : a.WinRight.CompareTo(b.WinRight);
                });

                bool IsSameRow(HeaderToken a, HeaderToken b) =>
                    Math.Abs(a.WinCenterY - b.WinCenterY) <= Math.Max(14.0 * s, Math.Max(a.WinHeight, b.WinHeight) * 0.65);

                bool IsWindowCaptionToken(HeaderToken tok) =>
                    headerBottomY >= 48.0 * s &&
                    tok.WinCenterY < Math.Max(24.0 * s, headerBottomY * 0.42) &&
                    tok.WinLeft >= w - 160.0 * s &&
                    tok.Text is "—" or "－" or "-" or "□" or "口" or "❐" or "×" or "✕" or "✖" or "_";

                int FindImmediateLeftNeighbor(int idx, double maxGap, out bool tightlyLeftAdjacent)
                {
                    var cur = rowTokens[idx];
                    int immediateIdx = -1;
                    for (int j = idx - 1; j >= 0; j--)
                    {
                        var cand = rowTokens[j];
                        if (!IsSameRow(cand, cur) || IsWindowCaptionToken(cand)) continue;
                        if (cand.WinRight <= cur.WinLeft + 4.0 * s)
                        {
                            immediateIdx = j;
                            break;
                        }
                    }
                    tightlyLeftAdjacent = immediateIdx >= 0 && (cur.WinLeft - rowTokens[immediateIdx].WinRight) <= maxGap;
                    return immediateIdx;
                }

                bool HasRightAdjacentNonMoreToken(int idx, int moreIdx)
                {
                    var cur = rowTokens[idx];
                    for (int j = idx + 1; j < rowTokens.Count; j++)
                    {
                        if (j == moreIdx) continue;
                        var r = rowTokens[j];
                        if (!IsSameRow(cur, r) || IsWindowCaptionToken(r)) continue;
                        if (r.WinLeft >= cur.WinRight - 4.0 * s && (r.WinLeft - cur.WinRight) <= 24.0 * s)
                        {
                            return true;
                        }
                    }
                    return false;
                }

                // 1. Structurally grounded moreLine ("...") detection in visRect paneRight coordinates
                HeaderToken? moreToken = null;
                int moreTokenIdx = -1;
                bool moreMatchesCollapsed = false;
                bool moreMatchesExpanded = false;
                for (int i = rowTokens.Count - 1; i >= 0; i--)
                {
                    var tok = rowTokens[i];
                    if (!IsPureEllipsisMoreToken(tok.Text) || tok.WinWidth > 56.0 * s) continue;

                    bool matchesCollapsed = allowCollapsed &&
                        (paneRightCollapsed - tok.WinRight) >= -8.0 * s &&
                        (paneRightCollapsed - tok.WinRight) <= 44.0 * s &&
                        (paneRightCollapsed - tok.WinLeft) <= 74.0 * s;
                    bool matchesExpanded = allowExpanded &&
                        (paneRightExpMax - tok.WinRight) >= -8.0 * s &&
                        (paneRightExpMin - tok.WinRight) <= 44.0 * s &&
                        (paneRightExpMin - tok.WinLeft) <= 74.0 * s;
                    if (!matchesCollapsed && !matchesExpanded) continue;

                    bool hasRightContent = false;
                    for (int j = i + 1; j < rowTokens.Count; j++)
                    {
                        var r = rowTokens[j];
                        if (IsSameRow(tok, r) && !IsWindowCaptionToken(r) && r.WinLeft >= tok.WinRight - 2.0 * s)
                        {
                            hasRightContent = true;
                            break;
                        }
                    }
                    if (hasRightContent) continue;

                    int lnIdx = FindImmediateLeftNeighbor(i, 22.0 * s, out bool tightlyLeftAdjacent);
                    if (tightlyLeftAdjacent && lnIdx >= 0)
                    {
                        var ln = rowTokens[lnIdx];
                        if (!TryParseHistoryOcrToken(ln.Text, out bool lnFull, out bool lnHasPrefix) || !lnFull || lnHasPrefix)
                        {
                            continue;
                        }
                        _ = FindImmediateLeftNeighbor(lnIdx, 22.0 * s, out bool lnChained);
                        if (lnChained) continue;
                    }

                    moreToken = tok;
                    moreTokenIdx = i;
                    moreMatchesCollapsed = matchesCollapsed;
                    moreMatchesExpanded = matchesExpanded;
                    break;
                }

                // 2. Qualified history candidate selection
                HeaderToken? histToken = null;
                for (int i = rowTokens.Count - 1; i >= 0; i--)
                {
                    var c = rowTokens[i];
                    if (!TryParseHistoryOcrToken(c.Text, out bool isFullToken, out bool hasWordPrefix) || !isFullToken)
                    {
                        continue;
                    }
                    if (HasRightAdjacentNonMoreToken(i, moreTokenIdx)) continue;

                    _ = FindImmediateLeftNeighbor(i, 22.0 * s, out bool isWordSpaceChained);

                    bool qualified = false;
                    if (moreToken is { } m)
                    {
                        if (c.WinRight <= m.WinLeft + 6.0 * s)
                        {
                            double gapToMore = m.WinLeft - c.WinRight;
                            double spanToMore = m.WinLeft - c.WinLeft;

                            if (hasWordPrefix)
                            {
                                int prefixLen = GetHistoryPrefixLength(c.Text);
                                qualified = prefixLen <= 7 &&
                                            c.WinWidth >= 90.0 * s &&
                                            gapToMore >= 6.0 * s && gapToMore <= 22.0 * s &&
                                            IsAtRightEdgeOfPane(c.WinRight, 44.0 * s, 68.0 * s, moreMatchesCollapsed, moreMatchesExpanded);
                            }
                            else if (IsTruncatedHistoryToken(c.Text))
                            {
                                qualified = !isWordSpaceChained &&
                                            gapToMore >= 6.0 * s && gapToMore <= 48.0 * s &&
                                            spanToMore <= 150.0 * s &&
                                            IsAtRightEdgeOfPane(c.WinRight, 58.0 * s, 88.0 * s, moreMatchesCollapsed, moreMatchesExpanded) &&
                                            IsAtRightEdgeOfPane(c.WinLeft, 108.0 * s, 134.0 * s, moreMatchesCollapsed, moreMatchesExpanded);
                            }
                            else
                            {
                                double maxGap = isWordSpaceChained ? 20.0 * s : 32.0 * s;
                                qualified = gapToMore >= 6.0 * s && gapToMore <= maxGap &&
                                            spanToMore <= 150.0 * s &&
                                            IsAtRightEdgeOfPane(c.WinRight, 42.0 * s, 68.0 * s, moreMatchesCollapsed, moreMatchesExpanded);
                            }
                        }
                    }
                    else if (!isWordSpaceChained)
                    {
                        if (hasWordPrefix)
                        {
                            int prefixLen = GetHistoryPrefixLength(c.Text);
                            qualified = prefixLen <= 7 &&
                                        c.WinWidth >= 100.0 * s &&
                                        IsAtRightEdgeOfPane(c.WinRight, 50.0 * s, 60.0 * s, allowCollapsed, allowExpanded);
                        }
                        else if (IsTruncatedHistoryToken(c.Text))
                        {
                            qualified = c.WinWidth >= 32.0 * s && c.WinWidth <= 76.0 * s &&
                                        IsAtRightEdgeOfPane(c.WinRight, 58.0 * s, 88.0 * s, allowCollapsed, allowExpanded) &&
                                        IsAtRightEdgeOfPane(c.WinLeft, 108.0 * s, 134.0 * s, allowCollapsed, allowExpanded);
                        }
                        else
                        {
                            double collapsedMaxDistRight = Math.Max(68.0 * s, 0.095 * w);
                            bool collapsedOk = allowCollapsed &&
                                (paneRightCollapsed - c.WinRight) >= 42.0 * s &&
                                (paneRightCollapsed - c.WinRight) <= collapsedMaxDistRight &&
                                (paneRightCollapsed - c.WinLeft) >= 100.0 * s &&
                                (paneRightCollapsed - c.WinLeft) <= 152.0 * s;
                            bool expandedOk = allowExpanded &&
                                (paneRightExpMax - c.WinRight) >= 42.0 * s &&
                                (paneRightExpMin - c.WinRight) <= 70.0 * s &&
                                (paneRightExpMax - c.WinLeft) >= 100.0 * s &&
                                (paneRightExpMin - c.WinLeft) <= 134.0 * s;
                            qualified = collapsedOk || expandedOk;
                        }
                    }

                    if (qualified)
                    {
                        if (histToken is null ||
                            (!IsTruncatedHistoryToken(c.Text) && IsTruncatedHistoryToken(histToken.Value.Text)))
                        {
                            histToken = c;
                        }
                        if (!IsTruncatedHistoryToken(c.Text)) break;
                    }
                }

                if (histToken is { } hTok)
                {
                    var histLine = hTok.Line;
                    var (hx, hy) = ImageCenterToScreen(cropRect, ocr, histLine.Bounds);
                    _ = TryParseHistoryOcrToken(hTok.Text, out _, out bool histHasWordPrefix);
                    bool isMergedWithTitle = hTok.WinWidth > 90.0 * s || histHasWordPrefix;
                    if (isMergedWithTitle)
                    {
                        hx = (int)Math.Round(visRect.Left + hTok.WinRight - 20.0 * s);
                    }

                    var hRect = isMergedWithTitle
                        ? new RectInt32(hx - btnW / 2, hy - btnH / 2, btnW, btnH)
                        : new RectInt32(
                            cropRect.Left + (int)Math.Round(histLine.Bounds.X * sxRatio),
                            cropRect.Top + (int)Math.Round(histLine.Bounds.Y * syRatio),
                            Math.Max(btnW, (int)Math.Round(hTok.WinWidth)),
                            Math.Max(btnH, (int)Math.Round(hTok.WinHeight)));

                    int mx = hx + (int)Math.Round(61 * s);
                    int my = hy;
                    var mRect = new RectInt32(mx - moreW / 2, my - btnH / 2, moreW, btnH);

                    if (moreToken is { } mTok && mTok.WinLeft > hx - visRect.Left)
                    {
                        (mx, my) = ImageCenterToScreen(cropRect, ocr, mTok.Line.Bounds);
                        mRect = new RectInt32(
                            cropRect.Left + (int)Math.Round(mTok.Line.Bounds.X * sxRatio),
                            cropRect.Top + (int)Math.Round(mTok.Line.Bounds.Y * syRatio),
                            Math.Max(moreW, (int)Math.Round(mTok.WinWidth)),
                            Math.Max(btnH, (int)Math.Round(mTok.WinHeight)));
                    }

                    return new WeChatHeaderButtonsTarget(hx, hy, hRect, mx, my, mRect, MatchedOcrText: true);
                }

                // 3. Icon-only header fallback: align Y to leftmost non-caption title token in visRect coords
                double titleRightLimit = sidebarExpanded == true ? paneRightExpMax - 80.0 * s : w - 120.0 * s;
                if (dividerX is { } divX && titleRightLimit < divX + 40.0 * s)
                {
                    titleRightLimit = divX + 40.0 * s;
                }
                foreach (var tok in rowTokens)
                {
                    if (IsWindowCaptionToken(tok) || tok.WinLeft >= titleRightLimit) continue;
                    if (dividerX is { } dx && tok.WinLeft < dx - 4.0 * s) continue;
                    int ty = visRect.Top + (int)Math.Round(tok.WinCenterY);
                    if (ty >= visRect.Top + (int)Math.Round(22 * s) && ty <= visRect.Top + headerBottomY - (int)Math.Round(6 * s))
                    {
                        fbHistY = ty;
                        fbMoreY = ty;
                        break;
                    }
                }
            }

            return new WeChatHeaderButtonsTarget(
                ChatHistoryX: fbHistX,
                ChatHistoryY: fbHistY,
                ChatHistoryRect: new RectInt32(fbHistX - btnW / 2, fbHistY - btnH / 2, btnW, btnH),
                MoreX: fbMoreX,
                MoreY: fbMoreY,
                MoreRect: new RectInt32(fbMoreX - moreW / 2, fbMoreY - btnH / 2, moreW, btnH),
                MatchedOcrText: false);
        }

        private static bool IsPureEllipsisMoreToken(string text)
        {
            string t = text.Trim();
            if (t.Length is < 1 or > 7) return false;
            int nonWsCount = 0;
            bool hasEllipsisChar = false;
            foreach (char ch in t)
            {
                if (char.IsWhiteSpace(ch)) continue;
                if (ch == '…')
                {
                    hasEllipsisChar = true;
                    nonWsCount++;
                    continue;
                }
                if (ch is '.' or '·' or '•' or '∙' or '⋅')
                {
                    nonWsCount++;
                    continue;
                }
                return false;
            }
            return hasEllipsisChar ? nonWsCount is >= 1 and <= 2 : nonWsCount is >= 2 and <= 6;
        }

        private static bool IsTruncatedHistoryToken(string text) =>
            !text.Contains("聊天记录", StringComparison.Ordinal) &&
            text.Contains("聊天记", StringComparison.Ordinal);

        private static int GetHistoryPrefixLength(string text)
        {
            string trimmed = text.Trim();
            int idx = trimmed.LastIndexOf("聊天记录", StringComparison.Ordinal);
            if (idx < 0) idx = trimmed.LastIndexOf("聊天记", StringComparison.Ordinal);
            return idx > 0 ? idx : 0;
        }

        private static bool TryParseHistoryOcrToken(string text, out bool isFullToken, out bool hasWordPrefix)
        {
            string t = text.Trim();
            int tokenIdx = t.LastIndexOf("聊天记录", StringComparison.Ordinal);
            int tokenLen = 4;
            if (tokenIdx < 0)
            {
                tokenIdx = t.LastIndexOf("聊天记", StringComparison.Ordinal);
                tokenLen = 3;
            }

            if (tokenIdx >= 0)
            {
                isFullToken = true;
                int trailStart = tokenIdx + tokenLen;
                if (trailStart < t.Length)
                {
                    if (t.IndexOf("..", trailStart, StringComparison.Ordinal) >= 0)
                    {
                        hasWordPrefix = false;
                        return false;
                    }

                    int nonWsCount = 0;
                    int dotCount = 0;
                    for (int i = trailStart; i < t.Length; i++)
                    {
                        char ch = t[i];
                        if (!IsAllowedHistoryTrailingChar(ch))
                        {
                            hasWordPrefix = false;
                            return false;
                        }
                        if (!char.IsWhiteSpace(ch))
                        {
                            nonWsCount++;
                            if (ch == '.') dotCount++;
                        }
                    }

                    if (nonWsCount > 2 || dotCount > 1)
                    {
                        hasWordPrefix = false;
                        return false;
                    }
                }

                hasWordPrefix = false;
                for (int i = 0; i < tokenIdx; i++)
                {
                    if (char.IsLetterOrDigit(t[i]))
                    {
                        hasWordPrefix = true;
                        break;
                    }
                }
                return true;
            }

            isFullToken = false;
            hasWordPrefix = false;
            return false;
        }

        private static bool IsHistoryButtonOcrText(string text, PixelRect bounds, int imageWidth)
        {
            if (!TryParseHistoryOcrToken(text, out bool isFullToken, out bool hasWordPrefix))
            {
                return false;
            }
            if (!isFullToken)
            {
                return false;
            }

            double rightRatio = imageWidth > 0 ? (bounds.X + bounds.Width) / (double)imageWidth : 1.0;
            return hasWordPrefix
                ? rightRatio >= 0.38
                : rightRatio >= 0.22;
        }

        private static bool IsAllowedHistoryTrailingChar(char ch) =>
            char.IsWhiteSpace(ch) ||
            ch is '.' or '·' or '•' or '∙' or '⋅' or 'v' or 'V' or '⌄' or '∨' or '▾' or '▽' or '▼';

        internal static Win32WindowHelper.TopLevelWindowRect? FindChatHistoryPopupWindow(int ownerPid, nint excludeMainHwnd)
        {
            if (ownerPid <= 0) return null;
            var wins = Win32WindowHelper.EnumVisibleTopLevelWindowsForPid(ownerPid, excludeMainHwnd);
            return wins
                .Where(w => w.Rect.Width >= 240 && w.Rect.Height >= 200)
                .OrderByDescending(w => w.Title.Contains("的聊天记录", StringComparison.Ordinal))
                .ThenByDescending(w => w.Title.Contains("聊天记录", StringComparison.Ordinal))
                .FirstOrDefault(w => w.Title.Contains("聊天记录", StringComparison.Ordinal));
        }

        internal static (int StartX, int StartY, int EndX, int EndY) ComputePopupDragPoints(
            Win32WindowHelper.RECT popupRect,
            double scale)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int dragX = popupRect.Left + (int)Math.Round(popupRect.Width * 0.48);
            int minStartY = popupRect.Top + (int)Math.Round(66 * s);
            int startY = Math.Max(minStartY, popupRect.Top + (int)Math.Round(popupRect.Height * 0.24));
            int maxEndY = popupRect.Bottom - (int)Math.Round(68 * s);
            int endY = Math.Min(maxEndY, popupRect.Top + (int)Math.Round(popupRect.Height * 0.78));
            if (endY - startY < Math.Max(48, (int)Math.Round(48 * s)))
            {
                startY = popupRect.Top + Math.Max(20, (int)Math.Round(popupRect.Height * 0.22));
                endY = popupRect.Top + Math.Min(popupRect.Height - 20, Math.Max(startY + 48, (int)Math.Round(popupRect.Height * 0.76)));
            }
            return (dragX, startY, dragX, endY);
        }

        internal static async Task<(int ScreenX, int ScreenY, RectInt32 ButtonRect, bool MatchedOcr)> LocatePopupCopyButtonAsync(
            nint popupHwnd,
            Win32WindowHelper.RECT popupRect,
            double scale,
            CancellationToken ct)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int btnW = Math.Max(44, (int)Math.Round(96 * s));
            int btnH = Math.Max(22, (int)Math.Round(32 * s));
            int fbX = popupRect.Left + popupRect.Width / 2;
            int fbY = popupRect.Bottom - (int)Math.Round(28 * s);
            var fbRect = new RectInt32(fbX - btnW / 2, fbY - btnH / 2, btnW, btnH);

            var cap = await CaptureWindowCropAndOcrAsync(
                popupHwnd,
                popupRect,
                fracX: 0.0,
                fracY: 0.74,
                fracW: 1.0,
                fracH: 0.26,
                stageLabel: "识别聊天记录底部复制按钮",
                ct: ct,
                settleDelayMs: 0,
                showOverlay: false,
                preferVisibleBounds: true);

            if (cap is { } c)
            {
                var copyLine = c.Ocr.Lines
                    .Where(l => l.Text.Contains("复制", StringComparison.Ordinal))
                    .OrderByDescending(l => string.Equals(l.Text.Trim(), "复制", StringComparison.Ordinal))
                    .ThenBy(l => Math.Abs((l.Bounds.X + l.Bounds.Width * 0.5) - c.Ocr.ImageWidth * 0.5))
                    .FirstOrDefault();

                if (copyLine is not null)
                {
                    var (cx, cy) = ImageCenterToScreen(c.CropRect, c.Ocr, copyLine.Bounds);
                    double sxRatio = c.Ocr.ImageWidth > 0 ? (double)c.CropRect.Width / c.Ocr.ImageWidth : 1.0;
                    double syRatio = c.Ocr.ImageHeight > 0 ? (double)c.CropRect.Height / c.Ocr.ImageHeight : 1.0;
                    var bRect = new RectInt32(
                        c.CropRect.Left + (int)Math.Round(copyLine.Bounds.X * sxRatio),
                        c.CropRect.Top + (int)Math.Round(copyLine.Bounds.Y * syRatio),
                        Math.Max(btnW / 2, (int)Math.Round(copyLine.Bounds.Width * sxRatio)),
                        Math.Max(btnH, (int)Math.Round(copyLine.Bounds.Height * syRatio)));
                    return (cx, cy, bRect, true);
                }
            }

            return (fbX, fbY, fbRect, false);
        }

        internal static Win32WindowHelper.RECT ComputeRightSidebarRect(
            Win32WindowHelper.RECT visRect,
            int headerBottomY,
            double scale)
        {
            double s = double.IsFinite(scale) && scale > 0.4 ? scale : 1.0;
            int safeW = Math.Max(1, visRect.Width);
            int safeH = Math.Max(1, visRect.Height);
            int minSidebarW = Math.Min(180, safeW);
            int maxSidebarW = Math.Min(360, Math.Max(minSidebarW, safeW / 2));
            int sidebarW = Math.Clamp((int)Math.Round(safeW * 0.26), minSidebarW, maxSidebarW);
            int maxTop = Math.Min(safeH - 1, Math.Max(50, safeH / 5));
            int desiredMinTop = (int)Math.Min(int.MaxValue, Math.Round(48.0 * s));
            int minTop = Math.Max(0, Math.Min(desiredMinTop, maxTop));
            int topOffset = Math.Clamp(headerBottomY, minTop, maxTop);
            return new Win32WindowHelper.RECT
            {
                Left = visRect.Right - sidebarW,
                Top = visRect.Top + topOffset,
                Right = visRect.Right,
                Bottom = visRect.Bottom
            };
        }

        internal static Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureRightSidebarAndOcrAsync(
            nint mainHwnd,
            Win32WindowHelper.RECT visRect,
            int headerBottomY,
            double scale,
            CancellationToken ct)
        {
            var sbRect = ComputeRightSidebarRect(visRect, headerBottomY, scale);
            double fracX = Math.Clamp((double)(sbRect.Left - visRect.Left) / Math.Max(1, visRect.Width), 0.5, 0.90);
            double fracY = Math.Clamp((double)(sbRect.Top - visRect.Top) / Math.Max(1, visRect.Height), 0.04, 0.30);
            double fracW = Math.Clamp((double)sbRect.Width / Math.Max(1, visRect.Width), 0.10, 0.50);
            double fracH = Math.Clamp((double)sbRect.Height / Math.Max(1, visRect.Height), 0.50, 0.96);

            return CaptureWindowCropAndOcrAsync(
                mainHwnd,
                visRect,
                fracX: fracX,
                fracY: fracY,
                fracW: fracW,
                fracH: fracH,
                stageLabel: "识别群聊右侧信息栏",
                ct: ct,
                settleDelayMs: 0,
                showOverlay: false,
                preferVisibleBounds: true);
        }

        internal static (int ScreenX, int ScreenY, RectInt32 AvatarRect) ComputePrivateSidebarAvatarTarget(
            Win32WindowHelper.RECT sbRect,
            double scale,
            byte[]? sbTopBgra,
            int sbTopW,
            int sbTopH,
            OcrRecognitionResult? sbTopOcr)
        {
            double s = double.IsFinite(scale) && scale > 0.4 ? scale : 1.0;
            int avSize = Math.Clamp((int)Math.Round(42 * s), 28, 92);

            static bool TryDetectAvatarBoxInRoi(
                byte[]? bgra, int imgW, int imgH,
                int roiL, int roiT, int roiR, int roiB,
                double sc,
                out int cx, out int cy, out int boxW, out int boxH)
            {
                cx = 0; cy = 0; boxW = 0; boxH = 0;
                if (bgra is null || imgW < 80 || imgH < 48 || bgra.Length < imgW * imgH * 4) return false;

                int x0 = Math.Clamp(roiL, 0, imgW - 1);
                int y0 = Math.Clamp(roiT, 0, imgH - 1);
                int x1 = Math.Clamp(roiR, x0 + 1, imgW);
                int y1 = Math.Clamp(roiB, y0 + 1, imgH);
                if (x1 - x0 < 16 || y1 - y0 < 16) return false;

                int bgX = Math.Clamp(imgW - (int)Math.Round(12 * sc), 0, imgW - 1);
                int bgY = Math.Clamp((int)Math.Round(8 * sc), 0, imgH - 1);
                int bgIdx = (bgY * imgW + bgX) * 4;
                byte bgB = bgra[bgIdx];
                byte bgG = bgra[bgIdx + 1];
                byte bgR = bgra[bgIdx + 2];

                int minDim = Math.Max(14, (int)Math.Round(20 * sc));
                int maxDim = Math.Max(48, (int)Math.Round(66 * sc));
                int minColFg = Math.Max(6, (int)Math.Round(10 * sc));
                int maxInternalGap = Math.Max(2, (int)Math.Round(4 * sc));

                // Scan column-by-column to isolate the leftmost horizontally-separated blob
                // (skips 1-2px dividers and stops at the background gap before '+').
                var colFg = new int[x1 - x0];
                for (int x = x0; x < x1; x++)
                {
                    int cnt = 0;
                    for (int y = y0; y < y1; y++)
                    {
                        int idx = (y * imgW + x) * 4;
                        int delta = Math.Abs(bgra[idx] - bgB) + Math.Abs(bgra[idx + 1] - bgG) + Math.Abs(bgra[idx + 2] - bgR);
                        if (delta > 28)
                        {
                            cnt++;
                        }
                    }
                    colFg[x - x0] = cnt;
                }

                int bandL = -1;
                int bandR = -1;
                int i = 0;
                while (i < colFg.Length)
                {
                    if (colFg[i] < minColFg)
                    {
                        i++;
                        continue;
                    }
                    int start = i;
                    int lastActive = i;
                    int gap = 0;
                    i++;
                    while (i < colFg.Length)
                    {
                        if (colFg[i] >= minColFg)
                        {
                            lastActive = i;
                            gap = 0;
                        }
                        else
                        {
                            gap++;
                            if (gap > maxInternalGap) break;
                        }
                        i++;
                    }
                    int w = lastActive - start + 1;
                    if (w >= minDim && w <= maxDim)
                    {
                        bandL = x0 + start;
                        bandR = x0 + lastActive + 1;
                        break;
                    }
                }

                if (bandL < 0 || bandL - x0 > (int)Math.Round(64 * sc)) return false;

                int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
                int fgCount = 0;
                for (int y = y0; y < y1; y++)
                {
                    int rowOff = y * imgW * 4;
                    int rowFg = 0;
                    int rMinX = int.MaxValue, rMaxX = -1;
                    for (int x = bandL; x < bandR; x++)
                    {
                        int idx = rowOff + x * 4;
                        int delta = Math.Abs(bgra[idx] - bgB) + Math.Abs(bgra[idx + 1] - bgG) + Math.Abs(bgra[idx + 2] - bgR);
                        if (delta > 28)
                        {
                            rowFg++;
                            if (x < rMinX) rMinX = x;
                            if (x > rMaxX) rMaxX = x;
                        }
                    }
                    // Require at least a small horizontal span so thin horizontal borders do not pollute bounds
                    if (rowFg >= minColFg)
                    {
                        fgCount += rowFg;
                        if (rMinX < minX) minX = rMinX;
                        if (rMaxX > maxX) maxX = rMaxX;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }

                if (maxX <= minX || maxY <= minY || fgCount < 60) return false;
                boxW = maxX - minX + 1;
                boxH = maxY - minY + 1;
                if (boxW < minDim || boxW > maxDim || boxH < minDim || boxH > maxDim) return false;

                cx = (minX + maxX) / 2;
                cy = (minY + maxY) / 2;
                return true;
            }

            // Tier 1: Anchor horizontally & vertically using sidebar OCR (contact name above "查找聊天内容")
            if (sbTopOcr is not null && sbTopOcr.Lines.Count > 0)
            {
                int refW = sbTopW > 0 ? sbTopW : Math.Max(1, sbRect.Width);
                int refH = sbTopH > 0 ? sbTopH : Math.Max(1, sbRect.Height);
                double sxRatio = sbTopOcr.ImageWidth > 0 ? (double)refW / sbTopOcr.ImageWidth : 1.0;
                double syRatio = sbTopOcr.ImageHeight > 0 ? (double)refH / sbTopOcr.ImageHeight : 1.0;

                var findLine = sbTopOcr.Lines
                    .Where(l =>
                        l.Text.Contains("查找聊天", StringComparison.Ordinal) &&
                        l.Bounds.X * sxRatio <= 125 * s &&
                        l.Bounds.Y * syRatio >= 56 * s)
                    .OrderBy(l => l.Bounds.Y)
                    .FirstOrDefault();

                double nameMaxY = findLine is not null ? Math.Min(115 * s, findLine.Bounds.Y * syRatio - 4 * s) : 108 * s;
                var nameLine = sbTopOcr.Lines
                    .Where(l =>
                    {
                        string t = l.Text.Trim();
                        if (string.IsNullOrEmpty(t) || t is "+" or "＋" or "添加") return false;
                        if (t.Contains("查找聊天", StringComparison.Ordinal) ||
                            t.Contains("消息免打扰", StringComparison.Ordinal) ||
                            t.Contains("置顶聊天", StringComparison.Ordinal)) return false;
                        double lx = l.Bounds.X * sxRatio;
                        double ly = l.Bounds.Y * syRatio;
                        return lx <= 115 * s && ly >= 36 * s && ly <= nameMaxY;
                    })
                    .OrderBy(l => l.Bounds.Y)
                    .FirstOrDefault();

                if (nameLine is not null)
                {
                    double anchorLeft = Math.Clamp(nameLine.Bounds.X * sxRatio, 6 * s, 90 * s);
                    double anchorTop = nameLine.Bounds.Y * syRatio;
                    if (TryDetectAvatarBoxInRoi(
                            sbTopBgra, sbTopW, sbTopH,
                            (int)Math.Round(anchorLeft - 8 * s),
                            (int)Math.Round(6 * s),
                            (int)Math.Round(anchorLeft + 58 * s),
                            (int)Math.Round(Math.Max(32 * s, anchorTop - 2 * s)),
                            s,
                            out int pxCx, out int pxCy, out int pxW, out int pxH))
                    {
                        int sx = sbRect.Left + pxCx;
                        int sy = sbRect.Top + pxCy;
                        return (sx, sy, new RectInt32(sx - pxW / 2, sy - pxH / 2, pxW, pxH));
                    }

                    int ax = sbRect.Left + (int)Math.Round(anchorLeft + 21 * s);
                    int ay = sbRect.Top + (int)Math.Round(Math.Clamp(anchorTop - 24 * s, 24 * s, Math.Max(26 * s, anchorTop - 6 * s)));
                    return (ax, ay, new RectInt32(ax - avSize / 2, ay - avSize / 2, avSize, avSize));
                }

                if (findLine is not null)
                {
                    double anchorLeft = Math.Clamp(findLine.Bounds.X * sxRatio, 6 * s, 90 * s);
                    double anchorTop = findLine.Bounds.Y * syRatio;
                    int ax = sbRect.Left + (int)Math.Round(anchorLeft + 21 * s);
                    int ay = sbRect.Top + (int)Math.Round(Math.Clamp(anchorTop - 72 * s, 26 * s, 52 * s));
                    return (ax, ay, new RectInt32(ax - avSize / 2, ay - avSize / 2, avSize, avSize));
                }
            }

            // Tier 2: Pixel avatar box detection in top-left ROI (left of '+' button)
            if (TryDetectAvatarBoxInRoi(
                    sbTopBgra, sbTopW, sbTopH,
                    (int)Math.Round(8 * s),
                    (int)Math.Round(8 * s),
                    (int)Math.Round(108 * s),
                    (int)Math.Round(72 * s),
                    s,
                    out int cx, out int cy, out int bw, out int bh))
            {
                int sx = sbRect.Left + cx;
                int sy = sbRect.Top + cy;
                return (sx, sy, new RectInt32(sx - bw / 2, sy - bh / 2, bw, bh));
            }

            // Tier 3: DPI-scaled geometric fallback
            int fbX = sbRect.Left + (int)Math.Round(42 * s);
            int fbY = sbRect.Top + (int)Math.Round(40 * s);
            return (fbX, fbY, new RectInt32(fbX - avSize / 2, fbY - avSize / 2, avSize, avSize));
        }

        internal static bool LooksLikePrivateProfileCard(OcrRecognitionResult? ocr)
        {
            if (ocr is null || ocr.Lines.Count == 0) return false;
            string full = ocr.FullText;
            if (string.IsNullOrWhiteSpace(full)) return false;

            string[] keywords =
            [
                "微信号", "昵称", "地区", "朋友资料", "备注", "朋友圈",
                "共同群聊", "个性签名", "来源", "添加时间", "发消息",
                "语音聊天", "视频聊天", "更多信息", "添加到通讯录"
            ];
            foreach (string kw in keywords)
            {
                if (full.Contains(kw, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        internal static async Task<(nint PopupHwnd, Win32WindowHelper.RECT CardRect, OcrRecognitionResult Ocr)?> WaitForPrivateProfileCardAsync(
            nint mainHwnd,
            int ownerPid,
            Win32WindowHelper.RECT visRect,
            int dividerX,
            double scale,
            HashSet<nint> beforeHwnds,
            byte[]? baselineSearchBgra,
            Win32WindowHelper.RECT searchZoneRect,
            CancellationToken ct)
        {
            double s = double.IsFinite(scale) && scale > 0.4 ? scale : 1.0;
            int maxWaitMs = 1600;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            static bool IsExcludedOverlayOrHistoryWindow(Win32WindowHelper.TopLevelWindowRect w) =>
                string.Equals(w.ClassName, "WeixinOrcOcrHudOverlayClass", StringComparison.Ordinal) ||
                string.Equals(w.ClassName, "WeixinOrcClickOverlayClass", StringComparison.Ordinal) ||
                w.Title.Contains("聊天记录", StringComparison.Ordinal);

            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                await DelayJitteredAsync(24, 44, ct);
                if (Win32WindowHelper.IsEscapePressed())
                {
                    return null;
                }

                // Tier 1: New visible top-level HWND belonging to ownerPid (e.g., Qt6 floating profile card or MockWeChat4ProfileCard)
                if (ownerPid > 0)
                {
                    var wins = Win32WindowHelper.EnumVisibleTopLevelWindowsForPid(ownerPid, mainHwnd);
                    var candidate = wins.FirstOrDefault(w =>
                        !beforeHwnds.Contains(w.Hwnd) &&
                        !IsExcludedOverlayOrHistoryWindow(w) &&
                        w.Rect.Width >= 180 &&
                        w.Rect.Height >= 200 &&
                        w.Rect.Width <= Math.Max(480, (int)Math.Round(720 * s)) &&
                        w.Rect.Height <= Math.Max(520, (int)Math.Round(920 * s)));

                    if (candidate is not null)
                    {
                        await DelayJitteredAsync(70, 115, ct);
                        var cardRect = GetEffectiveWindowRect(
                            candidate.Hwnd, candidate.Rect, preferVisibleBounds: true, minWidth: 180, minHeight: 200);

                        using var cardBmp = await Task.Run(
                            () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(
                                cardRect.Left, cardRect.Top, cardRect.Width, cardRect.Height),
                            ct);
                        var ocr = cardBmp is not null && AppServices.Ocr.RapidEngine.IsAvailable
                            ? await AppServices.Ocr.RapidEngine.RecognizeAsync(cardBmp, ct)
                            : new OcrRecognitionResult
                            {
                                ImageWidth = Math.Max(1, cardRect.Width),
                                ImageHeight = Math.Max(1, cardRect.Height),
                                Lines = []
                            };

                        return (candidate.Hwnd, cardRect, ocr);
                    }
                }

                // Tier 2: In-window / child popup visual diff inside searchZoneRect
                if (baselineSearchBgra is not null && searchZoneRect.Width >= 140 && searchZoneRect.Height >= 160)
                {
                    byte[]? curBgra = Win32WindowHelper.CaptureScreenRectBgra(
                        searchZoneRect.Left, searchZoneRect.Top, searchZoneRect.Width, searchZoneRect.Height);
                    if (curBgra is not null &&
                        CountDifferingPixels(baselineSearchBgra, curBgra, threshold: 28, stopAt: 120, pixelStep: 3) >= 120)
                    {
                        await DelayJitteredAsync(70, 115, ct);
                        byte[]? settledBgra = Win32WindowHelper.CaptureScreenRectBgra(
                            searchZoneRect.Left, searchZoneRect.Top, searchZoneRect.Width, searchZoneRect.Height) ?? curBgra;

                        if (TryComputeVisualDiffBounds(
                                baselineSearchBgra, settledBgra, searchZoneRect.Width, searchZoneRect.Height,
                                out int dLeft, out int dTop, out int dRight, out int dBottom))
                        {
                            var cardRect = new Win32WindowHelper.RECT
                            {
                                Left = searchZoneRect.Left + dLeft,
                                Top = searchZoneRect.Top + dTop,
                                Right = searchZoneRect.Left + dRight + 1,
                                Bottom = searchZoneRect.Top + dBottom + 1
                            };
                            if (cardRect.Width >= 140 && cardRect.Height >= 160)
                            {
                                using var cardBmp = await Task.Run(
                                    () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(
                                        cardRect.Left, cardRect.Top, cardRect.Width, cardRect.Height),
                                    ct);
                                if (cardBmp is not null)
                                {
                                    var ocr = AppServices.Ocr.RapidEngine.IsAvailable
                                        ? await AppServices.Ocr.RapidEngine.RecognizeAsync(cardBmp, ct)
                                        : new OcrRecognitionResult
                                        {
                                            ImageWidth = cardBmp.PixelWidth,
                                            ImageHeight = cardBmp.PixelHeight,
                                            Lines = []
                                        };
                                    if (LooksLikePrivateProfileCard(ocr) || ocr.Lines.Count >= 2)
                                    {
                                        return (nint.Zero, cardRect, ocr);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            _ = visRect;
            _ = dividerX;
            return null;
        }

        private static bool TryComputeVisualDiffBounds(
            byte[] baselineBgra,
            byte[] currentBgra,
            int width,
            int height,
            out int minX,
            out int minY,
            out int maxX,
            out int maxY)
        {
            minX = int.MaxValue;
            minY = int.MaxValue;
            maxX = -1;
            maxY = -1;
            if (width <= 0 || height <= 0 || baselineBgra.Length < width * height * 4 || currentBgra.Length < width * height * 4)
            {
                return false;
            }

            var colCounts = new int[width];
            for (int y = 0; y < height; y += 2)
            {
                int rowOff = y * width * 4;
                int rowHits = 0;
                for (int x = 0; x < width; x += 2)
                {
                    int idx = rowOff + x * 4;
                    int delta = Math.Abs(baselineBgra[idx] - currentBgra[idx]) +
                                Math.Abs(baselineBgra[idx + 1] - currentBgra[idx + 1]) +
                                Math.Abs(baselineBgra[idx + 2] - currentBgra[idx + 2]);
                    if (delta > 24)
                    {
                        rowHits++;
                        colCounts[x]++;
                    }
                }
                if (rowHits >= 8)
                {
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }

            for (int x = 0; x < width; x += 2)
            {
                if (colCounts[x] >= 8)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                }
            }

            return maxX > minX && maxY > minY;
        }

        internal static async Task DismissPrivateProfileCardAsync(
            nint mainHwnd,
            nint popupHwnd,
            Win32WindowHelper.RECT visRect,
            int dividerX,
            int headerBottomY,
            Win32WindowHelper.RECT cardRect,
            byte[]? cardPopupBgra)
        {
            bool isMockPopup = popupHwnd != nint.Zero &&
                Win32WindowHelper.IsWindow(popupHwnd) &&
                Win32WindowHelper.GetWindowClassName(popupHwnd).StartsWith("MockWeChat", StringComparison.OrdinalIgnoreCase);

            if (popupHwnd != nint.Zero && Win32WindowHelper.IsWindow(popupHwnd))
            {
                _ = Win32WindowHelper.EnsureWindowTrulyActive(popupHwnd, humanJitter: true);
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                await DelayJitteredAsync(60, 105, CancellationToken.None);

                if (Win32WindowHelper.IsWindow(popupHwnd) && Win32WindowHelper.IsWindowVisible(popupHwnd))
                {
                    if (isMockPopup)
                    {
                        _ = Win32WindowHelper.PostCloseMessage(popupHwnd);
                        await DelayJitteredAsync(40, 75, CancellationToken.None);
                        if (Win32WindowHelper.IsWindow(popupHwnd) && Win32WindowHelper.IsWindowVisible(popupHwnd))
                        {
                            _ = Win32WindowHelper.ShowWindow(popupHwnd, Win32WindowHelper.SW_HIDE);
                        }
                    }
                    else
                    {
                        int neutralX = visRect.Left + Math.Clamp(dividerX + 60, 80, Math.Max(80, visRect.Width - 180));
                        int neutralY = visRect.Top + Math.Max(16, headerBottomY / 2);
                        _ = Win32WindowHelper.LeftClickAt(neutralX, neutralY, mainHwnd, "关闭个人信息名片", skipReactivate: true, humanJitter: true);
                        await DelayJitteredAsync(65, 105, CancellationToken.None);

                        if (Win32WindowHelper.IsWindow(popupHwnd) && Win32WindowHelper.IsWindowVisible(popupHwnd))
                        {
                            _ = Win32WindowHelper.PostCloseMessage(popupHwnd);
                            await DelayJitteredAsync(55, 90, CancellationToken.None);
                        }
                    }
                }
            }
            else
            {
                _ = Win32WindowHelper.EnsureWindowTrulyActive(mainHwnd, humanJitter: true);
                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                await DelayJitteredAsync(65, 105, CancellationToken.None);

                bool stillOpen = false;
                if (cardPopupBgra is not null && cardRect.Width > 16 && cardRect.Height > 16)
                {
                    byte[]? afterBgra = Win32WindowHelper.CaptureScreenRectBgra(
                        cardRect.Left, cardRect.Top, cardRect.Width, cardRect.Height);
                    if (afterBgra is not null)
                    {
                        stillOpen = CountDifferingPixels(cardPopupBgra, afterBgra, threshold: 26, stopAt: 80, pixelStep: 3) < 80;
                    }
                }

                if (stillOpen)
                {
                    int neutralX = visRect.Left + Math.Clamp(dividerX + 60, 80, Math.Max(80, visRect.Width - 180));
                    int neutralY = visRect.Top + Math.Max(16, headerBottomY / 2);
                    _ = Win32WindowHelper.LeftClickAt(neutralX, neutralY, mainHwnd, "关闭个人信息名片", skipReactivate: true, humanJitter: true);
                    await DelayJitteredAsync(60, 100, CancellationToken.None);
                }
            }
        }

        // =========================================================================
        // WeCom (WXWork) Left-Rail Geometry & Unread Session Candidate Helpers
        // =========================================================================

        internal sealed record WeComLeftRailGeometry(
            bool IsExpanded,
            int RailRightX,
            int ListDividerX,
            double RailRightFrac,
            double ListDividerFrac,
            RectInt32? UnreadButtonRect,
            RectInt32? SingleChatButtonRect,
            RectInt32? GroupChatButtonRect,
            PointInt32? ExpandToggleFallbackPoint);

        internal sealed record WeComUnreadSessionCandidate(
            string Title,
            string RowSignature,
            int ClickX,
            int ClickY,
            RectInt32 RowRect,
            bool IsTargetMatch);

        internal static WeComLeftRailGeometry DetectWeComLeftRailFromInputs(
            Win32WindowHelper.RECT visRect,
            SoftwareBitmap? leftStripBmp,
            OcrRecognitionResult? railOcr,
            Win32WindowHelper.RECT railCropRect,
            double scale)
        {
            double s = double.IsFinite(scale) && scale > 0.4 ? scale : 1.0;
            int w = Math.Max(1, visRect.Width);
            int h = Math.Max(1, visRect.Height);

            bool ocrSawExpanded = false;
            RectInt32? unreadBtn = null;
            RectInt32? singleChatBtn = null;
            RectInt32? groupChatBtn = null;

            if (railOcr is not null && railOcr.Lines.Count > 0)
            {
                double sxRatio = railOcr.ImageWidth > 0 ? (double)railCropRect.Width / railOcr.ImageWidth : 1.0;
                double syRatio = railOcr.ImageHeight > 0 ? (double)railCropRect.Height / railOcr.ImageHeight : 1.0;

                foreach (var line in railOcr.Lines
                    .Where(l => l is not null && !string.IsNullOrWhiteSpace(l.Text))
                    .OrderBy(l => l.Bounds.Y)
                    .ThenBy(l => l.Bounds.X))
                {
                    string t = line.Text.Trim();
                    double scrX = railCropRect.Left + line.Bounds.X * sxRatio;
                    double scrY = railCropRect.Top + line.Bounds.Y * syRatio;
                    double scrW = Math.Max(14, line.Bounds.Width * sxRatio);
                    double scrH = Math.Max(14, line.Bounds.Height * syRatio);

                    double relX = scrX - visRect.Left;
                    double relY = scrY - visRect.Top;
                    double relCenterY = relY + scrH * 0.5;

                    if (relX < -4 || relX > w * 0.16)
                    {
                        continue;
                    }
                    if (relCenterY < h * 0.42)
                    {
                        continue;
                    }

                    if (string.Equals(t, "分组", StringComparison.Ordinal))
                    {
                        ocrSawExpanded = true;
                        continue;
                    }

                    var rect = new RectInt32(
                        (int)Math.Round(scrX),
                        (int)Math.Round(scrY),
                        (int)Math.Round(scrW),
                        (int)Math.Round(scrH));

                    if (OcrTextMatcher.IsWeComGroupFilterButtonText(t, "未读"))
                    {
                        ocrSawExpanded = true;
                        unreadBtn ??= rect;
                    }
                    else if (OcrTextMatcher.IsWeComGroupFilterButtonText(t, "单聊"))
                    {
                        ocrSawExpanded = true;
                        singleChatBtn ??= rect;
                    }
                    else if (OcrTextMatcher.IsWeComGroupFilterButtonText(t, "群聊"))
                    {
                        ocrSawExpanded = true;
                        groupChatBtn ??= rect;
                    }
                }
            }

            byte[]? stripPixels = null;
            int bmpW = 0;
            int bmpH = 0;
            if (leftStripBmp is not null && leftStripBmp.PixelWidth >= 80 && leftStripBmp.PixelHeight >= 48)
            {
                try
                {
                    stripPixels = CoreMediaImagingService.CopyBgraPixels(leftStripBmp);
                    bmpW = leftStripBmp.PixelWidth;
                    bmpH = leftStripBmp.PixelHeight;
                }
                catch
                {
                    stripPixels = null;
                }
            }

            static (int X, double Score) FindVerticalBoundaryInRange(
                byte[] pixels,
                int width,
                int height,
                int xStart,
                int xEnd,
                double minScore)
            {
                int safeStart = Math.Max(3, xStart);
                int safeEnd = Math.Min(width - 4, xEnd);
                if (safeEnd < safeStart || height < 24)
                {
                    return (-1, 0);
                }

                int y0 = Math.Clamp((int)Math.Round(height * 0.15), 2, Math.Max(2, height - 10));
                int y1 = Math.Clamp((int)Math.Round(height * 0.85), y0 + 8, height - 1);
                int rows = y1 - y0;
                if (rows < 8)
                {
                    return (-1, 0);
                }

                int yStep = rows > 220 ? Math.Max(1, rows / 140) : 1;
                int bestX = -1;
                double bestScore = 0;

                for (int x = safeStart; x <= safeEnd; x++)
                {
                    double sumC = 0, sumSqC = 0;
                    double sumL = 0, sumSqL = 0;
                    double sumR = 0, sumSqR = 0;
                    int sampled = 0, sepHits = 0, stepHits = 0;

                    for (int y = y0; y < y1; y += yStep)
                    {
                        int rowBase = y * width * 4;
                        int iC = rowBase + x * 4;
                        int iL = rowBase + (x - 2) * 4;
                        int iR = rowBase + (x + 2) * 4;

                        double gC = (pixels[iC] + pixels[iC + 1] + pixels[iC + 2]) / 3.0;
                        double gL = (pixels[iL] + pixels[iL + 1] + pixels[iL + 2]) / 3.0;
                        double gR = (pixels[iR] + pixels[iR + 1] + pixels[iR + 2]) / 3.0;

                        sampled++;
                        sumC += gC;
                        sumSqC += gC * gC;
                        sumL += gL;
                        sumSqL += gL * gL;
                        sumR += gR;
                        sumSqR += gR * gR;

                        if (Math.Abs(gC - gL) >= 3.5 && Math.Abs(gC - gR) >= 3.5) sepHits++;
                        if (Math.Abs(gL - gR) >= 4.5) stepHits++;
                    }

                    if (sampled == 0) continue;
                    double meanC = sumC / sampled;
                    double stdC = Math.Sqrt(Math.Max(0, sumSqC / sampled - meanC * meanC));
                    if (stdC > 22.0) continue;

                    double meanL = sumL / sampled;
                    double stdL = Math.Sqrt(Math.Max(0, sumSqL / sampled - meanL * meanL));
                    double meanR = sumR / sampled;
                    double stdR = Math.Sqrt(Math.Max(0, sumSqR / sampled - meanR * meanR));

                    double sepRatio = sepHits / (double)sampled;
                    double stepRatio = (stdL <= 22.0 && stdR <= 22.0) ? stepHits / (double)sampled : 0;
                    double sc = Math.Max(sepRatio, stepRatio * 0.96);
                    if (sc >= minScore && sc > bestScore)
                    {
                        bestScore = sc;
                        bestX = x;
                    }
                }

                return (bestX, bestScore);
            }

            (int X, double Score) expRailHit = (-1, 0);
            (int X, double Score) colRailHit = (-1, 0);
            if (stripPixels is not null && bmpW >= 80 && bmpH >= 48)
            {
                expRailHit = FindVerticalBoundaryInRange(
                    stripPixels,
                    bmpW,
                    bmpH,
                    (int)Math.Round(w * 0.085),
                    (int)Math.Round(w * 0.170),
                    minScore: 0.65);

                if (!ocrSawExpanded)
                {
                    colRailHit = FindVerticalBoundaryInRange(
                        stripPixels,
                        bmpW,
                        bmpH,
                        (int)Math.Round(w * 0.035),
                        (int)Math.Round(w * 0.080),
                        minScore: 0.65);
                }
            }

            bool isExpanded = ocrSawExpanded || expRailHit.X > 0;

            double railRightFrac;
            if (isExpanded)
            {
                railRightFrac = expRailHit.X > 0
                    ? Math.Clamp((double)expRailHit.X / w, 0.095, 0.165)
                    : 0.125;
            }
            else
            {
                railRightFrac = colRailHit.X > 0
                    ? Math.Clamp((double)colRailHit.X / w, 0.038, 0.075)
                    : 0.05;
            }

            int railRightX = (int)Math.Round(w * railRightFrac);

            double listDividerFrac;
            if (stripPixels is not null && bmpW >= 160 && bmpH >= 48)
            {
                int divStart = railRightX + (int)Math.Round(140 * s);
                int divEnd = (int)Math.Round(w * (isExpanded ? 0.48 : 0.42));
                var divHit = FindVerticalBoundaryInRange(stripPixels, bmpW, bmpH, divStart, divEnd, minScore: 0.55);
                if (divHit.X > 0)
                {
                    listDividerFrac = isExpanded
                        ? Math.Clamp((double)divHit.X / w, 0.28, 0.46)
                        : Math.Clamp((double)divHit.X / w, 0.22, 0.40);
                }
                else
                {
                    listDividerFrac = isExpanded
                        ? Math.Clamp(railRightFrac + 0.215, 0.30, 0.42)
                        : Math.Clamp(railRightFrac + 0.225, 0.24, 0.36);
                }
            }
            else
            {
                listDividerFrac = isExpanded
                    ? Math.Clamp(railRightFrac + 0.215, 0.30, 0.42)
                    : Math.Clamp(railRightFrac + 0.225, 0.24, 0.36);
            }

            int listDividerX = (int)Math.Round(w * listDividerFrac);

            PointInt32? expandToggleFallbackPoint = null;
            if (!isExpanded)
            {
                int fbX = visRect.Left + Math.Clamp((int)Math.Round(24 * s), 12, Math.Max(16, railRightX - 6));
                int fbY = visRect.Bottom - Math.Clamp((int)Math.Round(26 * s), 14, Math.Max(14, (int)Math.Round(h * 0.05)));
                expandToggleFallbackPoint = new PointInt32(fbX, fbY);
            }

            return new WeComLeftRailGeometry(
                IsExpanded: isExpanded,
                RailRightX: railRightX,
                ListDividerX: listDividerX,
                RailRightFrac: railRightFrac,
                ListDividerFrac: listDividerFrac,
                UnreadButtonRect: unreadBtn,
                SingleChatButtonRect: singleChatBtn,
                GroupChatButtonRect: groupChatBtn,
                ExpandToggleFallbackPoint: expandToggleFallbackPoint);
        }

        internal static (Win32WindowHelper.RECT ListRect, int SearchBottomY) ComputeWeComSessionListBounds(
            Win32WindowHelper.RECT visRect,
            WeComLeftRailGeometry rail,
            double scale)
        {
            double s = double.IsFinite(scale) && scale > 0.4 ? scale : 1.0;
            int minTopOff = (int)Math.Round(48 * s);
            int maxTopOff = Math.Max(minTopOff, (int)Math.Round(96 * s));
            int searchBottomY = visRect.Top + Math.Clamp((int)Math.Round(visRect.Height * 0.085), minTopOff, maxTopOff);

            int left = visRect.Left + rail.RailRightX + 4;
            int right = visRect.Left + Math.Max(rail.RailRightX + 44, rail.ListDividerX - 4);
            if (visRect.Right > left + 40 && right > visRect.Right - 4)
            {
                right = visRect.Right - 4;
            }
            int top = searchBottomY;
            int bottom = Math.Max(top + 48, visRect.Bottom - 4);

            return (
                new Win32WindowHelper.RECT
                {
                    Left = left,
                    Top = top,
                    Right = Math.Max(left + 40, right),
                    Bottom = bottom
                },
                searchBottomY);
        }

        internal static List<WeComUnreadSessionCandidate> ExtractWeComUnreadSessionCandidates(
            OcrRecognitionResult? listOcr,
            Win32WindowHelper.RECT listCropRect,
            string? targetDisplayName,
            IReadOnlyList<string>? alternateDisplayNames = null,
            string? expectedPreview = null)
        {
            var results = new List<WeComUnreadSessionCandidate>();
            if (listOcr is null || listOcr.Lines.Count == 0 || listCropRect.Width <= 0 || listCropRect.Height <= 0)
            {
                return results;
            }

            static bool HasReadableLetterOrDigit(string s)
            {
                foreach (var rune in s.EnumerateRunes())
                {
                    if (System.Text.Rune.IsLetterOrDigit(rune)) return true;
                }
                return false;
            }

            var targetTitles = new List<string>(4);
            var targetSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddTargetTitle(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                string t = raw.Trim();
                if (OcrTextMatcher.IsUnsearchableRawWeChatId(t)) return;
                if (targetSeen.Add(t)) targetTitles.Add(t);
            }
            AddTargetTitle(targetDisplayName);
            if (alternateDisplayNames is not null)
            {
                foreach (string alt in alternateDisplayNames) AddTargetTitle(alt);
            }

            string cleanedExpectedPreview = OcrTextMatcher.StripSessionPreviewPrefix(expectedPreview);
            string expectedPreviewCore = OcrTextMatcher.ExtractTitleCore(cleanedExpectedPreview);
            bool hasUsablePreview =
                expectedPreviewCore.Length >= 4 &&
                HasReadableLetterOrDigit(expectedPreviewCore) &&
                !GenericMediaPreviewCores.Contains(expectedPreviewCore);

            int imgW = Math.Max(1, listOcr.ImageWidth);
            var filteredLines = listOcr.Lines
                .Where(l => l is not null && !string.IsNullOrWhiteSpace(l.Text))
                .OrderBy(l => l.Bounds.Y)
                .ThenBy(l => l.Bounds.X)
                .Where(l =>
                {
                    string raw = l.Text.Trim();
                    if (OcrTextMatcher.IsPureUnreadBadgeToken(raw) &&
                        l.Bounds.X <= imgW * 0.28 &&
                        l.Bounds.Width <= imgW * 0.22)
                    {
                        return false;
                    }
                    if (OcrTextMatcher.IsSessionTimestamp(raw))
                    {
                        return false;
                    }
                    return true;
                })
                .ToList();

            if (filteredLines.Count == 0)
            {
                return results;
            }

            var mergedLines = OcrTextMatcher.MergeSameRowFragments(filteredLines)
                .Select(m => (Text: OcrTextMatcher.StripTrailingSessionTimestamp(m.Text), m.Bounds))
                .Where(m => !string.IsNullOrWhiteSpace(m.Text))
                .ToList();

            if (mergedLines.Count == 0)
            {
                return results;
            }

            // Group vertically into session rows (upper title band + optional lower preview band)
            var rowGroups = new List<( (string Text, PixelRect Bounds) Title, (string Text, PixelRect Bounds)? Preview )>();
            for (int i = 0; i < mergedLines.Count; i++)
            {
                var cur = mergedLines[i];
                if (rowGroups.Count > 0 && rowGroups[^1].Preview is null)
                {
                    var prevTitle = rowGroups[^1].Title;
                    double refH = Math.Max(12.0, Math.Max(prevTitle.Bounds.Height, cur.Bounds.Height));
                    double gapY = cur.Bounds.Y - (prevTitle.Bounds.Y + prevTitle.Bounds.Height);
                    double topDelta = cur.Bounds.Y - prevTitle.Bounds.Y;
                    if (gapY <= Math.Max(18.0, refH * 1.25) && topDelta <= refH * 2.6)
                    {
                        rowGroups[^1] = (prevTitle, cur);
                        continue;
                    }
                }
                rowGroups.Add((cur, null));
            }

            double sxRatio = listOcr.ImageWidth > 0 ? (double)listCropRect.Width / listOcr.ImageWidth : 1.0;
            double syRatio = listOcr.ImageHeight > 0 ? (double)listCropRect.Height / listOcr.ImageHeight : 1.0;

            foreach (var (titleItem, previewItem) in rowGroups)
            {
                string title = titleItem.Text.Trim();
                if (string.IsNullOrWhiteSpace(title)) continue;

                string titleCore = OcrTextMatcher.ExtractTitleCore(title);
                if (OcrTextMatcher.IsBlockedWeComNonChatTitle(title) ||
                    (!string.IsNullOrEmpty(titleCore) &&
                     (BlockedNonChatSessionCores.Contains(titleCore) ||
                      BlockedNonChatPrefixes.Any(p => titleCore.StartsWith(p, StringComparison.OrdinalIgnoreCase)))))
                {
                    continue;
                }

                string previewText = previewItem?.Text.Trim() ?? string.Empty;
                string previewClean = OcrTextMatcher.StripSessionPreviewPrefix(previewText);
                string rowSig = $"{titleCore}|{OcrTextMatcher.ExtractTitleCore(previewClean)}";

                double minX = titleItem.Bounds.X;
                double minY = titleItem.Bounds.Y;
                double maxR = titleItem.Bounds.X + titleItem.Bounds.Width;
                double maxB = titleItem.Bounds.Y + titleItem.Bounds.Height;
                if (previewItem is { } pItem)
                {
                    minX = Math.Min(minX, pItem.Bounds.X);
                    maxR = Math.Max(maxR, pItem.Bounds.X + pItem.Bounds.Width);
                    maxB = Math.Max(maxB, pItem.Bounds.Y + pItem.Bounds.Height);
                }

                int scrLeft = listCropRect.Left + (int)Math.Round(minX * sxRatio);
                int scrTop = listCropRect.Top + (int)Math.Round(minY * syRatio);
                int scrW = Math.Max(40, (int)Math.Round((maxR - minX) * sxRatio));
                int scrH = Math.Max(24, (int)Math.Round((maxB - minY) * syRatio));

                int clickX = listCropRect.Left + Math.Clamp(
                    (int)Math.Round(listCropRect.Width * 0.55),
                    24,
                    Math.Max(24, listCropRect.Width - 16));
                int clickY = Math.Clamp(
                    scrTop + scrH / 2,
                    listCropRect.Top + 8,
                    Math.Max(listCropRect.Top + 8, listCropRect.Bottom - 8));

                bool isMatch = false;
                if (targetTitles.Count > 0)
                {
                    foreach (string target in targetTitles)
                    {
                        double sim = OcrTextMatcher.ComputeStrictChatTitleSimilarity(target, title);
                        if (sim >= 0.72)
                        {
                            isMatch = true;
                            break;
                        }

                        string tCore = OcrTextMatcher.ExtractTitleCore(target);
                        if (tCore.Length >= 4 &&
                            titleCore.Length >= 3 &&
                            titleCore.Length < tCore.Length &&
                            tCore.StartsWith(titleCore, StringComparison.Ordinal) &&
                            (double)titleCore.Length / tCore.Length >= 0.55)
                        {
                            isMatch = true;
                            break;
                        }
                    }
                }

                if (!isMatch && hasUsablePreview && !string.IsNullOrWhiteSpace(previewClean))
                {
                    string pCore = OcrTextMatcher.ExtractTitleCore(previewClean);
                    if (pCore.Length >= 2 && pCore.Contains(expectedPreviewCore, StringComparison.Ordinal))
                    {
                        isMatch = true;
                    }
                    else if (pCore.Length >= 4 &&
                             expectedPreviewCore.StartsWith(pCore, StringComparison.Ordinal) &&
                             (double)pCore.Length / expectedPreviewCore.Length >= 0.45)
                    {
                        isMatch = true;
                    }
                }

                results.Add(new WeComUnreadSessionCandidate(
                    Title: title,
                    RowSignature: rowSig,
                    ClickX: clickX,
                    ClickY: clickY,
                    RowRect: new RectInt32(scrLeft, scrTop, scrW, scrH),
                    IsTargetMatch: isMatch));
            }

            if (results.Count > 1)
            {
                results = results.OrderByDescending(static r => r.IsTargetMatch).ToList();
            }

            return results;
        }

        // =========================================================================
        // Real Group @Mention Input (Type '@' + name -> wait popup -> Enter)
        // =========================================================================

        internal sealed record AtPopupEvaluation(
            bool PopupVisible,
            int SelectedRowIndex,
            string? MatchedCandidateText,
            int CandidateCount);

        internal static List<GroupAtMentionTarget> BuildAtMentionSpecsFromNames(IReadOnlyList<string>? atDisplayNames)
        {
            var specs = new List<GroupAtMentionTarget>();
            if (atDisplayNames is null || atDisplayNames.Count == 0) return specs;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in atDisplayNames)
            {
                string trimmed = (raw ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(trimmed)) continue;
                string publicLabel = trimmed.Equals("notify@all", StringComparison.OrdinalIgnoreCase)
                    ? "所有人"
                    : trimmed.TrimStart('@', '＠').Trim();
                if (string.IsNullOrWhiteSpace(publicLabel) || !seen.Add(publicLabel)) continue;

                var tokens = OcrTextMatcher.BuildAtPopupSearchTokens(trimmed);
                specs.Add(new GroupAtMentionTarget(publicLabel, tokens));
            }
            return specs;
        }

        internal static Win32WindowHelper.RECT ComputeAtPopupWatchRect(
            Win32WindowHelper.RECT visRect,
            int inputY,
            double scale,
            bool isStandalone)
        {
            double s = double.IsFinite(scale) && scale > 0.4 ? scale : 1.0;
            int left = isStandalone
                ? visRect.Left + 6
                : visRect.Left + Math.Clamp(
                    (int)Math.Round(visRect.Width * 0.22),
                    (int)Math.Round(52 * s),
                    Math.Max((int)Math.Round(52 * s), visRect.Width / 2));
            int widthBudget = isStandalone
                ? Math.Max((int)Math.Round(360 * s), (int)Math.Round(visRect.Width * 0.88))
                : Math.Max((int)Math.Round(520 * s), (int)Math.Round(visRect.Width * 0.62));
            int right = Math.Min(visRect.Right - 6, left + widthBudget);

            int top = Math.Max(visRect.Top + (int)Math.Round(52 * s), inputY - (int)Math.Round(320 * s));
            int bottom = Math.Clamp(inputY + (int)Math.Round(18 * s), top + 48, Math.Max(top + 48, visRect.Bottom - 14));
            return new Win32WindowHelper.RECT
            {
                Left = left,
                Top = top,
                Right = Math.Max(left + 80, right),
                Bottom = Math.Max(top + 48, bottom)
            };
        }

        private static bool IsAtPopupIgnoredLine(string text)
        {
            string t = text.Trim();
            if (string.IsNullOrEmpty(t)) return true;
            // Ignore composer toolbar / button labels that sit at the same vertical band as WeCom's @ popup
            if (t.Equals("快速会议", StringComparison.Ordinal) ||
                t.Equals("发送", StringComparison.Ordinal) ||
                t.Equals("发送(S)", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("发送（S）", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("Send", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            // Ignore empty-search notices so Enter is never pressed on a "no match" banner
            if (t.Contains("无搜索结果", StringComparison.Ordinal) ||
                t.Contains("无匹配", StringComparison.Ordinal) ||
                t.Contains("未找到", StringComparison.Ordinal) ||
                t.Contains("没有找到", StringComparison.Ordinal) ||
                t.Contains("没有相关", StringComparison.Ordinal))
            {
                return true;
            }
            return false;
        }

        internal static AtPopupEvaluation EvaluateAtPopupCandidates(
            OcrRecognitionResult? popupOcr,
            string publicLabel,
            string typedToken,
            IReadOnlyList<string>? alternateMatchNames,
            bool hasSeparatePopupHwnd,
            int diffWidth,
            int diffHeight,
            int diffPixels,
            double scale)
        {
            double s = double.IsFinite(scale) && scale > 0.4 ? scale : 1.0;
            var candidateLines = new List<OcrLineResult>();
            bool sawAtTypedLine = false;
            bool sawEmptyNotice = false;

            if (popupOcr is not null && popupOcr.Lines.Count > 0)
            {
                var ordered = popupOcr.Lines
                    .Where(l => l is not null && !string.IsNullOrWhiteSpace(l.Text))
                    .OrderBy(l => l.Bounds.Y)
                    .ThenBy(l => l.Bounds.X)
                    .ToList();

                double atTypedLineY = double.MaxValue;
                if (!hasSeparatePopupHwnd)
                {
                    foreach (var l in ordered)
                    {
                        string t = l.Text.Trim();
                        if (t.StartsWith('@') || t.StartsWith('＠'))
                        {
                            sawAtTypedLine = true;
                            atTypedLineY = Math.Min(atTypedLineY, l.Bounds.Y);
                        }
                    }
                }

                foreach (var l in ordered)
                {
                    string t = l.Text.Trim();
                    if (string.IsNullOrEmpty(t)) continue;
                    if (t.StartsWith('@') || t.StartsWith('＠'))
                    {
                        sawAtTypedLine = true;
                        continue;
                    }
                    if (IsAtPopupIgnoredLine(t))
                    {
                        if (t.Contains("无搜索结果", StringComparison.Ordinal) ||
                            t.Contains("无匹配", StringComparison.Ordinal) ||
                            t.Contains("未找到", StringComparison.Ordinal) ||
                            t.Contains("没有找到", StringComparison.Ordinal) ||
                            t.Contains("没有相关", StringComparison.Ordinal))
                        {
                            sawEmptyNotice = true;
                        }
                        continue;
                    }
                    // For in-window captures, ignore any stray text at or below the typed "@xxx" input line
                    if (!hasSeparatePopupHwnd && atTypedLineY < double.MaxValue && l.Bounds.Y >= atTypedLineY - 6 * s)
                    {
                        continue;
                    }
                    candidateLines.Add(l);
                }
            }

            if (sawEmptyNotice && candidateLines.Count == 0)
            {
                return new AtPopupEvaluation(
                    PopupVisible: false,
                    SelectedRowIndex: 0,
                    MatchedCandidateText: null,
                    CandidateCount: 0);
            }

            // Build match targets (public label + typed token + alternate names such as local Remark)
            var matchTargets = new List<string>(4);
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddMatchTarget(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                string clean = raw.Trim().TrimStart('@', '＠').Trim();
                if (!string.IsNullOrWhiteSpace(clean) && seenTargets.Add(clean))
                {
                    matchTargets.Add(clean);
                }
            }
            AddMatchTarget(publicLabel);
            AddMatchTarget(typedToken);
            if (alternateMatchNames is not null)
            {
                foreach (string alt in alternateMatchNames) AddMatchTarget(alt);
            }

            int bestRowIdx = 0;
            string? bestText = candidateLines.Count > 0 ? candidateLines[0].Text.Trim() : null;
            if (candidateLines.Count >= 2 && matchTargets.Count > 0)
            {
                double ScoreCandidate(string candText)
                {
                    double maxScore = 0;
                    string candNorm = OcrTextMatcher.NormalizeChatTitle(candText);
                    foreach (string tgt in matchTargets)
                    {
                        double strict = OcrTextMatcher.ComputeStrictChatTitleSimilarity(tgt, candText);
                        double fuzzy = OcrTextMatcher.ComputeFuzzyTokenSimilarity(
                            OcrTextMatcher.NormalizeChatTitle(tgt),
                            candNorm) * 0.90;
                        double sc = Math.Max(strict, fuzzy);
                        if (sc > maxScore) maxScore = sc;
                    }
                    return maxScore;
                }

                double row0Score = ScoreCandidate(candidateLines[0].Text.Trim());
                double bestScore = row0Score;
                int limit = Math.Min(candidateLines.Count, 6);
                for (int i = 1; i < limit; i++)
                {
                    double sc = ScoreCandidate(candidateLines[i].Text.Trim());
                    if (sc >= 0.72 && sc >= row0Score + 0.18 && sc > bestScore)
                    {
                        bestScore = sc;
                        bestRowIdx = i;
                        bestText = candidateLines[i].Text.Trim();
                    }
                }
            }

            if (hasSeparatePopupHwnd)
            {
                return new AtPopupEvaluation(
                    PopupVisible: true,
                    SelectedRowIndex: bestRowIdx,
                    MatchedCandidateText: bestText,
                    CandidateCount: candidateLines.Count);
            }

            // Calibrated for both WeChat 4.x (avatar rows ~38px) and WeCom 5.x (slim text rows ~28-34px)
            bool bigVisualPopup =
                diffHeight >= (int)Math.Round(28 * s) &&
                diffWidth >= (int)Math.Round(68 * s) &&
                diffPixels >= 180;

            if (candidateLines.Count > 0 && (diffPixels >= 85 || diffHeight >= (int)Math.Round(20 * s)))
            {
                return new AtPopupEvaluation(
                    PopupVisible: true,
                    SelectedRowIndex: bestRowIdx,
                    MatchedCandidateText: bestText,
                    CandidateCount: candidateLines.Count);
            }

            if (bigVisualPopup && !(sawAtTypedLine && candidateLines.Count == 0 && diffHeight < (int)Math.Round(48 * s)))
            {
                return new AtPopupEvaluation(
                    PopupVisible: true,
                    SelectedRowIndex: 0,
                    MatchedCandidateText: bestText,
                    CandidateCount: candidateLines.Count);
            }

            return new AtPopupEvaluation(
                PopupVisible: false,
                SelectedRowIndex: 0,
                MatchedCandidateText: null,
                CandidateCount: 0);
        }

        /// <summary>
        /// Enters real group @mentions into WeChat 4.x / WeCom 5.x:
        /// types '@' + target member name -> waits for the floating @-candidate popup to appear ->
        /// optionally moves selection down if OCR sees a strictly better lower candidate -> presses Enter
        /// to lock in the real @mention chip. Never presses Enter if no popup appeared (prevents premature send).
        /// </summary>
        internal static async Task<int> TypeRealAtMentionsAsync(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            int inputY,
            double scale,
            bool isStandalone,
            IReadOnlyList<GroupAtMentionTarget> specs,
            int slowPad,
            string logTag,
            CancellationToken ct)
        {
            if (specs is null || specs.Count == 0) return 0;

            _ = Win32WindowHelper.GetWindowThreadProcessId(hwnd, out uint rawPid);
            int ownerPid = unchecked((int)rawPid);
            int confirmedCount = 0;

            foreach (var spec in specs)
            {
                if (ct.IsCancellationRequested || Win32WindowHelper.IsEscapePressed()) break;
                bool ok = await TypeSingleRealAtMentionAsync(
                    hwnd, ownerPid, visRect, inputY, scale, isStandalone, spec, slowPad, logTag, ct);
                if (ok) confirmedCount++;
            }

            return confirmedCount;
        }

        private static async Task<bool> TypeSingleRealAtMentionAsync(
            nint hwnd,
            int ownerPid,
            Win32WindowHelper.RECT visRect,
            int inputY,
            double scale,
            bool isStandalone,
            GroupAtMentionTarget spec,
            int slowPad,
            string logTag,
            CancellationToken ct)
        {
            double s = double.IsFinite(scale) && scale > 0.4 ? scale : 1.0;
            string publicLabel = (spec.PublicLabel ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(publicLabel)) return false;

            IReadOnlyList<string> tokens = spec.SearchTokens is { Count: > 0 }
                ? spec.SearchTokens
                : (string[])[publicLabel];

            var watchRect = ComputeAtPopupWatchRect(visRect, inputY, s, isStandalone);
            var beforeHwnds = ownerPid > 0
                ? Win32WindowHelper.EnumVisibleTopLevelWindowsForPid(ownerPid, hwnd).Select(w => w.Hwnd).ToHashSet()
                : [];
            byte[]? beforeAtBgra = Win32WindowHelper.CaptureScreenRectBgra(
                watchRect.Left, watchRect.Top, watchRect.Width, watchRect.Height);

            static bool IsValidAtPopupWindow(Win32WindowHelper.TopLevelWindowRect w, HashSet<nint> preHwnds, double sc) =>
                !preHwnds.Contains(w.Hwnd) &&
                !string.Equals(w.ClassName, "WeixinOrcOcrHudOverlayClass", StringComparison.Ordinal) &&
                !string.Equals(w.ClassName, "WeixinOrcClickOverlayClass", StringComparison.Ordinal) &&
                !w.Title.Contains("聊天记录", StringComparison.Ordinal) &&
                w.Rect.Width >= 72 &&
                w.Rect.Height >= 26 &&
                w.Rect.Width <= Math.Max(460, (int)Math.Round(560 * sc)) &&
                w.Rect.Height <= Math.Max(380, (int)Math.Round(480 * sc));

            static async Task SendBackspacesAsync(int count, CancellationToken token)
            {
                for (int i = 0; i < count; i++)
                {
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_BACK);
                    if (i + 1 < count)
                    {
                        await Task.Delay(12, token);
                    }
                }
            }

            for (int tokenIdx = 0; tokenIdx < tokens.Count; tokenIdx++)
            {
                string token = (tokens[tokenIdx] ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(token)) continue;

                // 1. Type '@' first and give Qt6/WeCom a brief moment to open the @ candidate popup
                Win32WindowHelper.SendUnicodeText("@");
                await DelayJitteredAsync(85 + slowPad / 3, 125 + slowPad / 2, ct);

                // 2. Type the member filter name right after '@'
                Win32WindowHelper.SendUnicodeText(token);
                await DelayJitteredAsync(145 + slowPad / 2, 205 + slowPad, ct);

                // 3. Verify that the floating @ candidate popup is ACTUALLY displayed before pressing Enter
                Win32WindowHelper.TopLevelWindowRect? popupWin = null;
                AtPopupEvaluation eval = new(false, 0, null, 0);
                for (int probe = 0; probe < 2; probe++)
                {
                    if (ct.IsCancellationRequested || Win32WindowHelper.IsEscapePressed()) return false;

                    popupWin = ownerPid > 0
                        ? Win32WindowHelper.EnumVisibleTopLevelWindowsForPid(ownerPid, hwnd)
                            .FirstOrDefault(w => IsValidAtPopupWindow(w, beforeHwnds, s))
                        : null;

                    int diffW = 0, diffH = 0, diffPx = 0;
                    Win32WindowHelper.RECT ocrRect = popupWin is not null
                        ? GetEffectiveWindowRect(popupWin.Hwnd, popupWin.Rect, preferVisibleBounds: true, minWidth: 64, minHeight: 24)
                        : watchRect;

                    if (popupWin is null && beforeAtBgra is not null)
                    {
                        byte[]? curBgra = Win32WindowHelper.CaptureScreenRectBgra(
                            watchRect.Left, watchRect.Top, watchRect.Width, watchRect.Height);
                        if (curBgra is not null)
                        {
                            diffPx = CountDifferingPixels(beforeAtBgra, curBgra, threshold: 24, stopAt: 600, pixelStep: 2);
                            if (diffPx >= 100 &&
                                TryComputeVisualDiffBounds(
                                    beforeAtBgra, curBgra, watchRect.Width, watchRect.Height,
                                    out int dL, out int dT, out int dR, out int dB))
                            {
                                diffW = dR - dL + 1;
                                diffH = dB - dT + 1;
                                ocrRect = new Win32WindowHelper.RECT
                                {
                                    Left = Math.Max(watchRect.Left, watchRect.Left + dL - 6),
                                    Top = Math.Max(watchRect.Top, watchRect.Top + dT - 6),
                                    Right = Math.Min(watchRect.Right, watchRect.Left + dR + 7),
                                    Bottom = Math.Min(watchRect.Bottom, watchRect.Top + dB + 7)
                                };
                            }
                        }
                    }

                    OcrRecognitionResult? popupOcr = null;
                    bool shouldRunOcr = AppServices.Ocr.RapidEngine.IsAvailable &&
                        (popupWin is not null || (diffPx >= 90 && diffH >= (int)Math.Round(18 * s))) &&
                        ocrRect.Width >= 40 && ocrRect.Height >= 18;
                    if (shouldRunOcr)
                    {
                        using var popBmp = await Task.Run(
                            () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(
                                ocrRect.Left, ocrRect.Top, ocrRect.Width, ocrRect.Height),
                            ct);
                        if (popBmp is not null)
                        {
                            popupOcr = await AppServices.Ocr.RapidEngine.RecognizeAsync(popBmp, ct);
                        }
                    }

                    eval = EvaluateAtPopupCandidates(
                        popupOcr,
                        publicLabel,
                        token,
                        spec.AlternateMatchNames,
                        hasSeparatePopupHwnd: popupWin is not null,
                        diffWidth: diffW,
                        diffHeight: diffH,
                        diffPixels: diffPx,
                        scale: s);

                    if (eval.PopupVisible) break;
                    if (probe == 0)
                    {
                        await DelayJitteredAsync(65, 105, ct);
                    }
                }

                if (eval.PopupVisible)
                {
                    if (eval.SelectedRowIndex > 0)
                    {
                        for (int step = 0; step < eval.SelectedRowIndex; step++)
                        {
                            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_DOWN);
                            await DelayJitteredAsync(35, 55, ct);
                        }
                    }

                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                    await DelayJitteredAsync(85 + slowPad / 3, 130 + slowPad / 2, ct);

                    if (popupWin is not null && Win32WindowHelper.IsWindow(popupWin.Hwnd) && Win32WindowHelper.IsWindowVisible(popupWin.Hwnd))
                    {
                        await DelayJitteredAsync(50, 80, ct);
                    }

                    AppServices.Logs.Info(logTag,
                        $"群内 @「{publicLabel}」候选弹窗已显示（关键词=「{token}」，方式={(popupWin is not null ? "独立弹窗" : "窗内浮层")}，命中行={eval.SelectedRowIndex}「{eval.MatchedCandidateText ?? token}」），已按回车确认真实 @。");
                    return true;
                }

                // Popup did not appear for this search token
                int tokenTextElements = Math.Max(1, new System.Globalization.StringInfo(token).LengthInTextElements);
                if (tokenIdx + 1 < tokens.Count)
                {
                    // Erase typed token + '@' so the next candidate re-triggers '@' fresh
                    await SendBackspacesAsync(tokenTextElements + 1, ct);
                    await DelayJitteredAsync(40, 70, ct);
                }
                else
                {
                    // Never press Enter when popup is absent (would prematurely send "@name" alone!).
                    // Ensure private remark fallback is replaced with safe publicLabel + space before body.
                    if (!string.Equals(token, publicLabel, StringComparison.OrdinalIgnoreCase))
                    {
                        await SendBackspacesAsync(tokenTextElements, ct);
                        await DelayJitteredAsync(25, 45, ct);
                        Win32WindowHelper.SendUnicodeText(publicLabel);
                    }
                    Win32WindowHelper.SendUnicodeText(" ");
                    await DelayJitteredAsync(35, 60, ct);
                    AppServices.Logs.Warn(logTag,
                        $"群内 @「{publicLabel}」未检测到候选弹窗（已尝试 {tokens.Count} 个关键词），已跳过回车防误发并保留纯文本前缀。");
                    return false;
                }
            }

            return false;
        }
    }
}
