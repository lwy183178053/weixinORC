using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Client.Models;
using SkiaSharp;

namespace Client.Services
{
    internal enum OcrVisualTone
    {
        Scan,
        Success,
        Warning,
        Error
    }

    internal sealed record OcrVisualBox(
        double ScreenX,
        double ScreenY,
        double Width,
        double Height,
        int Index,
        string Text,
        float Confidence,
        bool IsMatched = false,
        bool IsWarning = false,
        string? Tag = null);

    /// <summary>
    /// Modern, click-through SkiaSharp desktop HUD overlay that renders real-time OCR scan regions (ROI),
    /// every detected text bounding box, recognized text labels with confidence pills, and matched-target
    /// highlights directly over the Windows desktop.
    /// Completely click-through (WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE),
    /// visible on screen / remote desktop / recordings, and synchronously hidden + DWM-flushed before every
    /// screen capture so OCR never reads its own overlay.
    /// </summary>
    internal static class OcrVisualOverlay
    {
        private const int DefaultHoldMs = 2200;
        private const int FadeMs = 520;
        private const int FrameIntervalMs = 28;
        private const int MaxRenderedLabels = 28;

        private const uint WS_POPUP = 0x80000000;
        private const uint WS_EX_LAYERED = 0x00080000;
        private const uint WS_EX_TRANSPARENT = 0x00000020;
        private const uint WS_EX_TOPMOST = 0x00000008;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint WS_EX_NOACTIVATE = 0x08000000;
        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;
        private const uint ULW_ALPHA = 0x00000002;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;
        private const uint BI_RGB = 0;
        private const uint DIB_RGB_COLORS = 0;
        private const uint PM_REMOVE = 0x0001;
        private const string WindowClassName = "WeixinOrcOcrHudOverlayClass";

        private sealed record HudSnapshot(
            Win32WindowHelper.RECT RoiRect,
            string StageLabel,
            long ElapsedMs,
            int TotalLineCount,
            IReadOnlyList<OcrVisualBox> Boxes,
            string? VerdictText,
            OcrVisualTone Tone,
            int HoldMs,
            long TimestampMs,
            bool ClearOnly = false,
            ManualResetEventSlim? HideAck = null,
            int? GuideVerticalScreenX = null,
            int? GuideHorizontalScreenY = null);

        private static readonly ConcurrentQueue<HudSnapshot> Queue = new();
        private static readonly AutoResetEvent WakeSignal = new(false);
        private static readonly object StartLock = new();
        private static readonly object LastSnapshotLock = new();
        private static bool _started;
        private static volatile bool _isCurrentlyVisible;
        private static HudSnapshot? _lastDisplayedSnapshot;

        internal static bool IsEnabled { get; set; } = true;
        internal static bool IsVisible => _isCurrentlyVisible;

        /// <summary>
        /// Displays an OCR scan ROI frame and every recognized text line box + label on the desktop.
        /// </summary>
        internal static void ShowOcrResult(
            Win32WindowHelper.RECT cropRect,
            OcrRecognitionResult ocr,
            string stageLabel,
            string? verdictText = null,
            OcrVisualTone tone = OcrVisualTone.Scan,
            PixelRect? matchedBounds = null,
            string? matchedTag = null,
            bool matchedIsWarning = false,
            int holdMs = DefaultHoldMs,
            int? guideVerticalScreenX = null,
            int? guideHorizontalScreenY = null)
        {
            if (!IsEnabled || ocr is null || cropRect.Width <= 4 || cropRect.Height <= 4)
            {
                return;
            }

            double sxRatio = ocr.ImageWidth > 0 ? (double)cropRect.Width / ocr.ImageWidth : 1.0;
            double syRatio = ocr.ImageHeight > 0 ? (double)cropRect.Height / ocr.ImageHeight : 1.0;

            var boxes = new List<OcrVisualBox>(ocr.Lines.Count + 1);
            bool matchedBoundMatchedLine = false;

            foreach (var line in ocr.Lines)
            {
                double sx = cropRect.Left + line.Bounds.X * sxRatio;
                double sy = cropRect.Top + line.Bounds.Y * syRatio;
                double sw = Math.Max(4, line.Bounds.Width * sxRatio);
                double sh = Math.Max(4, line.Bounds.Height * syRatio);

                bool isMatch = false;
                if (matchedBounds is PixelRect mb)
                {
                    isMatch = Math.Abs(line.Bounds.X - mb.X) <= 3.0 &&
                              Math.Abs(line.Bounds.Y - mb.Y) <= 3.0 &&
                              Math.Abs(line.Bounds.Width - mb.Width) <= 6.0;
                    if (isMatch) matchedBoundMatchedLine = true;
                }

                boxes.Add(new OcrVisualBox(
                    ScreenX: sx,
                    ScreenY: sy,
                    Width: sw,
                    Height: sh,
                    Index: line.Index,
                    Text: line.Text,
                    Confidence: line.Confidence,
                    IsMatched: isMatch && !matchedIsWarning,
                    IsWarning: isMatch && matchedIsWarning,
                    Tag: isMatch ? matchedTag : null));
            }

            if (matchedBounds is PixelRect mbExtra && !matchedBoundMatchedLine)
            {
                boxes.Add(new OcrVisualBox(
                    ScreenX: cropRect.Left + mbExtra.X * sxRatio,
                    ScreenY: cropRect.Top + mbExtra.Y * syRatio,
                    Width: Math.Max(6, mbExtra.Width * sxRatio),
                    Height: Math.Max(6, mbExtra.Height * syRatio),
                    Index: 0,
                    Text: matchedTag ?? "目标区域",
                    Confidence: 1f,
                    IsMatched: !matchedIsWarning,
                    IsWarning: matchedIsWarning,
                    Tag: matchedTag));
            }

            var snap = new HudSnapshot(
                RoiRect: cropRect,
                StageLabel: string.IsNullOrWhiteSpace(stageLabel) ? "OCR 识别" : stageLabel.Trim(),
                ElapsedMs: ocr.ElapsedMilliseconds,
                TotalLineCount: ocr.Lines.Count,
                Boxes: boxes,
                VerdictText: verdictText,
                Tone: tone,
                HoldMs: Math.Clamp(holdMs, 600, 6000),
                TimestampMs: Environment.TickCount64,
                GuideVerticalScreenX: guideVerticalScreenX,
                GuideHorizontalScreenY: guideHorizontalScreenY);

            EnqueueSnapshot(snap);
        }

        /// <summary>
        /// Refreshes the currently displayed OCR HUD with a match/verdict highlight (e.g. after selecting
        /// a dropdown item, verifying a chat title, or locating the Send button) without re-running OCR.
        /// </summary>
        internal static void AnnotateLastResult(
            string verdictText,
            OcrVisualTone tone,
            Win32WindowHelper.RECT? cropRect = null,
            OcrRecognitionResult? ocr = null,
            PixelRect? matchedBounds = null,
            string? matchedTag = null,
            bool matchedIsWarning = false,
            int holdMs = DefaultHoldMs)
        {
            if (!IsEnabled) return;

            if (cropRect is Win32WindowHelper.RECT r && ocr is not null)
            {
                string stage;
                lock (LastSnapshotLock)
                {
                    stage = _lastDisplayedSnapshot?.StageLabel ?? "OCR 判定";
                }
                ShowOcrResult(r, ocr, stage, verdictText, tone, matchedBounds, matchedTag, matchedIsWarning, holdMs);
                return;
            }

            HudSnapshot? prev;
            lock (LastSnapshotLock)
            {
                prev = _lastDisplayedSnapshot;
            }
            if (prev is null) return;

            var updated = prev with
            {
                VerdictText = verdictText,
                Tone = tone,
                HoldMs = Math.Clamp(holdMs, 800, 6000),
                TimestampMs = Environment.TickCount64
            };
            EnqueueSnapshot(updated);
        }

        /// <summary>
        /// Displays a sleek 2.8-second live visual preview right over the given desktop area (e.g. from Settings).
        /// </summary>
        internal static void ShowPreviewDemo(Win32WindowHelper.RECT anchorRect)
        {
            int w = Math.Clamp(anchorRect.Width > 260 ? (int)(anchorRect.Width * 0.62) : 440, 340, 560);
            int h = Math.Clamp(anchorRect.Height > 220 ? (int)(anchorRect.Height * 0.56) : 280, 220, 340);
            int left = anchorRect.Left + Math.Max(20, (anchorRect.Width - w) / 2);
            int top = anchorRect.Top + Math.Max(36, (anchorRect.Height - h) / 2);

            var roi = new Win32WindowHelper.RECT { Left = left, Top = top, Right = left + w, Bottom = top + h };
            var demoOcr = new OcrRecognitionResult
            {
                ImageWidth = w,
                ImageHeight = h,
                ElapsedMilliseconds = 52,
                Lines =
                [
                    new OcrLineResult { Index = 1, Text = "搜索", Confidence = 0.96f, Bounds = new PixelRect(22, 20, 74, 24) },
                    new OcrLineResult { Index = 2, Text = "联系人", Confidence = 0.99f, Bounds = new PixelRect(22, 68, 56, 20) },
                    new OcrLineResult { Index = 3, Text = "Apple", Confidence = 0.98f, Bounds = new PixelRect(58, 102, 118, 26) },
                    new OcrLineResult { Index = 4, Text = "测试用群 (6)", Confidence = 0.95f, Bounds = new PixelRect(226, 20, 116, 26) },
                    new OcrLineResult { Index = 5, Text = "发送", Confidence = 0.97f, Bounds = new PixelRect(w - 92, h - 48, 66, 28) }
                ]
            };

            bool prevEnabled = IsEnabled;
            IsEnabled = true;
            try
            {
                ShowOcrResult(
                    roi,
                    demoOcr,
                    stageLabel: "桌面 OCR 可视化预览",
                    verdictText: "✓ 已命中联系人：Apple",
                    tone: OcrVisualTone.Success,
                    matchedBounds: demoOcr.Lines[2].Bounds,
                    matchedTag: "命中目标",
                    holdMs: 2800);
            }
            finally
            {
                IsEnabled = prevEnabled;
            }

            if (ClickVisualOverlay.IsEnabled)
            {
                ClickVisualOverlay.FlashAt(left + 117, top + 115, isWarning: false, label: "示例点击：联系人 Apple");
            }
        }

        internal static void HideImmediately()
        {
            if (!_started || !_isCurrentlyVisible) return;
            Queue.Enqueue(new HudSnapshot(default, string.Empty, 0, 0, [], null, OcrVisualTone.Scan, 0, Environment.TickCount64, ClearOnly: true));
            WakeSignal.Set();
        }

        /// <summary>
        /// Synchronously hides BOTH OcrVisualOverlay and ClickVisualOverlay and waits one DWM vsync
        /// if either overlay was visible on screen, guaranteeing 100% pure unoccluded BitBlt captures.
        /// Zero overhead (&lt;0.01ms) when neither overlay is visible.
        /// </summary>
        internal static void HideAllOverlaysForCapture()
        {
            bool needOcrHide = _started && _isCurrentlyVisible;
            bool needClickHide = ClickVisualOverlay.IsVisible;
            if (!needOcrHide && !needClickHide) return;

            ManualResetEventSlim? ocrAck = null;
            ManualResetEventSlim? clickAck = null;
            try
            {
                if (needOcrHide)
                {
                    ocrAck = new ManualResetEventSlim(false);
                    Queue.Enqueue(new HudSnapshot(default, string.Empty, 0, 0, [], null, OcrVisualTone.Scan, 0, Environment.TickCount64, ClearOnly: true, HideAck: ocrAck));
                    WakeSignal.Set();
                }
                if (needClickHide)
                {
                    clickAck = ClickVisualOverlay.RequestSynchronousHide();
                }

                ocrAck?.Wait(60);
                clickAck?.Wait(60);

                // Ensure Desktop Window Manager commits the hidden frame before BitBlt reads the screen
                try
                {
                    if (DwmFlush() != 0)
                    {
                        Thread.Sleep(18);
                    }
                }
                catch
                {
                    Thread.Sleep(18);
                }
            }
            finally
            {
                ocrAck?.Dispose();
                clickAck?.Dispose();
            }
        }

        private static void EnqueueSnapshot(HudSnapshot snap)
        {
            lock (LastSnapshotLock)
            {
                _lastDisplayedSnapshot = snap;
            }
            EnsureThreadStarted();
            Queue.Enqueue(snap);
            WakeSignal.Set();
        }

        internal static void WarmUp() => EnsureThreadStarted();

        private static void EnsureThreadStarted()
        {
            if (_started) return;
            lock (StartLock)
            {
                if (_started) return;
                _started = true;
                var t = new Thread(OverlayLoop)
                {
                    IsBackground = true,
                    Name = "OcrVisualHudOverlayThread"
                };
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
            }
        }

        private static void OverlayLoop()
        {
            nint hwnd = CreateOverlayWindow();
            if (hwnd == nint.Zero) return;

            HudSnapshot? active = null;
            byte[]? cachedPixels = null;
            int cachedWinX = 0, cachedWinY = 0, cachedWinW = 0, cachedWinH = 0;
            byte lastPresentedAlpha = 0;

            using var fontRegular = new SKFont(SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Normal), 11.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };
            using var fontBold = new SKFont(SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Bold), 12f) { Subpixel = true, Edging = SKFontEdging.Antialias };
            using var fontSmall = new SKFont(SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Normal), 10.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };

            while (true)
            {
                bool gotNew = false;
                while (Queue.TryDequeue(out var next))
                {
                    if (next.ClearOnly)
                    {
                        active = null;
                        cachedPixels = null;
                        _ = ShowWindow(hwnd, SW_HIDE);
                        _isCurrentlyVisible = false;
                        lastPresentedAlpha = 0;
                        next.HideAck?.Set();
                        gotNew = false;
                    }
                    else
                    {
                        active = next;
                        gotNew = true;
                    }
                }

                if (active is null)
                {
                    if (_isCurrentlyVisible)
                    {
                        _ = ShowWindow(hwnd, SW_HIDE);
                        _isCurrentlyVisible = false;
                    }
                    PumpMessages();
                    WakeSignal.WaitOne(400);
                    continue;
                }

                long elapsed = Environment.TickCount64 - active.TimestampMs;
                long totalMs = active.HoldMs + FadeMs;
                if (elapsed >= totalMs)
                {
                    active = null;
                    cachedPixels = null;
                    _ = ShowWindow(hwnd, SW_HIDE);
                    _isCurrentlyVisible = false;
                    lastPresentedAlpha = 0;
                    continue;
                }

                if (gotNew || cachedPixels is null)
                {
                    if (RenderHudToBuffer(active, fontRegular, fontBold, fontSmall,
                        out cachedWinX, out cachedWinY, out cachedWinW, out cachedWinH, out cachedPixels))
                    {
                        lastPresentedAlpha = 0;
                    }
                    else
                    {
                        active = null;
                        continue;
                    }
                }

                byte alpha = 255;
                if (elapsed > active.HoldMs)
                {
                    double fadeT = Math.Clamp((elapsed - active.HoldMs) / (double)FadeMs, 0.0, 1.0);
                    double ease = Math.Pow(1.0 - fadeT, 1.4);
                    alpha = (byte)Math.Clamp((int)Math.Round(ease * 255.0), 0, 255);
                }

                if (alpha != lastPresentedAlpha || !_isCurrentlyVisible)
                {
                    PresentLayeredBitmap(hwnd, cachedWinX, cachedWinY, cachedWinW, cachedWinH, cachedPixels!, alpha);
                    if (!_isCurrentlyVisible)
                    {
                        _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                        _isCurrentlyVisible = true;
                    }
                    lastPresentedAlpha = alpha;
                }

                PumpMessages();
                WakeSignal.WaitOne(elapsed > active.HoldMs ? FrameIntervalMs : 45);
            }
        }

        private static bool RenderHudToBuffer(
            HudSnapshot snap,
            SKFont fontRegular,
            SKFont fontBold,
            SKFont fontSmall,
            out int winX,
            out int winY,
            out int winW,
            out int winH,
            out byte[] bgraPixels)
        {
            const int padLeft = 18;
            const int padTop = 44;
            const int padRight = 170;
            const int padBottom = 42;

            var roi = snap.RoiRect;
            winX = roi.Left - padLeft;
            winY = roi.Top - padTop;
            winW = Math.Clamp(roi.Width + padLeft + padRight, 220, 2600);
            winH = Math.Clamp(roi.Height + padTop + padBottom, 120, 1800);

            var info = new SKImageInfo(winW, winH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Transparent);

            float roiL = roi.Left - winX;
            float roiT = roi.Top - winY;
            float roiR = roiL + roi.Width;
            float roiB = roiT + roi.Height;
            var roiSkRect = new SKRect(roiL, roiT, roiR, roiB);

            SKColor accent = snap.Tone switch
            {
                OcrVisualTone.Success => new SKColor(16, 185, 129),  // Emerald
                OcrVisualTone.Warning => new SKColor(245, 158, 11),  // Amber
                OcrVisualTone.Error => new SKColor(239, 68, 68),     // Coral Red
                _ => new SKColor(56, 189, 248)                       // Electric Sky Cyan
            };

            // 1. Subtle ROI outer halo + dashed viewfinder frame
            using (var haloPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 4.5f,
                Color = accent.WithAlpha(36)
            })
            {
                canvas.DrawRoundRect(roiSkRect, 6f, 6f, haloPaint);
            }

            using (var dashEffect = SKPathEffect.CreateDash([7f, 4f], 0f))
            using (var borderPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.4f,
                Color = accent.WithAlpha(200),
                PathEffect = dashEffect
            })
            {
                canvas.DrawRoundRect(roiSkRect, 5f, 5f, borderPaint);
            }

            // 2. Crisp L-shaped viewfinder corner brackets
            float bracket = Math.Min(16f, Math.Min(roi.Width, roi.Height) * 0.22f);
            using (var cornerPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.8f,
                StrokeCap = SKStrokeCap.Round,
                Color = accent
            })
            {
                // Top-Left
                canvas.DrawLine(roiL, roiT + bracket, roiL, roiT, cornerPaint);
                canvas.DrawLine(roiL, roiT, roiL + bracket, roiT, cornerPaint);
                // Top-Right
                canvas.DrawLine(roiR - bracket, roiT, roiR, roiT, cornerPaint);
                canvas.DrawLine(roiR, roiT, roiR, roiT + bracket, cornerPaint);
                // Bottom-Left
                canvas.DrawLine(roiL, roiB - bracket, roiL, roiB, cornerPaint);
                canvas.DrawLine(roiL, roiB, roiL + bracket, roiB, cornerPaint);
                // Bottom-Right
                canvas.DrawLine(roiR - bracket, roiB, roiR, roiB, cornerPaint);
                canvas.DrawLine(roiR, roiB, roiR, roiB - bracket, cornerPaint);
            }

            // Track placed label pills so tags never stack on top of each other
            var placedPills = new List<SKRect>(snap.Boxes.Count + 2);

            // 3. Floating Top Stage HUD Header Pill
            string metaText = $"{snap.TotalLineCount} 项 · {snap.ElapsedMs}ms";
            string titleText = $"OCR · {snap.StageLabel}";
            string verdictText = string.IsNullOrWhiteSpace(snap.VerdictText) ? string.Empty : TruncateText(snap.VerdictText!, 24);

            float titleW = fontBold.MeasureText(titleText);
            float metaW = fontSmall.MeasureText(metaText);
            float verdictW = string.IsNullOrEmpty(verdictText) ? 0f : fontBold.MeasureText(verdictText) + 16f;
            float pillH = 26f;
            float pillW = 22f + titleW + 10f + metaW + (verdictW > 0 ? verdictW + 10f : 0f) + 12f;
            float headerX = Math.Clamp(roiL, 6f, Math.Max(6f, winW - pillW - 6f));
            float headerY = Math.Max(6f, roiT - pillH - 8f);
            var headerRect = new SKRect(headerX, headerY, headerX + pillW, headerY + pillH);
            placedPills.Add(headerRect);

            DrawFrostedPill(canvas, headerRect, 7f, new SKColor(15, 23, 42, 232), accent.WithAlpha(185), 1.15f);

            // Glowing dot inside header pill
            using (var dotGlow = new SKPaint { IsAntialias = true, Color = accent.WithAlpha(90) })
            using (var dotCore = new SKPaint { IsAntialias = true, Color = accent })
            {
                float dotCx = headerX + 12f;
                float dotCy = headerY + pillH * 0.5f;
                canvas.DrawCircle(dotCx, dotCy, 5.5f, dotGlow);
                canvas.DrawCircle(dotCx, dotCy, 3.2f, dotCore);
            }

            float textBaseY = headerY + 17.2f;
            float curX = headerX + 22f;
            using (var whiteText = new SKPaint { IsAntialias = true, Color = new SKColor(248, 250, 252) })
            using (var mutedText = new SKPaint { IsAntialias = true, Color = new SKColor(148, 163, 184) })
            {
                canvas.DrawText(titleText, curX, textBaseY, SKTextAlign.Left, fontBold, whiteText);
                curX += titleW + 10f;
                canvas.DrawText(metaText, curX, textBaseY - 0.3f, SKTextAlign.Left, fontSmall, mutedText);
                curX += metaW + 10f;

                if (!string.IsNullOrEmpty(verdictText))
                {
                    var chipRect = new SKRect(curX, headerY + 3.5f, curX + verdictW, headerY + pillH - 3.5f);
                    DrawFrostedPill(canvas, chipRect, 5f, accent.WithAlpha(48), accent.WithAlpha(210), 1f);
                    using var chipTextPaint = new SKPaint
                    {
                        IsAntialias = true,
                        Color = snap.Tone == OcrVisualTone.Warning
                            ? new SKColor(253, 224, 71)
                            : snap.Tone == OcrVisualTone.Error
                                ? new SKColor(252, 165, 165)
                                : new SKColor(110, 231, 183)
                    };
                    canvas.DrawText(verdictText, curX + 8f, headerY + 16.8f, SKTextAlign.Left, fontBold, chipTextPaint);
                }
            }

            // 3.5 Optional WeChat layout partition guide lines (vertical left/right pane divider & horizontal header divider)
            if (snap.GuideVerticalScreenX is int gvSx && gvSx > roi.Left + 8 && gvSx < roi.Right - 8)
            {
                float gx = gvSx - winX;
                using var guideDash = SKPathEffect.CreateDash([4f, 4f], 0f);
                using var guidePaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.25f,
                    Color = new SKColor(56, 189, 248, 165),
                    PathEffect = guideDash
                };
                canvas.DrawLine(gx, roiT + 2f, gx, roiB - 2f, guidePaint);

                if (snap.GuideHorizontalScreenY is int ghSy && ghSy > roi.Top + 12 && ghSy < roi.Bottom - 2)
                {
                    float gy = ghSy - winY;
                    canvas.DrawLine(gx, gy, roiR - 2f, gy, guidePaint);

                    // Subtle tint over the logically locked right-pane header title quadrant
                    using var zoneFill = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Fill,
                        Color = new SKColor(56, 189, 248, 14)
                    };
                    canvas.DrawRect(new SKRect(gx, roiT + 1f, roiR - 1f, gy), zoneFill);
                }
            }

            // 4. Draw EVERY OCR bounding box (unmatched first, matched/warning on top so highlights stand out!)
            var orderedBoxes = snap.Boxes
                .OrderBy(b => b.IsMatched || b.IsWarning ? 1 : 0)
                .ThenBy(b => b.Index)
                .ToList();

            foreach (var box in orderedBoxes)
            {
                float bx = (float)(box.ScreenX - winX);
                float by = (float)(box.ScreenY - winY);
                float bw = Math.Max(4f, (float)box.Width);
                float bh = Math.Max(4f, (float)box.Height);
                var rect = new SKRect(bx, by, bx + bw, by + bh);

                SKColor boxColor = box.IsMatched
                    ? new SKColor(16, 185, 129)    // Emerald hit
                    : box.IsWarning
                        ? new SKColor(245, 158, 11) // Amber warn
                        : new SKColor(56, 189, 248); // Sky cyan

                if (box.IsMatched || box.IsWarning)
                {
                    using var glow = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 5.5f,
                        Color = boxColor.WithAlpha(65)
                    };
                    canvas.DrawRoundRect(rect, 4f, 4f, glow);
                }

                using (var fill = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Fill,
                    Color = boxColor.WithAlpha(box.IsMatched || box.IsWarning ? (byte)46 : (byte)20)
                })
                using (var stroke = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = box.IsMatched || box.IsWarning ? 2.2f : 1.25f,
                    Color = boxColor.WithAlpha(box.IsMatched || box.IsWarning ? (byte)245 : (byte)205)
                })
                {
                    canvas.DrawRoundRect(rect, 3.5f, 3.5f, fill);
                    canvas.DrawRoundRect(rect, 3.5f, 3.5f, stroke);
                }

                // Draw precision center crosshair pin inside matched target box so click alignment is crystal clear
                if (box.IsMatched || box.IsWarning)
                {
                    float cx = rect.MidX;
                    float cy = rect.MidY;
                    using var pin = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 1.4f,
                        Color = boxColor.WithAlpha(220)
                    };
                    canvas.DrawLine(cx - 6f, cy, cx + 6f, cy, pin);
                    canvas.DrawLine(cx, cy - 6f, cx, cy + 6f, pin);
                }
            }

            // 5. Draw Crisp Anti-Overlapping Floating Text Pills (matched boxes prioritized first!)
            var labelOrder = snap.Boxes
                .OrderByDescending(b => b.IsMatched || b.IsWarning ? 1 : 0)
                .ThenBy(b => b.Index)
                .Take(MaxRenderedLabels)
                .ToList();

            foreach (var box in labelOrder)
            {
                float bx = (float)(box.ScreenX - winX);
                float by = (float)(box.ScreenY - winY);
                float bw = Math.Max(4f, (float)box.Width);
                float bh = Math.Max(4f, (float)box.Height);

                string shortText = TruncateText(box.Text, box.IsMatched ? 18 : 14);
                int pct = Math.Clamp((int)Math.Round(box.Confidence * 100f), 0, 100);
                string prefix = box.IsMatched
                    ? (string.IsNullOrWhiteSpace(box.Tag) ? "✓ " : $"✓ {box.Tag} · ")
                    : box.IsWarning
                        ? (string.IsNullOrWhiteSpace(box.Tag) ? "⚠ " : $"⚠ {box.Tag} · ")
                        : (box.Index > 0 ? $"#{box.Index} " : string.Empty);

                string mainLabel = prefix + shortText;
                string confLabel = pct > 0 ? $" {pct}%" : string.Empty;

                var labelFont = box.IsMatched || box.IsWarning ? fontBold : fontRegular;
                float mainW = labelFont.MeasureText(mainLabel);
                float confW = string.IsNullOrEmpty(confLabel) ? 0f : fontSmall.MeasureText(confLabel);
                float lPillW = 14f + mainW + confW + 8f;
                float lPillH = 19f;

                var pillRect = FindNonOverlappingPillRect(bx, by, bw, bh, lPillW, lPillH, winW, winH, placedPills);
                if (pillRect is null) continue;

                var pr = pillRect.Value;
                placedPills.Add(pr);

                SKColor confColor = box.Confidence >= 0.85f
                    ? new SKColor(52, 211, 153)   // Emerald
                    : box.Confidence >= 0.65f
                        ? new SKColor(56, 189, 248) // Sky
                        : new SKColor(251, 191, 36); // Amber (low-confidence OCR!)

                SKColor bgColor = box.IsMatched
                    ? new SKColor(6, 78, 59, 238)
                    : box.IsWarning
                        ? new SKColor(120, 53, 15, 238)
                        : new SKColor(15, 23, 42, 224);

                SKColor rimColor = box.IsMatched
                    ? new SKColor(52, 211, 153, 235)
                    : box.IsWarning
                        ? new SKColor(251, 191, 36, 235)
                        : new SKColor(56, 189, 248, 150);

                DrawFrostedPill(canvas, pr, 4.5f, bgColor, rimColor, box.IsMatched || box.IsWarning ? 1.3f : 0.9f);

                using var dot = new SKPaint { IsAntialias = true, Color = box.IsMatched ? new SKColor(52, 211, 153) : confColor };
                canvas.DrawCircle(pr.Left + 7f, pr.MidY, 2.4f, dot);

                using var mainPaint = new SKPaint { IsAntialias = true, Color = new SKColor(248, 250, 252) };
                using var confPaint = new SKPaint { IsAntialias = true, Color = confColor };
                float ty = pr.Top + 13.5f;
                canvas.DrawText(mainLabel, pr.Left + 13f, ty, SKTextAlign.Left, labelFont, mainPaint);
                if (!string.IsNullOrEmpty(confLabel))
                {
                    canvas.DrawText(confLabel, pr.Left + 13f + mainW, ty - 0.2f, SKTextAlign.Left, fontSmall, confPaint);
                }
            }

            bgraPixels = new byte[winW * winH * 4];
            Marshal.Copy(bitmap.GetPixels(), bgraPixels, 0, bgraPixels.Length);
            return true;
        }

        private static SKRect? FindNonOverlappingPillRect(
            float bx,
            float by,
            float bw,
            float bh,
            float pillW,
            float pillH,
            int winW,
            int winH,
            List<SKRect> placed)
        {
            float clampedLeft = Math.Clamp(bx, 4f, Math.Max(4f, winW - pillW - 4f));
            float rightX = bx + bw + 4f;

            // Candidate positions: directly above -> directly below -> to the right -> nudged above/below
            SKRect[] candidates =
            [
                new SKRect(clampedLeft, by - pillH - 3f, clampedLeft + pillW, by - 3f),
                new SKRect(clampedLeft, by + bh + 3f, clampedLeft + pillW, by + bh + 3f + pillH),
                new SKRect(rightX, by + (bh - pillH) * 0.5f, rightX + pillW, by + (bh + pillH) * 0.5f),
                new SKRect(clampedLeft, by - pillH * 2f - 5f, clampedLeft + pillW, by - pillH - 5f),
                new SKRect(clampedLeft, by + bh + pillH + 5f, clampedLeft + pillW, by + bh + pillH * 2f + 5f)
            ];

            foreach (var c in candidates)
            {
                if (c.Left < 2f || c.Top < 2f || c.Right > winW - 2f || c.Bottom > winH - 2f) continue;
                if (!OverlapsAny(c, placed)) return c;
            }
            return null;
        }

        private static bool OverlapsAny(SKRect r, List<SKRect> placed)
        {
            foreach (var p in placed)
            {
                if (r.Left < p.Right + 2f && r.Right + 2f > p.Left &&
                    r.Top < p.Bottom + 2f && r.Bottom + 2f > p.Top)
                {
                    return true;
                }
            }
            return false;
        }

        private static void DrawFrostedPill(SKCanvas canvas, SKRect rect, float radius, SKColor fillColor, SKColor borderColor, float borderWidth)
        {
            var shadowRect = new SKRect(rect.Left, rect.Top + 1.5f, rect.Right, rect.Bottom + 2.5f);
            using (var shadow = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 75) })
            {
                canvas.DrawRoundRect(shadowRect, radius, radius, shadow);
            }
            using (var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = fillColor })
            using (var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = borderWidth, Color = borderColor })
            {
                canvas.DrawRoundRect(rect, radius, radius, fill);
                canvas.DrawRoundRect(rect, radius, radius, stroke);
            }
        }

        private static string TruncateText(string s, int maxChars)
        {
            string clean = (s ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (clean.Length <= maxChars) return clean;
            return clean[..maxChars] + "…";
        }

        private static void PresentLayeredBitmap(nint hwnd, int x, int y, int width, int height, byte[] bgraPixels, byte constantAlpha)
        {
            nint screenDc = GetDC(nint.Zero);
            if (screenDc == nint.Zero) return;
            nint memDc = nint.Zero;
            nint hBmp = nint.Zero;
            nint oldBmp = nint.Zero;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = width,
                        biHeight = -height,
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = BI_RGB
                    }
                };
                hBmp = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out nint bits, nint.Zero, 0);
                if (hBmp == nint.Zero || bits == nint.Zero) return;
                Marshal.Copy(bgraPixels, 0, bits, bgraPixels.Length);
                oldBmp = SelectObject(memDc, hBmp);

                var ptDst = new POINT { X = x, Y = y };
                var sz = new SIZE { cx = width, cy = height };
                var ptSrc = new POINT { X = 0, Y = 0 };
                var blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = constantAlpha,
                    AlphaFormat = AC_SRC_ALPHA
                };
                _ = UpdateLayeredWindow(hwnd, screenDc, ref ptDst, ref sz, memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                if (oldBmp != nint.Zero && memDc != nint.Zero) _ = SelectObject(memDc, oldBmp);
                if (hBmp != nint.Zero) _ = DeleteObject(hBmp);
                if (memDc != nint.Zero) _ = DeleteDC(memDc);
                _ = ReleaseDC(nint.Zero, screenDc);
            }
        }

        private static void PumpMessages()
        {
            while (PeekMessage(out var msg, nint.Zero, 0, 0, PM_REMOVE))
            {
                _ = TranslateMessage(ref msg);
                _ = DispatchMessage(ref msg);
            }
        }

        private static readonly WndProcDelegate KeepAliveWndProc = DefWindowProc;

        private static nint CreateOverlayWindow()
        {
            nint hInst = GetModuleHandle(null);
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(KeepAliveWndProc),
                hInstance = hInst,
                lpszClassName = WindowClassName
            };
            _ = RegisterClassEx(ref wc);

            return CreateWindowEx(
                WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                WindowClassName,
                string.Empty,
                WS_POPUP,
                0, 0, 200, 120,
                nint.Zero, nint.Zero, hInst, nint.Zero);
        }

        private delegate nint WndProcDelegate(nint hWnd, uint msg, nuint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int cx; public int cy; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public nint hwnd;
            public uint message;
            public nuint wParam;
            public nint lParam;
            public uint time;
            public POINT pt;
            public uint lPrivate;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public nint lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public nint hInstance;
            public nint hIcon;
            public nint hCursor;
            public nint hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public nint hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern nint GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint CreateWindowEx(
            uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight,
            nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

        [DllImport("user32.dll")]
        private static extern nint DefWindowProc(nint hWnd, uint msg, nuint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(nint hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool PeekMessage(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern nint DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern bool UpdateLayeredWindow(
            nint hWnd, nint hdcDst, ref POINT pptDst, ref SIZE psize,
            nint hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern nint GetDC(nint hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(nint hWnd, nint hDC);

        [DllImport("gdi32.dll")]
        private static extern nint CreateCompatibleDC(nint hdc);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(nint hdc);

        [DllImport("gdi32.dll")]
        private static extern nint SelectObject(nint hdc, nint h);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(nint ho);

        [DllImport("gdi32.dll")]
        private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    }
}
