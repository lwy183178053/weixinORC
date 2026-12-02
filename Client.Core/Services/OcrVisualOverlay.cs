using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Client.Models;
using SkiaSharp;
using Windows.Graphics;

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
    /// Modern, click-through SkiaSharp desktop HUD overlay (~30fps continuous animation engine)
    /// that renders real-time OCR scan regions (ROI), sweeping laser scanlines &amp; cyber tech grids,
    /// pulsing target highlight boxes, drag trajectory corridors, streaming OCR recognition cards,
    /// and matched-target highlights directly over the Windows desktop.
    /// Completely click-through (WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE),
    /// never steals focus, and synchronously hides + DWM-flushes before every screen capture.
    /// </summary>
    internal static class OcrVisualOverlay
    {
        private const int DefaultHoldMs = 2200;
        private const int FadeMs = 520;
        private const int FrameIntervalMs = 30;
        private const int MaxRenderedLabels = 28;
        private const long ScanSessionSafetyTtlMs = 30_000;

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
            int? GuideVerticalScreenX = null,
            int? GuideHorizontalScreenY = null,
            bool IsPreview = false);

        private sealed class ScanSessionState
        {
            public Win32WindowHelper.RECT WindowRect;
            public string StageTitle = "OCR 自动读取";
            public int StepIndex;
            public int TotalSteps;
            public long SessionStartMs;
            public long LastActivityMs;
            public Win32WindowHelper.RECT? TargetRect;
            public string? TargetLabel;
            public string? StatusText;
            public bool ShowScanSweep = true;
            public long TargetUpdatedMs;
            public bool HasDragTrail;
            public PointInt32 DragStart;
            public PointInt32 DragEnd;
            public string? DragLabel;
            public long DragStartMs;
            public IReadOnlyList<OcrVisualBox> Boxes = [];
            public string? SummaryTitle;
            public IReadOnlyList<string> StreamingLines = [];
            public long LinesUpdatedMs;
            public bool HiddenForCapture;
            public long? EndingAtMs;
            public int FadeDurationMs = 450;

            public ScanRenderSnapshot ToSnapshot() => new(
                WindowRect,
                StageTitle,
                StepIndex,
                TotalSteps,
                SessionStartMs,
                TargetRect,
                TargetLabel,
                StatusText,
                ShowScanSweep,
                TargetUpdatedMs,
                HasDragTrail,
                DragStart,
                DragEnd,
                DragLabel,
                DragStartMs,
                Boxes,
                SummaryTitle,
                StreamingLines,
                LinesUpdatedMs,
                EndingAtMs,
                FadeDurationMs);
        }

        private sealed record ScanRenderSnapshot(
            Win32WindowHelper.RECT WindowRect,
            string StageTitle,
            int StepIndex,
            int TotalSteps,
            long SessionStartMs,
            Win32WindowHelper.RECT? TargetRect,
            string? TargetLabel,
            string? StatusText,
            bool ShowScanSweep,
            long TargetUpdatedMs,
            bool HasDragTrail,
            PointInt32 DragStart,
            PointInt32 DragEnd,
            string? DragLabel,
            long DragStartMs,
            IReadOnlyList<OcrVisualBox> Boxes,
            string? SummaryTitle,
            IReadOnlyList<string> StreamingLines,
            long LinesUpdatedMs,
            long? EndingAtMs,
            int FadeDurationMs);

        private static readonly object StateLock = new();
        private static readonly object StartLock = new();
        private static readonly AutoResetEvent WakeSignal = new(false);
        private static readonly ManualResetEventSlim WindowReadySignal = new(false);
        private static readonly ConcurrentQueue<ManualResetEventSlim> SyncHideAcks = new();

        private static bool _started;
        private static volatile bool _isEnabled = true;
        private static volatile bool _isCurrentlyVisible;
        private static volatile bool _hasPendingShow;
        private static volatile bool _isRendering;
        private static HudSnapshot? _activeHud;
        private static HudSnapshot? _lastDisplayedSnapshot;
        private static ScanSessionState? _scanSession;

        internal static bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                _isEnabled = value;
                if (!value)
                {
                    lock (StateLock)
                    {
                        _scanSession = null;
                        _activeHud = null;
                        _hasPendingShow = false;
                    }
                    if (_started)
                    {
                        WakeSignal.Set();
                    }
                }
            }
        }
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
            ShowOcrResultInternal(
                cropRect,
                ocr,
                stageLabel,
                verdictText,
                tone,
                matchedBounds,
                matchedTag,
                matchedIsWarning,
                holdMs,
                guideVerticalScreenX,
                guideHorizontalScreenY,
                isPreview: false);
        }

        private static void ShowOcrResultInternal(
            Win32WindowHelper.RECT cropRect,
            OcrRecognitionResult ocr,
            string stageLabel,
            string? verdictText,
            OcrVisualTone tone,
            PixelRect? matchedBounds,
            string? matchedTag,
            bool matchedIsWarning,
            int holdMs,
            int? guideVerticalScreenX,
            int? guideHorizontalScreenY,
            bool isPreview)
        {
            if ((!isPreview && !IsEnabled) || ocr is null || cropRect.Width <= 4 || cropRect.Height <= 4)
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
                GuideHorizontalScreenY: guideHorizontalScreenY,
                IsPreview: isPreview);

            EnqueueHudSnapshot(snap);
        }

        /// <summary>
        /// Refreshes the currently displayed OCR HUD with a match/verdict highlight without re-running OCR.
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
                lock (StateLock)
                {
                    stage = _lastDisplayedSnapshot?.StageLabel ?? "OCR 判定";
                }
                ShowOcrResult(r, ocr, stage, verdictText, tone, matchedBounds, matchedTag, matchedIsWarning, holdMs);
                return;
            }

            HudSnapshot? updated = null;
            lock (StateLock)
            {
                if (_lastDisplayedSnapshot is not null)
                {
                    updated = _lastDisplayedSnapshot with
                    {
                        VerdictText = verdictText,
                        Tone = tone,
                        HoldMs = Math.Clamp(holdMs, 800, 6000),
                        TimestampMs = Environment.TickCount64
                    };
                }
            }
            if (updated is not null)
            {
                EnqueueHudSnapshot(updated);
            }
        }

        /// <summary>
        /// Displays a sleek 2.8-second live visual preview right over the given desktop area (e.g. from Settings).
        /// </summary>
        internal static void ShowOverlayPreview(Win32WindowHelper.RECT anchorRect)
        {
            int w = Math.Clamp(anchorRect.Width > 260 ? (int)(anchorRect.Width * 0.62) : 440, 340, 560);
            int h = Math.Clamp(anchorRect.Height > 220 ? (int)(anchorRect.Height * 0.56) : 280, 220, 340);
            int left = anchorRect.Left + Math.Max(20, (anchorRect.Width - w) / 2);
            int top = anchorRect.Top + Math.Max(36, (anchorRect.Height - h) / 2);

            var roi = new Win32WindowHelper.RECT { Left = left, Top = top, Right = left + w, Bottom = top + h };
            var sampleOcr = new OcrRecognitionResult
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

            ShowOcrResultInternal(
                roi,
                sampleOcr,
                stageLabel: "桌面 OCR 可视化预览",
                verdictText: "已命中联系人：Apple",
                tone: OcrVisualTone.Success,
                matchedBounds: sampleOcr.Lines[2].Bounds,
                matchedTag: "命中目标",
                matchedIsWarning: false,
                holdMs: 2800,
                guideVerticalScreenX: null,
                guideHorizontalScreenY: null,
                isPreview: true);

            if (ClickVisualOverlay.IsEnabled)
            {
                ClickVisualOverlay.FlashAt(left + 117, top + 115, isWarning: false, label: "示例点击：联系人 Apple");
            }
        }

        // =====================================================================
        // Live OCR Scan Overlay Session APIs
        // =====================================================================

        internal static void BeginScanSession(
            RectInt32 windowRect,
            string stageTitle,
            int stepIndex,
            int totalSteps)
        {
            if (!IsEnabled || windowRect.Width <= 4 || windowRect.Height <= 4)
            {
                return;
            }

            EnsureThreadStarted();
            long now = Environment.TickCount64;
            lock (StateLock)
            {
                _activeHud = null;
                _scanSession = new ScanSessionState
                {
                    WindowRect = ToWin32Rect(windowRect),
                    StageTitle = string.IsNullOrWhiteSpace(stageTitle) ? "OCR 自动读取" : stageTitle.Trim(),
                    StepIndex = stepIndex,
                    TotalSteps = totalSteps,
                    SessionStartMs = now,
                    LastActivityMs = now,
                    ShowScanSweep = true,
                    HiddenForCapture = false
                };
                _hasPendingShow = true;
            }
            WakeSignal.Set();
        }

        private static bool IsScanSessionExpiredLocked(ScanSessionState session, long now)
        {
            if (session.EndingAtMs is long endMs && now - endMs >= session.FadeDurationMs)
            {
                return true;
            }
            return session.EndingAtMs is null && now - session.LastActivityMs >= ScanSessionSafetyTtlMs;
        }

        internal static void UpdateScanTarget(
            RectInt32 targetRect,
            string targetLabel,
            string statusText,
            bool showScanSweep = true)
        {
            if (!IsEnabled || targetRect.Width <= 4 || targetRect.Height <= 4)
            {
                return;
            }

            EnsureThreadStarted();
            long now = Environment.TickCount64;
            var targetWinRect = ToWin32Rect(targetRect);
            lock (StateLock)
            {
                _activeHud = null;
                if (_scanSession is not null && IsScanSessionExpiredLocked(_scanSession, now))
                {
                    _scanSession = null;
                }
                _scanSession ??= new ScanSessionState
                {
                    WindowRect = targetWinRect,
                    StageTitle = "OCR 自动读取",
                    StepIndex = 1,
                    TotalSteps = 1,
                    SessionStartMs = now
                };

                _scanSession.TargetRect = targetWinRect;
                _scanSession.TargetLabel = string.IsNullOrWhiteSpace(targetLabel) ? null : targetLabel.Trim();
                _scanSession.StatusText = string.IsNullOrWhiteSpace(statusText) ? null : statusText.Trim();
                _scanSession.ShowScanSweep = showScanSweep;
                _scanSession.TargetUpdatedMs = now;
                _scanSession.LastActivityMs = now;
                _scanSession.HiddenForCapture = false;
                _scanSession.EndingAtMs = null;
                _hasPendingShow = true;
            }
            WakeSignal.Set();
        }

        internal static void UpdateDragTrail(
            PointInt32 startScreen,
            PointInt32 endScreen,
            string label)
        {
            if (!IsEnabled)
            {
                return;
            }

            EnsureThreadStarted();
            long now = Environment.TickCount64;
            lock (StateLock)
            {
                _activeHud = null;
                if (_scanSession is not null && IsScanSessionExpiredLocked(_scanSession, now))
                {
                    _scanSession = null;
                }
                if (_scanSession is null)
                {
                    int minX = Math.Min(startScreen.X, endScreen.X) - 140;
                    int minY = Math.Min(startScreen.Y, endScreen.Y) - 80;
                    int maxX = Math.Max(startScreen.X, endScreen.X) + 140;
                    int maxY = Math.Max(startScreen.Y, endScreen.Y) + 80;
                    _scanSession = new ScanSessionState
                    {
                        WindowRect = new Win32WindowHelper.RECT
                        {
                            Left = minX,
                            Top = minY,
                            Right = maxX,
                            Bottom = maxY
                        },
                        StageTitle = "聊天记录选取",
                        StepIndex = 1,
                        TotalSteps = 1,
                        SessionStartMs = now
                    };
                }

                _scanSession.HasDragTrail = true;
                _scanSession.DragStart = startScreen;
                _scanSession.DragEnd = endScreen;
                _scanSession.DragLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
                _scanSession.DragStartMs = now;
                _scanSession.LastActivityMs = now;
                _scanSession.HiddenForCapture = false;
                _scanSession.EndingAtMs = null;
                _hasPendingShow = true;
            }
            WakeSignal.Set();
        }

        internal static void AppendRecognizedLines(
            IReadOnlyList<OcrVisualBox> boxes,
            string summaryTitle,
            IReadOnlyList<string> streamingLines)
        {
            if (!IsEnabled)
            {
                return;
            }

            List<OcrVisualBox> safeBoxes = [];
            if (boxes is not null)
            {
                foreach (var b in boxes)
                {
                    if (b is not null) safeBoxes.Add(b);
                }
            }

            List<string> safeLines = [];
            if (streamingLines is not null)
            {
                foreach (var line in streamingLines)
                {
                    if (!string.IsNullOrWhiteSpace(line)) safeLines.Add(line.Trim());
                }
            }

            long now = Environment.TickCount64;
            bool shouldWake = false;
            lock (StateLock)
            {
                if (_scanSession is not null && IsScanSessionExpiredLocked(_scanSession, now))
                {
                    _scanSession = null;
                }
                if (_scanSession is null)
                {
                    if (safeBoxes.Count == 0 && safeLines.Count == 0)
                    {
                        return;
                    }

                    int minX = safeBoxes.Count > 0 ? (int)Math.Floor(safeBoxes.Min(b => b.ScreenX)) - 30 : 120;
                    int minY = safeBoxes.Count > 0 ? (int)Math.Floor(safeBoxes.Min(b => b.ScreenY)) - 60 : 120;
                    int maxX = safeBoxes.Count > 0 ? (int)Math.Ceiling(safeBoxes.Max(b => b.ScreenX + b.Width)) + 260 : 720;
                    int maxY = safeBoxes.Count > 0 ? (int)Math.Ceiling(safeBoxes.Max(b => b.ScreenY + b.Height)) + 160 : 520;
                    _scanSession = new ScanSessionState
                    {
                        WindowRect = new Win32WindowHelper.RECT
                        {
                            Left = minX,
                            Top = minY,
                            Right = Math.Max(minX + 320, maxX),
                            Bottom = Math.Max(minY + 220, maxY)
                        },
                        StageTitle = "OCR 实时识别",
                        StepIndex = 1,
                        TotalSteps = 1,
                        SessionStartMs = now
                    };
                }

                _activeHud = null;
                _scanSession.Boxes = safeBoxes;
                _scanSession.SummaryTitle = string.IsNullOrWhiteSpace(summaryTitle) ? null : summaryTitle.Trim();
                _scanSession.StreamingLines = safeLines;
                _scanSession.LinesUpdatedMs = now;
                _scanSession.LastActivityMs = now;
                _scanSession.HiddenForCapture = false;
                _scanSession.EndingAtMs = null;
                _hasPendingShow = true;
                shouldWake = true;
            }

            if (shouldWake)
            {
                EnsureThreadStarted();
                WakeSignal.Set();
            }
        }

        internal static void EndScanSession(int fadeMs = 450)
        {
            if (fadeMs <= 0)
            {
                lock (StateLock)
                {
                    _scanSession = null;
                    _activeHud = null;
                    _hasPendingShow = false;
                }

                if (!_started) return;
                using var ack = new ManualResetEventSlim(false);
                SyncHideAcks.Enqueue(ack);
                WakeSignal.Set();
                ack.Wait(100);
                return;
            }

            long now = Environment.TickCount64;
            bool hasSession;
            lock (StateLock)
            {
                hasSession = _scanSession is not null;
                if (_scanSession is not null)
                {
                    if (_scanSession.HiddenForCapture)
                    {
                        _scanSession = null;
                        _activeHud = null;
                        _hasPendingShow = false;
                    }
                    else
                    {
                        _scanSession.EndingAtMs = now;
                        _scanSession.FadeDurationMs = Math.Clamp(fadeMs, 30, 3000);
                        _scanSession.LastActivityMs = now;
                    }
                }
            }

            if (hasSession && _started)
            {
                WakeSignal.Set();
            }
        }

        internal static void HideImmediately()
        {
            lock (StateLock)
            {
                _scanSession = null;
                _activeHud = null;
                _hasPendingShow = false;
            }
            if (!_started || !_isCurrentlyVisible) return;
            WakeSignal.Set();
        }

        /// <summary>
        /// Synchronously hides BOTH OcrVisualOverlay and ClickVisualOverlay and waits one DWM vsync
        /// if either overlay was visible on screen, guaranteeing 100% pure unoccluded BitBlt captures.
        /// </summary>
        internal static void HideAllOverlaysForCapture()
        {
            bool needOcrHide;
            lock (StateLock)
            {
                if (_scanSession is not null)
                {
                    _scanSession.HiddenForCapture = true;
                }
                _activeHud = null;
                needOcrHide = _started && (_isCurrentlyVisible || _hasPendingShow || _isRendering);
                _hasPendingShow = false;
            }

            bool needClickHide = ClickVisualOverlay.HasPendingOrVisible;
            if (!needOcrHide && !needClickHide) return;

            ManualResetEventSlim? ocrAck = null;
            ManualResetEventSlim? clickAck = null;
            try
            {
                if (needOcrHide)
                {
                    ocrAck = new ManualResetEventSlim(false);
                    SyncHideAcks.Enqueue(ocrAck);
                    WakeSignal.Set();
                }
                if (needClickHide)
                {
                    clickAck = ClickVisualOverlay.RequestSynchronousHide();
                }

                ocrAck?.Wait(80);
                clickAck?.Wait(80);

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

        internal static void WarmUp() => EnsureThreadStarted();

        /// <summary>
        /// Deterministic offscreen frame renderer for unit testing &amp; visual PNG proof generation.
        /// Executes the exact same SkiaSharp rendering pipeline used for UpdateLayeredWindow.
        /// </summary>
        internal static byte[] RenderScanFrameToBgra(
            RectInt32 windowRect,
            string stageTitle,
            int stepIndex,
            int totalSteps,
            long animationMs,
            out int width,
            out int height,
            RectInt32? targetRect = null,
            string? targetLabel = null,
            string? statusText = null,
            bool showScanSweep = true,
            PointInt32? dragStart = null,
            PointInt32? dragEnd = null,
            string? dragLabel = null,
            IReadOnlyList<OcrVisualBox>? boxes = null,
            string? summaryTitle = null,
            IReadOnlyList<string>? streamingLines = null)
        {
            width = Math.Clamp(windowRect.Width, 64, 3840);
            height = Math.Clamp(windowRect.Height, 64, 2160);

            var snap = new ScanRenderSnapshot(
                WindowRect: ToWin32Rect(windowRect),
                StageTitle: string.IsNullOrWhiteSpace(stageTitle) ? "OCR 自动读取" : stageTitle.Trim(),
                StepIndex: stepIndex,
                TotalSteps: totalSteps,
                SessionStartMs: 0,
                TargetRect: targetRect is RectInt32 tr && tr.Width > 4 && tr.Height > 4 ? ToWin32Rect(tr) : null,
                TargetLabel: string.IsNullOrWhiteSpace(targetLabel) ? null : targetLabel.Trim(),
                StatusText: string.IsNullOrWhiteSpace(statusText) ? null : statusText.Trim(),
                ShowScanSweep: showScanSweep,
                TargetUpdatedMs: 0,
                HasDragTrail: dragStart.HasValue || dragEnd.HasValue,
                DragStart: dragStart ?? dragEnd ?? default,
                DragEnd: dragEnd ?? dragStart ?? default,
                DragLabel: string.IsNullOrWhiteSpace(dragLabel) ? null : dragLabel.Trim(),
                DragStartMs: 0,
                Boxes: boxes?.Where(b => b is not null).ToList() ?? [],
                SummaryTitle: string.IsNullOrWhiteSpace(summaryTitle) ? null : summaryTitle.Trim(),
                StreamingLines: streamingLines?.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList() ?? [],
                LinesUpdatedMs: 0,
                EndingAtMs: null,
                FadeDurationMs: 450);

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);
            using var tfNormal = SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Normal);
            using var tfBold = SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Bold);
            using var fontRegular = new SKFont(tfNormal, 11.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };
            using var fontBold = new SKFont(tfBold, 12f) { Subpixel = true, Edging = SKFontEdging.Antialias };
            using var fontSmall = new SKFont(tfNormal, 10.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };

            RenderScanSessionCore(canvas, width, height, snap, Math.Max(0, animationMs), fontRegular, fontBold, fontSmall);

            byte[] pixels = new byte[width * height * 4];
            Marshal.Copy(bitmap.GetPixels(), pixels, 0, pixels.Length);
            return pixels;
        }

        internal static byte[] RenderLegacyFrameToBgra(
            Win32WindowHelper.RECT cropRect,
            OcrRecognitionResult ocr,
            string stageLabel,
            long animationMs,
            out int width,
            out int height,
            string? verdictText = null,
            OcrVisualTone tone = OcrVisualTone.Scan)
        {
            ComputeLegacyHudWindowBounds(cropRect, out int winX, out int winY, out width, out height);

            double sxRatio = ocr.ImageWidth > 0 ? (double)cropRect.Width / ocr.ImageWidth : 1.0;
            double syRatio = ocr.ImageHeight > 0 ? (double)cropRect.Height / ocr.ImageHeight : 1.0;
            var boxes = new List<OcrVisualBox>(ocr.Lines.Count);
            foreach (var line in ocr.Lines)
            {
                boxes.Add(new OcrVisualBox(
                    ScreenX: cropRect.Left + line.Bounds.X * sxRatio,
                    ScreenY: cropRect.Top + line.Bounds.Y * syRatio,
                    Width: Math.Max(4, line.Bounds.Width * sxRatio),
                    Height: Math.Max(4, line.Bounds.Height * syRatio),
                    Index: line.Index,
                    Text: line.Text,
                    Confidence: line.Confidence));
            }

            var snap = new HudSnapshot(
                RoiRect: cropRect,
                StageLabel: string.IsNullOrWhiteSpace(stageLabel) ? "OCR 识别" : stageLabel.Trim(),
                ElapsedMs: ocr.ElapsedMilliseconds,
                TotalLineCount: ocr.Lines.Count,
                Boxes: boxes,
                VerdictText: verdictText,
                Tone: tone,
                HoldMs: DefaultHoldMs,
                TimestampMs: 0);

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);
            using var tfNormal = SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Normal);
            using var tfBold = SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Bold);
            using var fontRegular = new SKFont(tfNormal, 11.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };
            using var fontBold = new SKFont(tfBold, 12f) { Subpixel = true, Edging = SKFontEdging.Antialias };
            using var fontSmall = new SKFont(tfNormal, 10.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };

            RenderLegacyHudCore(canvas, winX, winY, width, height, snap, Math.Max(0, animationMs), fontRegular, fontBold, fontSmall);

            byte[] pixels = new byte[width * height * 4];
            Marshal.Copy(bitmap.GetPixels(), pixels, 0, pixels.Length);
            return pixels;
        }

        internal static byte[] EncodeBgraToPng(byte[] bgra, int width, int height)
        {
            if (bgra is null || width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            {
                return [];
            }

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var handle = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                using var pixmap = new SKPixmap(info, handle.AddrOfPinnedObject(), width * 4);
                using var data = pixmap.Encode(SKEncodedImageFormat.Png, 95);
                return data?.ToArray() ?? [];
            }
            finally
            {
                handle.Free();
            }
        }

        private static Win32WindowHelper.RECT ToWin32Rect(RectInt32 r) => new()
        {
            Left = r.X,
            Top = r.Y,
            Right = r.X + r.Width,
            Bottom = r.Y + r.Height
        };

        private static void EnqueueHudSnapshot(HudSnapshot snap)
        {
            EnsureThreadStarted();
            lock (StateLock)
            {
                _lastDisplayedSnapshot = snap;
                _activeHud = snap;
                _scanSession = null;
                _hasPendingShow = true;
            }
            WakeSignal.Set();
        }

        private static void EnsureThreadStarted()
        {
            if (_started)
            {
                WindowReadySignal.Wait(40);
                return;
            }
            lock (StartLock)
            {
                if (!_started)
                {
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
            WindowReadySignal.Wait(80);
        }

        private sealed class OverlaySurfaceCache : IDisposable
        {
            private SKBitmap? _bitmap;
            private SKCanvas? _canvas;
            private byte[]? _pixels;
            private nint _screenDc;
            private nint _memDc;
            private nint _hBmp;
            private nint _oldBmp;
            private nint _dibBits;
            private int _width;
            private int _height;

            public SKCanvas? AcquireCanvas(int width, int height, out byte[] pixels)
            {
                if (width != _width || height != _height || _bitmap is null || _canvas is null || _pixels is null || _dibBits == nint.Zero)
                {
                    ReleaseSurface();
                    _width = width;
                    _height = height;

                    var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
                    _bitmap = new SKBitmap(info);
                    _canvas = new SKCanvas(_bitmap);
                    _pixels = new byte[width * height * 4];

                    _screenDc = GetDC(nint.Zero);
                    if (_screenDc != nint.Zero)
                    {
                        _memDc = CreateCompatibleDC(_screenDc);
                        if (_memDc != nint.Zero)
                        {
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
                            _hBmp = CreateDIBSection(_memDc, ref bmi, DIB_RGB_COLORS, out _dibBits, nint.Zero, 0);
                            if (_hBmp != nint.Zero && _dibBits != nint.Zero)
                            {
                                _oldBmp = SelectObject(_memDc, _hBmp);
                            }
                        }
                    }
                }

                pixels = _pixels!;
                _canvas!.Clear(SKColors.Transparent);
                return _canvas;
            }

            public void Present(nint hwnd, int x, int y, byte constantAlpha)
            {
                if (_bitmap is null || _pixels is null || _screenDc == nint.Zero || _memDc == nint.Zero || _dibBits == nint.Zero)
                {
                    return;
                }

                Marshal.Copy(_bitmap.GetPixels(), _pixels, 0, _pixels.Length);
                Marshal.Copy(_pixels, 0, _dibBits, _pixels.Length);

                var ptDst = new POINT { X = x, Y = y };
                var sz = new SIZE { cx = _width, cy = _height };
                var ptSrc = new POINT { X = 0, Y = 0 };
                var blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = constantAlpha,
                    AlphaFormat = AC_SRC_ALPHA
                };
                _ = UpdateLayeredWindow(hwnd, _screenDc, ref ptDst, ref sz, _memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
            }

            private void ReleaseSurface()
            {
                if (_oldBmp != nint.Zero && _memDc != nint.Zero)
                {
                    _ = SelectObject(_memDc, _oldBmp);
                    _oldBmp = nint.Zero;
                }
                if (_hBmp != nint.Zero)
                {
                    _ = DeleteObject(_hBmp);
                    _hBmp = nint.Zero;
                }
                if (_memDc != nint.Zero)
                {
                    _ = DeleteDC(_memDc);
                    _memDc = nint.Zero;
                }
                if (_screenDc != nint.Zero)
                {
                    _ = ReleaseDC(nint.Zero, _screenDc);
                    _screenDc = nint.Zero;
                }
                _dibBits = nint.Zero;
                _canvas?.Dispose();
                _canvas = null;
                _bitmap?.Dispose();
                _bitmap = null;
                _pixels = null;
            }

            public void Dispose() => ReleaseSurface();
        }

        private static void OverlayLoop()
        {
            nint hwnd = CreateOverlayWindow();
            WindowReadySignal.Set();
            if (hwnd == nint.Zero) return;

            using var surface = new OverlaySurfaceCache();
            using var tfNormal = SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Normal);
            using var tfBold = SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Bold);
            using var fontRegular = new SKFont(tfNormal, 11.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };
            using var fontBold = new SKFont(tfBold, 12f) { Subpixel = true, Edging = SKFontEdging.Antialias };
            using var fontSmall = new SKFont(tfNormal, 10.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };

            while (true)
            {
                // Process all pending synchronous hide acknowledgements first after hiding the window
                if (!SyncHideAcks.IsEmpty)
                {
                    if (_isCurrentlyVisible)
                    {
                        _ = ShowWindow(hwnd, SW_HIDE);
                        _isCurrentlyVisible = false;
                    }
                    while (SyncHideAcks.TryDequeue(out var ack))
                    {
                        try
                        {
                            ack.Set();
                        }
                        catch (ObjectDisposedException)
                        {
                            // Caller timed out and disposed the wait handle
                        }
                    }
                }

                ScanRenderSnapshot? scanSnap = null;
                HudSnapshot? hudSnap = null;
                long now = Environment.TickCount64;

                lock (StateLock)
                {
                    _hasPendingShow = false;
                    if (!IsEnabled && !(_activeHud?.IsPreview == true && _scanSession is null))
                    {
                        _scanSession = null;
                        _activeHud = null;
                    }
                    else if (_scanSession is not null)
                    {
                        if (IsScanSessionExpiredLocked(_scanSession, now))
                        {
                            _scanSession = null;
                        }
                        else if (_scanSession.HiddenForCapture)
                        {
                            // Keep active scan session metadata intact while window stays hidden
                        }
                        else
                        {
                            scanSnap = _scanSession.ToSnapshot();
                            _isRendering = true;
                        }
                    }
                    else if (_activeHud is not null)
                    {
                        long elapsed = now - _activeHud.TimestampMs;
                        if (elapsed >= _activeHud.HoldMs + FadeMs)
                        {
                            _activeHud = null;
                        }
                        else
                        {
                            hudSnap = _activeHud;
                            _isRendering = true;
                        }
                    }
                }

                if (scanSnap is not null)
                {
                    try
                    {
                        int winX = scanSnap.WindowRect.Left;
                        int winY = scanSnap.WindowRect.Top;
                        int winW = Math.Clamp(scanSnap.WindowRect.Width, 64, 3840);
                        int winH = Math.Clamp(scanSnap.WindowRect.Height, 64, 2160);

                        long animMs = Math.Max(0, now - scanSnap.SessionStartMs);
                        byte alpha = 255;
                        if (scanSnap.EndingAtMs is long endMs)
                        {
                            double fadeT = Math.Clamp((now - endMs) / (double)Math.Max(1, scanSnap.FadeDurationMs), 0.0, 1.0);
                            double ease = Math.Pow(1.0 - fadeT, 1.35);
                            alpha = (byte)Math.Clamp((int)Math.Round(ease * 255.0), 0, 255);
                        }

                        var canvas = surface.AcquireCanvas(winW, winH, out _);
                        if (canvas is not null)
                        {
                            RenderScanSessionCore(canvas, winW, winH, scanSnap, animMs, fontRegular, fontBold, fontSmall);

                            bool abortPresent;
                            lock (StateLock)
                            {
                                abortPresent = !IsEnabled || _scanSession is null || _scanSession.HiddenForCapture;
                                if (abortPresent)
                                {
                                    _isRendering = false;
                                }
                            }

                            if (!abortPresent)
                            {
                                surface.Present(hwnd, winX, winY, alpha);
                                if (!_isCurrentlyVisible)
                                {
                                    _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                                    _isCurrentlyVisible = true;
                                }
                            }
                            else if (_isCurrentlyVisible)
                            {
                                _ = ShowWindow(hwnd, SW_HIDE);
                                _isCurrentlyVisible = false;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"[OcrVisualOverlay] Scan overlay render exception: {ex.Message}");
                        lock (StateLock)
                        {
                            if (_scanSession is not null && _scanSession.SessionStartMs == scanSnap.SessionStartMs)
                            {
                                _scanSession = null;
                            }
                        }
                        if (_isCurrentlyVisible)
                        {
                            _ = ShowWindow(hwnd, SW_HIDE);
                            _isCurrentlyVisible = false;
                        }
                    }
                    finally
                    {
                        lock (StateLock)
                        {
                            _isRendering = false;
                        }
                    }

                    if (!SyncHideAcks.IsEmpty)
                    {
                        continue;
                    }

                    PumpMessages();
                    if (SyncHideAcks.IsEmpty)
                    {
                        WakeSignal.WaitOne(FrameIntervalMs);
                    }
                    continue;
                }

                if (hudSnap is not null)
                {
                    try
                    {
                        long elapsed = Math.Max(0, now - hudSnap.TimestampMs);
                        byte alpha = 255;
                        if (elapsed > hudSnap.HoldMs)
                        {
                            double fadeT = Math.Clamp((elapsed - hudSnap.HoldMs) / (double)FadeMs, 0.0, 1.0);
                            double ease = Math.Pow(1.0 - fadeT, 1.4);
                            alpha = (byte)Math.Clamp((int)Math.Round(ease * 255.0), 0, 255);
                        }

                        ComputeLegacyHudWindowBounds(hudSnap.RoiRect, out int winX, out int winY, out int winW, out int winH);
                        var canvas = surface.AcquireCanvas(winW, winH, out _);
                        if (canvas is not null)
                        {
                            RenderLegacyHudCore(canvas, winX, winY, winW, winH, hudSnap, elapsed, fontRegular, fontBold, fontSmall);

                            bool abortPresent;
                            lock (StateLock)
                            {
                                abortPresent = _activeHud is null || (!IsEnabled && !_activeHud.IsPreview);
                                if (abortPresent)
                                {
                                    _isRendering = false;
                                }
                            }

                            if (!abortPresent)
                            {
                                surface.Present(hwnd, winX, winY, alpha);
                                if (!_isCurrentlyVisible)
                                {
                                    _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                                    _isCurrentlyVisible = true;
                                }
                            }
                            else if (_isCurrentlyVisible)
                            {
                                _ = ShowWindow(hwnd, SW_HIDE);
                                _isCurrentlyVisible = false;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"[OcrVisualOverlay] HUD render exception: {ex.Message}");
                        lock (StateLock)
                        {
                            if (ReferenceEquals(_activeHud, hudSnap))
                            {
                                _activeHud = null;
                            }
                        }
                        if (_isCurrentlyVisible)
                        {
                            _ = ShowWindow(hwnd, SW_HIDE);
                            _isCurrentlyVisible = false;
                        }
                    }
                    finally
                    {
                        lock (StateLock)
                        {
                            _isRendering = false;
                        }
                    }

                    if (!SyncHideAcks.IsEmpty)
                    {
                        continue;
                    }

                    PumpMessages();
                    if (SyncHideAcks.IsEmpty)
                    {
                        WakeSignal.WaitOne(FrameIntervalMs);
                    }
                    continue;
                }

                if (_isCurrentlyVisible)
                {
                    _ = ShowWindow(hwnd, SW_HIDE);
                    _isCurrentlyVisible = false;
                }

                int idleWaitMs = 400;
                lock (StateLock)
                {
                    if (_scanSession is { HiddenForCapture: true, EndingAtMs: long fadeStartMs })
                    {
                        long remaining = (fadeStartMs + _scanSession.FadeDurationMs) - Environment.TickCount64;
                        idleWaitMs = (int)Math.Clamp(remaining + 10, 15, 400);
                    }
                }

                PumpMessages();
                if (SyncHideAcks.IsEmpty)
                {
                    WakeSignal.WaitOne(idleWaitMs);
                }
            }
        }

        private static void ComputeLegacyHudWindowBounds(
            Win32WindowHelper.RECT roi,
            out int winX,
            out int winY,
            out int winW,
            out int winH)
        {
            const int padLeft = 18;
            const int padTop = 44;
            const int padRight = 170;
            const int padBottom = 42;

            winX = roi.Left - padLeft;
            winY = roi.Top - padTop;
            winW = Math.Clamp(roi.Width + padLeft + padRight, 220, 2600);
            winH = Math.Clamp(roi.Height + padTop + padBottom, 120, 1800);
        }

        // =====================================================================
        // OCR Scan HUD Renderer (Draws strictly inside windowRect)
        // =====================================================================

        private static void RenderScanSessionCore(
            SKCanvas canvas,
            int winW,
            int winH,
            ScanRenderSnapshot snap,
            long animMs,
            SKFont fontRegular,
            SKFont fontBold,
            SKFont fontSmall)
        {
            int winX = snap.WindowRect.Left;
            int winY = snap.WindowRect.Top;

            var accentCyan = new SKColor(56, 189, 248);     // Electric Sky Cyan
            var accentEmerald = new SKColor(16, 185, 129);  // Emerald
            var accentMint = new SKColor(110, 231, 183);    // Mint
            var accentAmber = new SKColor(245, 158, 11);    // Amber

            double pulse01 = 0.5 + 0.5 * Math.Sin(animMs * 0.0065);
            var placedPills = new List<SKRect>(snap.Boxes.Count + 6);

            canvas.Save();
            canvas.ClipRect(new SKRect(0, 0, winW, winH));

            // 1. Subtle outer window HUD perimeter + breathing corner brackets
            var outerRect = new SKRect(3f, 3f, winW - 3f, winH - 3f);
            using (var outerHalo = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3.5f,
                Color = accentCyan.WithAlpha((byte)(22 + pulse01 * 22))
            })
            using (var outerStroke = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.2f,
                Color = accentCyan.WithAlpha((byte)(110 + pulse01 * 55))
            })
            {
                canvas.DrawRoundRect(outerRect, 8f, 8f, outerHalo);
                canvas.DrawRoundRect(outerRect, 8f, 8f, outerStroke);
            }
            DrawCornerBrackets(canvas, outerRect, 18f, 2.4f, accentCyan.WithAlpha((byte)(175 + pulse01 * 70)));

            // 2. Active Scan ROI (TargetRect clamped inside windowRect, or inner stage ROI when TargetRect is absent)
            SKRect scanRoi;
            bool hasExplicitTarget = snap.TargetRect is Win32WindowHelper.RECT;
            if (snap.TargetRect is Win32WindowHelper.RECT tr)
            {
                float maxLeft = Math.Max(6f, winW - 24f);
                float maxTop = Math.Max(6f, winH - 24f);
                float maxRight = Math.Max(6f, winW - 6f);
                float maxBottom = Math.Max(6f, winH - 6f);
                float tl = Math.Clamp(tr.Left - winX, 6f, maxLeft);
                float tt = Math.Clamp(tr.Top - winY, 6f, maxTop);
                float trR = Math.Clamp(tr.Right - winX, Math.Min(tl + 16f, maxRight), maxRight);
                float tb = Math.Clamp(tr.Bottom - winY, Math.Min(tt + 16f, maxBottom), maxBottom);
                scanRoi = new SKRect(tl, tt, trR, tb);
            }
            else
            {
                float padTop = Math.Min(48f, winH * 0.14f);
                scanRoi = new SKRect(12f, padTop, Math.Max(28f, winW - 12f), Math.Max(padTop + 16f, winH - 12f));
            }

            // Category 1a: Cyber tech grid inside active ROI
            if (hasExplicitTarget || snap.ShowScanSweep)
            {
                DrawTechGrid(canvas, scanRoi, accentCyan, pulse01);
            }

            // Category 1b: Continuous sweeping laser scan beam + gradient wake
            if (snap.ShowScanSweep && scanRoi.Height > 18f && scanRoi.Width > 18f)
            {
                DrawLaserScanBeam(canvas, scanRoi, animMs, accentCyan, accentMint);
            }

            // Category 2a: Pulsing Target Region Highlight Box + Corner Brackets + Status Pill
            if (hasExplicitTarget)
            {
                float expand = (float)(Math.Sin(animMs * 0.007) * 2.2);
                var glowRect = new SKRect(
                    Math.Max(3f, scanRoi.Left - expand * 0.5f),
                    Math.Max(3f, scanRoi.Top - expand * 0.5f),
                    Math.Min(winW - 3f, scanRoi.Right + expand * 0.5f),
                    Math.Min(winH - 3f, scanRoi.Bottom + expand * 0.5f));

                using (var halo = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 7f,
                    Color = accentCyan.WithAlpha((byte)(42 + pulse01 * 48))
                })
                using (var fill = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Fill,
                    Color = accentCyan.WithAlpha((byte)(12 + pulse01 * 12))
                })
                {
                    canvas.DrawRoundRect(glowRect, 6f, 6f, fill);
                    canvas.DrawRoundRect(glowRect, 6f, 6f, halo);
                }

                float dashPhase = -(animMs * 0.048f) % 16f;
                using (var dashEffect = SKPathEffect.CreateDash([10f, 6f], dashPhase))
                using (var dashPaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.9f,
                    Color = accentMint.WithAlpha((byte)(190 + pulse01 * 60)),
                    PathEffect = dashEffect
                })
                {
                    canvas.DrawRoundRect(scanRoi, 5f, 5f, dashPaint);
                }

                float bracketLen = Math.Clamp(Math.Min(scanRoi.Width, scanRoi.Height) * 0.18f, 12f, 24f);
                DrawCornerBrackets(canvas, glowRect, bracketLen, 3.2f, accentEmerald.WithAlpha((byte)(210 + pulse01 * 45)));
            }

            // Category 3a: Top Step / Progress HUD Pill (anchored inside top-left of windowRect)
            DrawTopScanHudBar(canvas, winW, winH, snap, animMs, pulse01, accentCyan, accentEmerald, accentMint, fontBold, fontSmall, placedPills);

            // Target label & status pill (placed after top HUD so it never overlaps it)
            if (hasExplicitTarget && (!string.IsNullOrEmpty(snap.TargetLabel) || !string.IsNullOrEmpty(snap.StatusText)))
            {
                string rawTarget = string.IsNullOrEmpty(snap.TargetLabel) ? "目标区域" : TruncateText(snap.TargetLabel!, 18);
                string rawStatus = string.IsNullOrEmpty(snap.StatusText) ? string.Empty : TruncateText(snap.StatusText!, 20);
                float maxPillTextW = Math.Max(24f, winW - 16f - 28f);
                float maxTargetW = string.IsNullOrEmpty(rawStatus)
                    ? maxPillTextW
                    : Math.Max(20f, maxPillTextW * 0.56f);
                string tLabel = TruncateToWidth(rawTarget, fontBold, maxTargetW);
                float tW = fontBold.MeasureText(tLabel);

                string sLabel = string.Empty;
                float sW = 0f;
                if (!string.IsNullOrEmpty(rawStatus))
                {
                    float remainingForStatus = maxPillTextW - tW - 8f;
                    if (remainingForStatus >= 24f)
                    {
                        sLabel = TruncateToWidth(rawStatus, fontSmall, remainingForStatus);
                        sW = fontSmall.MeasureText(sLabel) + 10f;
                    }
                }

                float tpW = Math.Min(winW - 16f, 24f + tW + sW + 10f);
                float tpH = 23f;

                var tpRect = FindNonOverlappingTargetPillRect(scanRoi, tpW, tpH, winW, winH, placedPills);
                placedPills.Add(tpRect);
                DrawFrostedPill(canvas, tpRect, 6f, new SKColor(11, 18, 34, 232), accentEmerald.WithAlpha(210), 1.2f);

                // Pulsing radar beacon inside target badge
                float bCx = tpRect.Left + 11f;
                float bCy = tpRect.MidY;
                using (var bHalo = new SKPaint { IsAntialias = true, Color = accentEmerald.WithAlpha((byte)(50 + pulse01 * 120)) })
                using (var bCore = new SKPaint { IsAntialias = true, Color = accentEmerald })
                {
                    canvas.DrawCircle(bCx, bCy, 4.2f + (float)(pulse01 * 2.5), bHalo);
                    canvas.DrawCircle(bCx, bCy, 2.8f, bCore);
                }

                canvas.Save();
                canvas.ClipRect(new SKRect(tpRect.Left + 4f, tpRect.Top, tpRect.Right - 4f, tpRect.Bottom));
                using (var txtWhite = new SKPaint { IsAntialias = true, Color = new SKColor(248, 250, 252) })
                using (var txtStatus = new SKPaint { IsAntialias = true, Color = accentMint })
                {
                    float ty = tpRect.Top + 15.5f;
                    canvas.DrawText(tLabel, tpRect.Left + 20f, ty, SKTextAlign.Left, fontBold, txtWhite);
                    if (!string.IsNullOrEmpty(sLabel))
                    {
                        canvas.DrawText(sLabel, tpRect.Left + 20f + tW + 8f, ty - 0.3f, SKTextAlign.Left, fontSmall, txtStatus);
                    }
                }
                canvas.Restore();
            }

            // Category 2b: Animated Drag Trajectory Trail
            if (snap.HasDragTrail)
            {
                DrawDragTrail(canvas, winX, winY, winW, winH, snap, animMs, pulse01, accentCyan, accentEmerald, accentMint, fontBold, placedPills);
            }

            // Category 3b: OCR Bounding Boxes + Anti-Overlapping Confidence Pills
            if (snap.Boxes.Count > 0)
            {
                long sinceLinesMs = Math.Max(0, animMs - snap.LinesUpdatedMs);
                DrawOcrBoxesAndPills(canvas, winX, winY, winW, winH, snap.Boxes, sinceLinesMs, pulse01, fontRegular, fontBold, fontSmall, placedPills);
            }

            // Category 3c: Frosted Floating Streaming Recognition Summary Card
            if (snap.StreamingLines.Count > 0 || snap.Boxes.Count > 0 || !string.IsNullOrEmpty(snap.SummaryTitle))
            {
                DrawStreamingSummaryCard(canvas, winW, winH, snap, scanRoi, animMs, pulse01, accentCyan, accentEmerald, accentMint, accentAmber, fontBold, fontRegular, fontSmall, placedPills);
            }

            canvas.Restore();
        }

        private static void DrawTechGrid(SKCanvas canvas, SKRect roi, SKColor accent, double pulse01)
        {
            const float step = 28f;
            canvas.Save();
            canvas.ClipRect(roi);

            using var gridPaint = new SKPaint
            {
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1f,
                Color = accent.WithAlpha((byte)(18 + pulse01 * 12))
            };
            using var crossPaint = new SKPaint
            {
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1f,
                Color = accent.WithAlpha((byte)(34 + pulse01 * 20))
            };

            for (float x = roi.Left + step; x < roi.Right; x += step)
            {
                canvas.DrawLine(x, roi.Top, x, roi.Bottom, gridPaint);
            }
            for (float y = roi.Top + step; y < roi.Bottom; y += step)
            {
                canvas.DrawLine(roi.Left, y, roi.Right, y, gridPaint);
            }

            for (float x = roi.Left + step; x < roi.Right; x += step)
            {
                for (float y = roi.Top + step; y < roi.Bottom; y += step)
                {
                    canvas.DrawLine(x - 2.5f, y, x + 2.5f, y, crossPaint);
                    canvas.DrawLine(x, y - 2.5f, x, y + 2.5f, crossPaint);
                }
            }

            canvas.Restore();
        }

        private static void DrawLaserScanBeam(SKCanvas canvas, SKRect roi, long animMs, SKColor accentCyan, SKColor accentMint)
        {
            const double periodMs = 960.0;
            double cycle = (animMs % (long)periodMs) / periodMs;
            bool goingDown = cycle < 0.5;
            double u = goingDown ? cycle * 2.0 : (1.0 - cycle) * 2.0;
            double eased = u * u * (3.0 - 2.0 * u);

            float travel = Math.Max(4f, roi.Height - 10f);
            float scanY = roi.Top + 5f + (float)(eased * travel);

            canvas.Save();
            canvas.ClipRect(roi);

            // Gradient wake trailing behind the sweeping laser
            float wakeLen = Math.Min(54f, roi.Height * 0.38f);
            float wakeStartY = goingDown ? scanY - wakeLen : scanY + wakeLen;
            var wakeRect = goingDown
                ? new SKRect(roi.Left, wakeStartY, roi.Right, scanY)
                : new SKRect(roi.Left, scanY, roi.Right, wakeStartY);

            using (var shader = SKShader.CreateLinearGradient(
                new SKPoint(0, wakeStartY),
                new SKPoint(0, scanY),
                [accentCyan.WithAlpha(0), accentCyan.WithAlpha(92)],
                null,
                SKShaderTileMode.Clamp))
            using (var wakePaint = new SKPaint { IsAntialias = true, Shader = shader })
            {
                canvas.DrawRect(wakeRect, wakePaint);
            }

            // Outer glow + bright core laser line
            using (var auraPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 6.5f,
                Color = accentCyan.WithAlpha(105)
            })
            using (var corePaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.0f,
                Color = new SKColor(224, 242, 254, 245)
            })
            using (var flarePaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = accentMint.WithAlpha(240)
            })
            {
                canvas.DrawLine(roi.Left, scanY, roi.Right, scanY, auraPaint);
                canvas.DrawLine(roi.Left, scanY, roi.Right, scanY, corePaint);
                canvas.DrawCircle(roi.Left + 3f, scanY, 3.2f, flarePaint);
                canvas.DrawCircle(roi.Right - 3f, scanY, 3.2f, flarePaint);
            }

            canvas.Restore();
        }

        private static void DrawTopScanHudBar(
            SKCanvas canvas,
            int winW,
            int winH,
            ScanRenderSnapshot snap,
            long animMs,
            double pulse01,
            SKColor accentCyan,
            SKColor accentEmerald,
            SKColor accentMint,
            SKFont fontBold,
            SKFont fontSmall,
            List<SKRect> placedPills)
        {
            string stepPrefix = snap.TotalSteps > 0
                ? $"步骤 {Math.Max(1, snap.StepIndex)}/{snap.TotalSteps} · "
                : string.Empty;
            string titleText = stepPrefix + TruncateText(snap.StageTitle, 24);

            string phaseChip = snap.StreamingLines.Count > 0 || snap.Boxes.Count > 0
                ? "流式识别"
                : snap.HasDragTrail
                    ? "轨迹拖拽"
                    : "激光扫描";

            int segments = Math.Clamp(snap.TotalSteps, 0, 6);
            float segAreaW = segments > 0 ? segments * 14f + 8f : 0f;
            float titleW = fontBold.MeasureText(titleText);
            float chipW = fontSmall.MeasureText(phaseChip) + 16f;
            float pillH = 28f;
            float pillW = Math.Min(winW - 16f, 24f + titleW + 10f + segAreaW + chipW + 10f);

            float hx = 10f;
            float hy = 10f;
            if (hy + pillH > winH - 6f) return;

            var headerRect = new SKRect(hx, hy, hx + pillW, hy + pillH);
            placedPills.Add(headerRect);

            DrawFrostedPill(canvas, headerRect, 8f, new SKColor(11, 18, 34, 236), accentCyan.WithAlpha(205), 1.3f);

            // Animated radar dot
            float dotCx = hx + 13f;
            float dotCy = hy + pillH * 0.5f;
            float ringR = 4.2f + (float)((animMs % 900) / 900.0 * 4.5);
            byte ringAlpha = (byte)Math.Clamp((int)((1.0 - (animMs % 900) / 900.0) * 180), 0, 255);
            using (var ringPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f, Color = accentEmerald.WithAlpha(ringAlpha) })
            using (var dotPaint = new SKPaint { IsAntialias = true, Color = accentEmerald })
            {
                canvas.DrawCircle(dotCx, dotCy, ringR, ringPaint);
                canvas.DrawCircle(dotCx, dotCy, 3.3f, dotPaint);
            }

            canvas.Save();
            canvas.ClipRect(new SKRect(hx + 4f, hy, hx + pillW - 4f, hy + pillH));

            float curX = hx + 24f;
            float textY = hy + 18.2f;
            using (var whitePaint = new SKPaint { IsAntialias = true, Color = new SKColor(248, 250, 252) })
            {
                canvas.DrawText(titleText, curX, textY, SKTextAlign.Left, fontBold, whitePaint);
            }
            curX += titleW + 10f;

            // Segmented step progress pills
            if (segments > 0 && curX + segAreaW < hx + pillW - 8f)
            {
                int activeIdx = Math.Clamp(snap.StepIndex, 1, segments);
                for (int i = 1; i <= segments; i++)
                {
                    var segRect = new SKRect(curX, hy + 10f, curX + 10f, hy + 18f);
                    bool done = i < activeIdx;
                    bool current = i == activeIdx;
                    SKColor segColor = done
                        ? accentEmerald
                        : current
                            ? accentCyan.WithAlpha((byte)(170 + pulse01 * 85))
                            : new SKColor(51, 65, 85, 190);
                    using var segPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = segColor };
                    canvas.DrawRoundRect(segRect, 2.5f, 2.5f, segPaint);
                    curX += 14f;
                }
                curX += 8f;
            }

            // Phase chip
            if (curX + chipW <= hx + pillW - 4f)
            {
                var chipRect = new SKRect(curX, hy + 4.5f, curX + chipW, hy + pillH - 4.5f);
                DrawFrostedPill(canvas, chipRect, 5f, accentCyan.WithAlpha(44), accentCyan.WithAlpha(200), 1f);
                using var chipPaint = new SKPaint { IsAntialias = true, Color = accentMint };
                canvas.DrawText(phaseChip, curX + 8f, hy + 17.5f, SKTextAlign.Left, fontSmall, chipPaint);
            }

            canvas.Restore();
        }

        private static void DrawDragTrail(
            SKCanvas canvas,
            int winX,
            int winY,
            int winW,
            int winH,
            ScanRenderSnapshot snap,
            long animMs,
            double pulse01,
            SKColor accentCyan,
            SKColor accentEmerald,
            SKColor accentMint,
            SKFont fontBold,
            List<SKRect> placedPills)
        {
            float maxDragX = Math.Max(12f, winW - 12f);
            float maxDragY = Math.Max(12f, winH - 12f);
            float sx = Math.Clamp(snap.DragStart.X - winX, 12f, maxDragX);
            float sy = Math.Clamp(snap.DragStart.Y - winY, 12f, maxDragY);
            float ex = Math.Clamp(snap.DragEnd.X - winX, 12f, maxDragX);
            float ey = Math.Clamp(snap.DragEnd.Y - winY, 12f, maxDragY);

            float dx = ex - sx;
            float dy = ey - sy;
            float dist = MathF.Sqrt(dx * dx + dy * dy);

            if (dist < 4f)
            {
                // Pulsing drag anchor reticle when start == end
                float rPulse = 10f + (float)((animMs % 900) / 900.0 * 16.0);
                using var pRing = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2.4f,
                    Color = accentEmerald.WithAlpha((byte)(180 - ((animMs % 900) / 900.0 * 140)))
                };
                using var core = new SKPaint { IsAntialias = true, Color = accentCyan };
                canvas.DrawCircle(sx, sy, rPulse, pRing);
                canvas.DrawCircle(sx, sy, 5.5f, core);
            }
            else
            {
                // 1. Glowing trajectory corridor
                using (var corridor = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 14f,
                    StrokeCap = SKStrokeCap.Round,
                    Color = accentCyan.WithAlpha((byte)(34 + pulse01 * 24))
                })
                {
                    canvas.DrawLine(sx, sy, ex, ey, corridor);
                }

                // 2. Marching dashed trajectory vector line
                float dashOffset = -(animMs * 0.065f) % 16f;
                using (var dash = SKPathEffect.CreateDash([10f, 6f], dashOffset))
                using (var linePaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2.8f,
                    StrokeCap = SKStrokeCap.Round,
                    Color = accentCyan.WithAlpha(235),
                    PathEffect = dash
                })
                {
                    canvas.DrawLine(sx, sy, ex, ey, linePaint);
                }

                // 3. Staggered traveling luminous pulses / chevrons along drag trajectory
                float angleDeg = MathF.Atan2(dy, dx) * (180f / MathF.PI);
                long dragAge = Math.Max(0, animMs - snap.DragStartMs);
                double t1 = (dragAge % 1050) / 1050.0;
                double t2 = (t1 + 0.5) % 1.0;

                foreach (double t in new[] { t1, t2 })
                {
                    float px = sx + dx * (float)t;
                    float py = sy + dy * (float)t;
                    byte glowAlpha = (byte)Math.Clamp((int)(Math.Sin(t * Math.PI) * 230), 40, 230);

                    using var orbHalo = new SKPaint { IsAntialias = true, Color = accentEmerald.WithAlpha((byte)(glowAlpha / 2)) };
                    using var chevPaint = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 2.5f,
                        StrokeCap = SKStrokeCap.Round,
                        StrokeJoin = SKStrokeJoin.Round,
                        Color = new SKColor(224, 242, 254, glowAlpha)
                    };

                    canvas.DrawCircle(px, py, 9f, orbHalo);
                    canvas.Save();
                    canvas.Translate(px, py);
                    canvas.RotateDegrees(angleDeg);
                    using var chevPath = new SKPath();
                    chevPath.MoveTo(-5f, -5f);
                    chevPath.LineTo(3f, 0f);
                    chevPath.LineTo(-5f, 5f);
                    canvas.DrawPath(chevPath, chevPaint);
                    canvas.Restore();
                }

                // 4. Start anchor ring + Pulsing end target ring + directional arrowhead
                using (var startRing = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f, Color = accentCyan })
                using (var startDot = new SKPaint { IsAntialias = true, Color = accentMint })
                {
                    canvas.DrawCircle(sx, sy, 7f, startRing);
                    canvas.DrawCircle(sx, sy, 3.2f, startDot);
                }

                float endPulseR = 8f + (float)(pulse01 * 5.0);
                using (var endHalo = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f, Color = accentEmerald.WithAlpha((byte)(140 + pulse01 * 90)) })
                using (var arrowFill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = accentEmerald })
                {
                    canvas.DrawCircle(ex, ey, endPulseR, endHalo);
                    canvas.Save();
                    canvas.Translate(ex, ey);
                    canvas.RotateDegrees(angleDeg);
                    using var arrowPath = new SKPath();
                    arrowPath.MoveTo(7f, 0f);
                    arrowPath.LineTo(-6f, -5.5f);
                    arrowPath.LineTo(-3.5f, 0f);
                    arrowPath.LineTo(-6f, 5.5f);
                    arrowPath.Close();
                    canvas.DrawPath(arrowPath, arrowFill);
                    canvas.Restore();
                }
            }

            if (!string.IsNullOrEmpty(snap.DragLabel))
            {
                string rawLabel = TruncateText(snap.DragLabel!, 18);
                float maxLabelW = Math.Max(20f, winW - 16f - 28f);
                string label = TruncateToWidth(rawLabel, fontBold, maxLabelW);
                float lw = fontBold.MeasureText(label);
                float iconSpace = 14f;
                float pw = Math.Min(winW - 16f, iconSpace + lw + 20f);
                float ph = 24f;
                float midX = (sx + ex) * 0.5f + 14f;
                float midY = (sy + ey) * 0.5f - ph * 0.5f;
                float px = Math.Clamp(midX, 8f, Math.Max(8f, winW - pw - 8f));
                float py = Math.Clamp(midY, 44f, Math.Max(44f, winH - ph - 8f));

                var dragPillRect = new SKRect(px, py, px + pw, py + ph);
                if (OverlapsAny(dragPillRect, placedPills))
                {
                    float altX = Math.Clamp(sx - pw - 14f, 8f, Math.Max(8f, winW - pw - 8f));
                    var altRect = new SKRect(altX, py, altX + pw, py + ph);
                    if (!OverlapsAny(altRect, placedPills))
                    {
                        dragPillRect = altRect;
                    }
                }
                placedPills.Add(dragPillRect);

                DrawFrostedPill(canvas, dragPillRect, 6f, new SKColor(11, 18, 34, 234), accentEmerald.WithAlpha(220), 1.3f);

                // Vector downward-arrow icon (avoids missing-glyph tofu box)
                float ax = dragPillRect.Left + 12f;
                float ay = dragPillRect.MidY;
                using (var arrowIconPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.7f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, Color = accentEmerald })
                {
                    canvas.DrawLine(ax, ay - 4.5f, ax, ay + 4.0f, arrowIconPaint);
                    canvas.DrawLine(ax - 3.2f, ay + 1.0f, ax, ay + 4.5f, arrowIconPaint);
                    canvas.DrawLine(ax + 3.2f, ay + 1.0f, ax, ay + 4.5f, arrowIconPaint);
                }

                canvas.Save();
                canvas.ClipRect(new SKRect(dragPillRect.Left + 4f, dragPillRect.Top, dragPillRect.Right - 4f, dragPillRect.Bottom));
                using var txt = new SKPaint { IsAntialias = true, Color = accentMint };
                canvas.DrawText(label, dragPillRect.Left + 21f, dragPillRect.Top + 16f, SKTextAlign.Left, fontBold, txt);
                canvas.Restore();
            }
        }

        private static void DrawStreamingSummaryCard(
            SKCanvas canvas,
            int winW,
            int winH,
            ScanRenderSnapshot snap,
            SKRect scanRoi,
            long animMs,
            double pulse01,
            SKColor accentCyan,
            SKColor accentEmerald,
            SKColor accentMint,
            SKColor accentAmber,
            SKFont fontBold,
            SKFont fontRegular,
            SKFont fontSmall,
            List<SKRect> placedPills)
        {
            IReadOnlyList<string> lines = snap.StreamingLines.Count > 0
                ? snap.StreamingLines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList()
                : snap.Boxes.Where(b => b is not null).Select(b => b.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

            const int maxVisibleLines = 6;
            int totalLines = lines.Count;
            var visibleSlice = totalLines > maxVisibleLines
                ? lines.Skip(totalLines - maxVisibleLines).ToList()
                : lines.ToList();

            long sinceUpdated = Math.Max(0, animMs - snap.LinesUpdatedMs);
            int revealedCount = visibleSlice.Count == 0
                ? 0
                : Math.Clamp(1 + (int)(sinceUpdated / 38), 1, visibleSlice.Count);

            float maxCardW = Math.Min(380f, winW - 20f);
            float maxCardH = winH - 54f;
            if (maxCardH < 52f) return;
            if (snap.TargetRect is null && maxCardW < 140f) return;
            if (snap.TargetRect is not null && maxCardW < 104f) return;

            float cardW = Math.Clamp(winW * 0.43f, Math.Min(220f, maxCardW), maxCardW);
            float lineHeight = 20f;
            float headerH = 34f;
            float bodyH = Math.Max(26f, visibleSlice.Count * lineHeight + 12f);
            float cardH = Math.Min(maxCardH, headerH + bodyH);
            if (cardH < 52f) return;
            if (snap.TargetRect is null && cardW < 140f) return;
            if (snap.TargetRect is not null && cardW < 104f) return;

            static bool RectsOverlap(SKRect a, SKRect b) =>
                a.Left < b.Right && a.Right > b.Left &&
                a.Top < b.Bottom && a.Bottom > b.Top;

            float cardX;
            float cardY;
            if (snap.TargetRect is not null)
            {
                const float gap = 14f;
                const float vGap = 10f;
                const float margin = 10f;
                float minSideY = 46f;
                float maxSideY = Math.Max(minSideY, winH - cardH - 12f);
                float availLeft = scanRoi.Left - gap - margin;
                float availRight = (winW - margin) - (scanRoi.Right + gap);
                float availTop = (scanRoi.Top - vGap) - minSideY;
                float availBottom = (winH - 12f) - (scanRoi.Bottom + vGap);

                bool placedSide = false;
                if (availLeft >= cardW)
                {
                    cardX = scanRoi.Left - cardW - gap;
                    cardY = Math.Clamp(scanRoi.Top + 12f, minSideY, maxSideY);
                    placedSide = true;
                }
                else if (availRight >= cardW)
                {
                    cardX = scanRoi.Right + gap;
                    cardY = Math.Clamp(scanRoi.Top + 12f, minSideY, maxSideY);
                    placedSide = true;
                }
                else if (Math.Max(availLeft, availRight) >= 160f)
                {
                    if (availLeft >= availRight)
                    {
                        cardW = Math.Min(cardW, availLeft);
                        cardX = Math.Max(margin, scanRoi.Left - cardW - gap);
                    }
                    else
                    {
                        cardW = Math.Min(cardW, availRight);
                        cardX = scanRoi.Right + gap;
                    }
                    cardY = Math.Clamp(scanRoi.Top + 12f, minSideY, maxSideY);
                    placedSide = true;
                }
                else
                {
                    // Choose the largest non-overlapping side/top/bottom slot (>= 104x52)
                    // without ever falling back onto scanRoi.
                    var candidates = new List<(float X, float Y, float W, float H, int FitLines, bool IsSide)>(4);

                    if (availLeft >= 104f && maxCardH >= 52f)
                    {
                        float lw = Math.Min(cardW, availLeft);
                        float lx = Math.Max(margin, scanRoi.Left - lw - gap);
                        float ly = Math.Clamp(scanRoi.Top + 12f, minSideY, Math.Max(minSideY, winH - cardH - 12f));
                        candidates.Add((lx, ly, lw, cardH, visibleSlice.Count, true));
                    }

                    if (availRight >= 104f && maxCardH >= 52f)
                    {
                        float rw = Math.Min(cardW, availRight);
                        float rx = scanRoi.Right + gap;
                        float ry = Math.Clamp(scanRoi.Top + 12f, minSideY, Math.Max(minSideY, winH - cardH - 12f));
                        candidates.Add((rx, ry, rw, cardH, visibleSlice.Count, true));
                    }

                    if (availTop >= 52f && maxCardW >= 104f)
                    {
                        float tw = Math.Clamp(cardW, 104f, maxCardW);
                        float tx = Math.Clamp(scanRoi.Left, margin, Math.Max(margin, winW - tw - margin));
                        float topStart = minSideY;
                        float topLimit = scanRoi.Top - vGap;
                        foreach (var p in placedPills)
                        {
                            if (p.Left < tx + tw + 2f && p.Right + 2f > tx && p.Bottom > topStart - 2f && p.Top < topLimit + 2f)
                            {
                                if (p.Top - topStart < 52f)
                                {
                                    topStart = Math.Max(topStart, p.Bottom + 6f);
                                }
                                else
                                {
                                    topLimit = Math.Min(topLimit, p.Top - 6f);
                                }
                            }
                        }
                        float effAvailTop = topLimit - topStart;
                        if (effAvailTop >= 52f)
                        {
                            int fitLines = visibleSlice.Count == 0
                                ? 0
                                : Math.Clamp((int)Math.Floor((effAvailTop - headerH - 12f) / lineHeight), 1, visibleSlice.Count);
                            float fitBodyH = Math.Max(26f, fitLines * lineHeight + 12f);
                            float th = Math.Min(effAvailTop, headerH + fitBodyH);
                            if (th >= 52f)
                            {
                                float ty = topLimit - th;
                                candidates.Add((tx, ty, tw, th, fitLines, false));
                            }
                        }
                    }

                    if (availBottom >= 52f && maxCardW >= 104f)
                    {
                        float bw = Math.Clamp(cardW, 104f, maxCardW);
                        float bx = Math.Clamp(scanRoi.Left, margin, Math.Max(margin, winW - bw - margin));
                        float botStart = scanRoi.Bottom + vGap;
                        float botLimit = winH - 12f;
                        foreach (var p in placedPills)
                        {
                            if (p.Left < bx + bw + 2f && p.Right + 2f > bx && p.Bottom >= botStart - 2f && p.Top < botLimit + 2f)
                            {
                                if (p.Top - botStart < 52f)
                                {
                                    botStart = Math.Max(botStart, p.Bottom + 6f);
                                }
                                else
                                {
                                    botLimit = Math.Min(botLimit, p.Top - 6f);
                                }
                            }
                        }
                        float effAvailBottom = botLimit - botStart;
                        if (effAvailBottom >= 52f)
                        {
                            int fitLines = visibleSlice.Count == 0
                                ? 0
                                : Math.Clamp((int)Math.Floor((effAvailBottom - headerH - 12f) / lineHeight), 1, visibleSlice.Count);
                            float fitBodyH = Math.Max(26f, fitLines * lineHeight + 12f);
                            float bh = Math.Min(effAvailBottom, headerH + fitBodyH);
                            if (bh >= 52f)
                            {
                                candidates.Add((bx, botStart, bw, bh, fitLines, false));
                            }
                        }
                    }

                    if (candidates.Count == 0)
                    {
                        return;
                    }

                    var best = candidates
                        .OrderByDescending(c => c.W * c.H)
                        .ThenByDescending(c => c.FitLines)
                        .First();

                    cardX = best.X;
                    cardY = best.Y;
                    cardW = best.W;
                    cardH = best.H;
                    placedSide = best.IsSide;
                    if (best.FitLines < visibleSlice.Count)
                    {
                        visibleSlice = visibleSlice.Skip(visibleSlice.Count - best.FitLines).ToList();
                        revealedCount = visibleSlice.Count == 0
                            ? 0
                            : Math.Clamp(1 + (int)(sinceUpdated / 38), 1, visibleSlice.Count);
                    }
                }

                // Nudge to avoid colliding with placed pills ONLY if it does not push into scanRoi
                var probe = new SKRect(cardX, cardY, cardX + cardW, cardY + cardH);
                if (OverlapsAny(probe, placedPills))
                {
                    float belowTopPill = placedPills
                        .Where(p => p.Left < probe.Right + 2f && p.Right + 2f > probe.Left && p.Bottom < maxSideY + 1f)
                        .Select(p => p.Bottom + 6f)
                        .DefaultIfEmpty(cardY)
                        .Max();
                    if (belowTopPill > cardY && belowTopPill + cardH <= winH - 10f)
                    {
                        var nudgedDown = new SKRect(cardX, belowTopPill, cardX + cardW, belowTopPill + cardH);
                        if (!RectsOverlap(nudgedDown, scanRoi))
                        {
                            cardY = belowTopPill;
                            probe = nudgedDown;
                        }
                    }

                    if (OverlapsAny(probe, placedPills) && placedSide)
                    {
                        float aboveBottomPill = placedPills
                            .Where(p => p.Left < probe.Right + 2f && p.Right + 2f > probe.Left && p.Top > minSideY + cardH)
                            .Select(p => p.Top - cardH - 6f)
                            .DefaultIfEmpty(cardY)
                            .Min();
                        if (aboveBottomPill >= minSideY && aboveBottomPill < cardY)
                        {
                            var nudgedUp = new SKRect(cardX, aboveBottomPill, cardX + cardW, aboveBottomPill + cardH);
                            if (!RectsOverlap(nudgedUp, scanRoi))
                            {
                                cardY = aboveBottomPill;
                            }
                        }
                    }
                }
            }
            else
            {
                // Preserve exact bottom-right placement when TargetRect is null
                cardX = Math.Max(10f, winW - cardW - 12f);
                cardY = Math.Max(46f, winH - cardH - 12f);
            }

            var cardRect = new SKRect(cardX, cardY, cardX + cardW, cardY + cardH);
            placedPills.Add(cardRect);

            DrawFrostedPill(canvas, cardRect, 10f, new SKColor(10, 16, 30, 236), accentEmerald.WithAlpha(210), 1.35f);

            canvas.Save();
            canvas.ClipRect(cardRect);

            // Header bar inside card
            string counter = totalLines > 0 ? $"{Math.Min(totalLines, revealedCount + Math.Max(0, totalLines - visibleSlice.Count))}/{totalLines} 行" : "等待文本";
            float counterW = fontSmall.MeasureText(counter);
            float maxTitleW = Math.Max(20f, cardW - 24f - counterW - 18f);
            string rawTitle = string.IsNullOrEmpty(snap.SummaryTitle) ? "实时 OCR 识别流" : snap.SummaryTitle!;
            string title = TruncateToWidth(rawTitle, fontBold, maxTitleW);

            using (var dotGlow = new SKPaint { IsAntialias = true, Color = accentEmerald.WithAlpha((byte)(60 + pulse01 * 110)) })
            using (var dotCore = new SKPaint { IsAntialias = true, Color = accentEmerald })
            {
                canvas.DrawCircle(cardX + 14f, cardY + 16f, 5.2f, dotGlow);
                canvas.DrawCircle(cardX + 14f, cardY + 16f, 3.0f, dotCore);
            }

            using (var titlePaint = new SKPaint { IsAntialias = true, Color = new SKColor(248, 250, 252) })
            using (var cntPaint = new SKPaint { IsAntialias = true, Color = accentMint })
            {
                canvas.DrawText(title, cardX + 24f, cardY + 20f, SKTextAlign.Left, fontBold, titlePaint);
                canvas.DrawText(counter, cardX + cardW - 12f, cardY + 19.5f, SKTextAlign.Right, fontSmall, cntPaint);
            }

            // Animated streaming shimmer progress bar under header
            float barY = cardY + 29f;
            float barW = cardW - 24f;
            var trackRect = new SKRect(cardX + 12f, barY, cardX + 12f + barW, barY + 2.5f);
            using (var trackPaint = new SKPaint { IsAntialias = true, Color = new SKColor(30, 41, 59, 220) })
            {
                canvas.DrawRoundRect(trackRect, 1.5f, 1.5f, trackPaint);
            }

            float shimmerPhase = (animMs % 1400) / 1400f;
            float pulseX = cardX + 12f + shimmerPhase * barW;
            using (var shimmerShader = SKShader.CreateLinearGradient(
                new SKPoint(pulseX - 55f, barY),
                new SKPoint(pulseX + 55f, barY),
                [accentCyan.WithAlpha(40), accentMint.WithAlpha(245), accentCyan.WithAlpha(40)],
                null,
                SKShaderTileMode.Clamp))
            using (var shimmerPaint = new SKPaint { IsAntialias = true, Shader = shimmerShader })
            {
                canvas.DrawRoundRect(trackRect, 1.5f, 1.5f, shimmerPaint);
            }

            // Streaming lines list with vector check/play bullets & blinking terminal cursor bar
            float rowY = cardY + headerH + 14f;
            bool cursorOn = (animMs / 360) % 2 == 0;
            float maxLineTextWidth = Math.Max(24f, cardW - 40f);
            for (int i = 0; i < revealedCount; i++)
            {
                if (rowY > cardRect.Bottom - 6f) break;
                bool isNewest = i == revealedCount - 1;
                string rawLine = visibleSlice[i].TrimStart('✓', '✔', '▸', '►', ' ');
                string lineTxt = TruncateToWidth(string.IsNullOrEmpty(rawLine) ? visibleSlice[i] : rawLine, fontRegular, maxLineTextWidth);

                if (isNewest)
                {
                    var hlRect = new SKRect(cardX + 8f, rowY - 13f, cardX + cardW - 8f, rowY + 4f);
                    using var hlPaint = new SKPaint { IsAntialias = true, Color = accentEmerald.WithAlpha(28) };
                    canvas.DrawRoundRect(hlRect, 4f, 4f, hlPaint);
                }

                float bx = cardX + 15f;
                float by = rowY - 4.2f;
                if (isNewest)
                {
                    using var triPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = accentCyan };
                    using var triPath = new SKPath();
                    triPath.MoveTo(bx - 2.5f, by - 3.8f);
                    triPath.LineTo(bx + 3.5f, by);
                    triPath.LineTo(bx - 2.5f, by + 3.8f);
                    triPath.Close();
                    canvas.DrawPath(triPath, triPaint);
                }
                else
                {
                    using var chkPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, Color = accentEmerald };
                    using var chkPath = new SKPath();
                    chkPath.MoveTo(bx - 3.5f, by);
                    chkPath.LineTo(bx - 0.8f, by + 3.0f);
                    chkPath.LineTo(bx + 4.0f, by - 3.0f);
                    canvas.DrawPath(chkPath, chkPaint);
                }

                SKColor textColor = isNewest ? new SKColor(248, 250, 252) : new SKColor(203, 213, 225);
                using (var lPaint = new SKPaint { IsAntialias = true, Color = textColor })
                {
                    canvas.DrawText(lineTxt, cardX + 26f, rowY, SKTextAlign.Left, fontRegular, lPaint);
                    if (isNewest && cursorOn)
                    {
                        float lineW = fontRegular.MeasureText(lineTxt);
                        var cursorRect = new SKRect(cardX + 29f + lineW, rowY - 10f, cardX + 32f + lineW, rowY + 2f);
                        using var cursorPaint = new SKPaint { IsAntialias = true, Color = accentMint };
                        canvas.DrawRoundRect(cursorRect, 1f, 1f, cursorPaint);
                    }
                }

                rowY += lineHeight;
            }

            if (revealedCount == 0)
            {
                using var waitPaint = new SKPaint { IsAntialias = true, Color = accentAmber };
                string waitTxt = TruncateToWidth("正在解析画面文本…", fontSmall, Math.Max(24f, cardW - 28f));
                canvas.DrawText(waitTxt, cardX + 14f, rowY, SKTextAlign.Left, fontSmall, waitPaint);
            }

            canvas.Restore();
        }

        // =====================================================================
        // Legacy ShowOcrResult ~30fps Animated Renderer
        // =====================================================================

        private static void RenderLegacyHudCore(
            SKCanvas canvas,
            int winX,
            int winY,
            int winW,
            int winH,
            HudSnapshot snap,
            long animMs,
            SKFont fontRegular,
            SKFont fontBold,
            SKFont fontSmall)
        {
            var roi = snap.RoiRect;
            float roiL = roi.Left - winX;
            float roiT = roi.Top - winY;
            float roiR = roiL + roi.Width;
            float roiB = roiT + roi.Height;
            var roiSkRect = new SKRect(roiL, roiT, roiR, roiB);

            SKColor accent = snap.Tone switch
            {
                OcrVisualTone.Success => new SKColor(16, 185, 129),
                OcrVisualTone.Warning => new SKColor(245, 158, 11),
                OcrVisualTone.Error => new SKColor(239, 68, 68),
                _ => new SKColor(56, 189, 248)
            };
            double pulse01 = 0.5 + 0.5 * Math.Sin(animMs * 0.0065);

            // 1. Animated ROI outer halo + marching dashed viewfinder frame
            using (var haloPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 4.8f,
                Color = accent.WithAlpha((byte)(30 + pulse01 * 28))
            })
            {
                canvas.DrawRoundRect(roiSkRect, 6f, 6f, haloPaint);
            }

            float dashOffset = -(animMs * 0.04f) % 11f;
            using (var dashEffect = SKPathEffect.CreateDash([7f, 4f], dashOffset))
            using (var borderPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.5f,
                Color = accent.WithAlpha((byte)(185 + pulse01 * 55)),
                PathEffect = dashEffect
            })
            {
                canvas.DrawRoundRect(roiSkRect, 5f, 5f, borderPaint);
            }

            if (snap.Tone == OcrVisualTone.Scan && roiSkRect.Height > 20f && roiSkRect.Width > 20f)
            {
                DrawLaserScanBeam(canvas, roiSkRect, animMs, accent, new SKColor(110, 231, 183));
            }

            // 2. Crisp L-shaped viewfinder corner brackets
            float bracket = Math.Min(16f, Math.Min(roi.Width, roi.Height) * 0.22f);
            DrawCornerBrackets(canvas, roiSkRect, bracket, 2.8f, accent);

            var placedPills = new List<SKRect>(snap.Boxes.Count + 2);

            // 3. Floating Top Stage HUD Header Pill
            string metaText = $"{snap.TotalLineCount} 项 · {snap.ElapsedMs}ms";
            string titleText = $"OCR · {TruncateText(snap.StageLabel, 22)}";
            string verdictText = string.IsNullOrWhiteSpace(snap.VerdictText) ? string.Empty : TruncateText(snap.VerdictText!, 24);

            float titleW = fontBold.MeasureText(titleText);
            float metaW = fontSmall.MeasureText(metaText);
            float verdictW = string.IsNullOrEmpty(verdictText) ? 0f : fontBold.MeasureText(verdictText) + 16f;
            float pillH = 26f;
            float maxPillW = Math.Max(60f, winW - 12f);
            float pillW = Math.Min(maxPillW, 22f + titleW + 10f + metaW + (verdictW > 0 ? verdictW + 10f : 0f) + 12f);
            float headerX = Math.Clamp(roiL, 6f, Math.Max(6f, winW - pillW - 6f));
            float headerY = Math.Max(6f, roiT - pillH - 8f);
            var headerRect = new SKRect(headerX, headerY, headerX + pillW, headerY + pillH);
            placedPills.Add(headerRect);

            DrawFrostedPill(canvas, headerRect, 7f, new SKColor(15, 23, 42, 232), accent.WithAlpha(185), 1.15f);

            using (var dotGlow = new SKPaint { IsAntialias = true, Color = accent.WithAlpha((byte)(70 + pulse01 * 90)) })
            using (var dotCore = new SKPaint { IsAntialias = true, Color = accent })
            {
                float dotCx = headerX + 12f;
                float dotCy = headerY + pillH * 0.5f;
                canvas.DrawCircle(dotCx, dotCy, 5.5f, dotGlow);
                canvas.DrawCircle(dotCx, dotCy, 3.2f, dotCore);
            }

            canvas.Save();
            canvas.ClipRect(new SKRect(headerX + 4f, headerY, headerX + pillW - 4f, headerY + pillH));

            float textBaseY = headerY + 17.2f;
            float curX = headerX + 22f;
            using (var whiteText = new SKPaint { IsAntialias = true, Color = new SKColor(248, 250, 252) })
            using (var mutedText = new SKPaint { IsAntialias = true, Color = new SKColor(148, 163, 184) })
            {
                canvas.DrawText(titleText, curX, textBaseY, SKTextAlign.Left, fontBold, whiteText);
                curX += titleW + 10f;
                if (curX < headerX + pillW - 6f)
                {
                    canvas.DrawText(metaText, curX, textBaseY - 0.3f, SKTextAlign.Left, fontSmall, mutedText);
                }
                curX += metaW + 10f;

                if (!string.IsNullOrEmpty(verdictText) && curX + verdictW <= headerX + pillW - 4f)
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

            canvas.Restore();

            // 3.5 Optional WeChat layout partition guide lines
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

                    using var zoneFill = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Fill,
                        Color = new SKColor(56, 189, 248, 14)
                    };
                    canvas.DrawRect(new SKRect(gx, roiT + 1f, roiR - 1f, gy), zoneFill);
                }
            }

            // 4. OCR bounding boxes + anti-overlapping pills
            DrawOcrBoxesAndPills(canvas, winX, winY, winW, winH, snap.Boxes, animMs, pulse01, fontRegular, fontBold, fontSmall, placedPills);
        }

        private static void DrawOcrBoxesAndPills(
            SKCanvas canvas,
            int winX,
            int winY,
            int winW,
            int winH,
            IReadOnlyList<OcrVisualBox> boxes,
            long sinceBoxesMs,
            double pulse01,
            SKFont fontRegular,
            SKFont fontBold,
            SKFont fontSmall,
            List<SKRect> placedPills)
        {
            var orderedBoxes = boxes
                .Where(b => b is not null)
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
                    ? new SKColor(16, 185, 129)
                    : box.IsWarning
                        ? new SKColor(245, 158, 11)
                        : new SKColor(56, 189, 248);

                if (box.IsMatched || box.IsWarning)
                {
                    using var glow = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 5.5f + (float)(pulse01 * 1.6),
                        Color = boxColor.WithAlpha((byte)(52 + pulse01 * 52))
                    };
                    canvas.DrawRoundRect(rect, 4f, 4f, glow);
                }

                using (var fill = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Fill,
                    Color = boxColor.WithAlpha(box.IsMatched || box.IsWarning ? (byte)(38 + pulse01 * 18) : (byte)22)
                })
                using (var stroke = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = box.IsMatched || box.IsWarning ? 2.2f : 1.3f,
                    Color = boxColor.WithAlpha(box.IsMatched || box.IsWarning ? (byte)245 : (byte)210)
                })
                {
                    canvas.DrawRoundRect(rect, 3.5f, 3.5f, fill);
                    canvas.DrawRoundRect(rect, 3.5f, 3.5f, stroke);
                }

                if (box.IsMatched || box.IsWarning)
                {
                    float cx = rect.MidX;
                    float cy = rect.MidY;
                    using var pin = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 1.4f,
                        Color = boxColor.WithAlpha(225)
                    };
                    canvas.DrawLine(cx - 6f, cy, cx + 6f, cy, pin);
                    canvas.DrawLine(cx, cy - 6f, cx, cy + 6f, pin);
                }
            }

            var labelOrder = orderedBoxes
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
                    ? (string.IsNullOrWhiteSpace(box.Tag) ? "命中 · " : $"{TruncateText(box.Tag, 16)} · ")
                    : box.IsWarning
                        ? (string.IsNullOrWhiteSpace(box.Tag) ? "提示 · " : $"{TruncateText(box.Tag, 16)} · ")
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
                    ? new SKColor(52, 211, 153)
                    : box.Confidence >= 0.65f
                        ? new SKColor(56, 189, 248)
                        : new SKColor(251, 191, 36);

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
            _ = sinceBoxesMs;
        }

        private static void DrawCornerBrackets(SKCanvas canvas, SKRect rect, float bracket, float strokeWidth, SKColor color)
        {
            using var cornerPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = strokeWidth,
                StrokeCap = SKStrokeCap.Round,
                Color = color
            };
            // Top-Left
            canvas.DrawLine(rect.Left, rect.Top + bracket, rect.Left, rect.Top, cornerPaint);
            canvas.DrawLine(rect.Left, rect.Top, rect.Left + bracket, rect.Top, cornerPaint);
            // Top-Right
            canvas.DrawLine(rect.Right - bracket, rect.Top, rect.Right, rect.Top, cornerPaint);
            canvas.DrawLine(rect.Right, rect.Top, rect.Right, rect.Top + bracket, cornerPaint);
            // Bottom-Left
            canvas.DrawLine(rect.Left, rect.Bottom - bracket, rect.Left, rect.Bottom, cornerPaint);
            canvas.DrawLine(rect.Left, rect.Bottom, rect.Left + bracket, rect.Bottom, cornerPaint);
            // Bottom-Right
            canvas.DrawLine(rect.Right - bracket, rect.Bottom, rect.Right, rect.Bottom, cornerPaint);
            canvas.DrawLine(rect.Right, rect.Bottom, rect.Right, rect.Bottom - bracket, cornerPaint);
        }

        private static SKRect FindNonOverlappingTargetPillRect(
            SKRect target,
            float pillW,
            float pillH,
            int winW,
            int winH,
            List<SKRect> placed)
        {
            float clampedX = Math.Clamp(target.Left, 6f, Math.Max(6f, winW - pillW - 6f));
            SKRect[] candidates =
            [
                new SKRect(clampedX, target.Top - pillH - 6f, clampedX + pillW, target.Top - 6f),
                new SKRect(clampedX, target.Top + 6f, clampedX + pillW, target.Top + 6f + pillH),
                new SKRect(clampedX, target.Bottom + 6f, clampedX + pillW, target.Bottom + 6f + pillH),
                new SKRect(clampedX, Math.Max(42f, target.Bottom - pillH - 6f), clampedX + pillW, Math.Max(42f + pillH, target.Bottom - 6f))
            ];

            foreach (var c in candidates)
            {
                if (c.Left >= 4f && c.Top >= 4f && c.Right <= winW - 4f && c.Bottom <= winH - 4f && !OverlapsAny(c, placed))
                {
                    return c;
                }
            }

            float fallbackY = Math.Clamp(target.Top + 6f, 44f, Math.Max(44f, winH - pillH - 6f));
            return new SKRect(clampedX, fallbackY, clampedX + pillW, fallbackY + pillH);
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

        internal static string TruncateText(string? s, int maxTextElements)
        {
            string clean = SanitizeAndNormalize(s);
            if (clean.Length == 0) return string.Empty;
            if (maxTextElements <= 0) return "…";

            var enumerator = StringInfo.GetTextElementEnumerator(clean);
            int count = 0;
            while (enumerator.MoveNext())
            {
                if (count == maxTextElements)
                {
                    int cutIdx = enumerator.ElementIndex;
                    return cutIdx <= 0 ? "…" : string.Concat(clean.AsSpan(0, cutIdx), "…");
                }
                count++;
            }
            return clean;
        }

        internal static string TruncateToWidth(string? s, SKFont font, float maxWidthPx)
        {
            string clean = SanitizeAndNormalize(s);
            if (clean.Length == 0 || maxWidthPx <= 0f) return string.Empty;
            if (font.MeasureText(clean) <= maxWidthPx) return clean;

            var ends = new List<int>(clean.Length);
            var enumerator = StringInfo.GetTextElementEnumerator(clean);
            while (enumerator.MoveNext())
            {
                ends.Add(enumerator.ElementIndex + enumerator.GetTextElement().Length);
            }

            if (ends.Count == 0) return string.Empty;

            int lo = 0;
            int hi = ends.Count - 1;
            int bestEnd = 0;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) / 2);
                int endIdx = ends[mid];
                string candidate = string.Concat(clean.AsSpan(0, endIdx), "…");
                if (font.MeasureText(candidate) <= maxWidthPx)
                {
                    bestEnd = endIdx;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return bestEnd <= 0 ? "…" : string.Concat(clean.AsSpan(0, bestEnd), "…");
        }

        private static string SanitizeAndNormalize(string? s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            string clean = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (clean.Length == 0) return string.Empty;

            bool hasSurrogate = false;
            foreach (char c in clean)
            {
                if (char.IsSurrogate(c))
                {
                    hasSurrogate = true;
                    break;
                }
            }
            if (!hasSurrogate) return clean;

            var sb = new StringBuilder(clean.Length);
            for (int i = 0; i < clean.Length; i++)
            {
                char c = clean[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < clean.Length && char.IsLowSurrogate(clean[i + 1]))
                    {
                        sb.Append(c);
                        sb.Append(clean[i + 1]);
                        i++;
                    }
                }
                else if (!char.IsLowSurrogate(c))
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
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
