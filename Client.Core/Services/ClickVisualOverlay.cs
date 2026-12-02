using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Client.Services
{
    /// <summary>
    /// Lightweight click-through Win32 layered overlay powered by SkiaSharp that flashes a pulsing
    /// dual-ripple target reticle + rotating outer arc brackets + frosted action label pill at every
    /// automated screen click (WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE).
    /// Completely transparent to WindowFromPoint &amp; SendInput, never steals focus, works across
    /// multi-monitor setups, and supports synchronous zero-occlusion hiding before OCR captures.
    /// </summary>
    internal static class ClickVisualOverlay
    {
        private const int ReticleHalf = 64;
        private const int CanvasWidth = 340;
        private const int CanvasHeight = 128;
        private const int AnimationMs = 1150;
        private const int FrameIntervalMs = 28;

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
        private const string WindowClassName = "WeixinOrcClickOverlayClass";

        private sealed record FlashRequest(
            int ScreenX,
            int ScreenY,
            bool IsWarning,
            string? Label,
            long TimestampMs);

        private static readonly ConcurrentQueue<ManualResetEventSlim> SyncHideAcks = new();
        private static readonly AutoResetEvent WakeSignal = new(false);
        private static readonly ManualResetEventSlim WindowReadySignal = new(false);
        private static readonly object StateLock = new();
        private static readonly object StartLock = new();
        private static bool _started;
        private static volatile bool _isEnabled = true;
        private static volatile bool _isCurrentlyVisible;
        private static volatile bool _hasPendingShow;
        private static volatile bool _isRendering;
        private static FlashRequest? _activeRequest;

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
                        _activeRequest = null;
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
        internal static bool HasPendingOrVisible
        {
            get
            {
                lock (StateLock)
                {
                    return _isCurrentlyVisible || _hasPendingShow || _isRendering || _activeRequest is not null;
                }
            }
        }

        internal static void FlashAt(int screenX, int screenY, bool isWarning = false, string? label = null)
        {
            if (!IsEnabled) return;
            EnsureThreadStarted();
            lock (StateLock)
            {
                if (!IsEnabled) return;
                _activeRequest = new FlashRequest(screenX, screenY, isWarning, label, Environment.TickCount64);
                _hasPendingShow = true;
            }
            WakeSignal.Set();
        }

        /// <summary>
        /// Immediately hides BOTH ClickVisualOverlay and OcrVisualOverlay before screen capture so no
        /// visual indicator ever obscures OCR text.
        /// </summary>
        internal static void HideImmediately()
        {
            OcrVisualOverlay.HideAllOverlaysForCapture();
        }

        internal static ManualResetEventSlim? RequestSynchronousHide()
        {
            bool needHide;
            lock (StateLock)
            {
                needHide = _started && (_isCurrentlyVisible || _hasPendingShow || _isRendering || _activeRequest is not null);
                _activeRequest = null;
                _hasPendingShow = false;
            }
            if (!needHide) return null;
            var ack = new ManualResetEventSlim(false);
            SyncHideAcks.Enqueue(ack);
            WakeSignal.Set();
            return ack;
        }

        internal static void WarmUp() => EnsureThreadStarted();

        /// <summary>
        /// Deterministic offscreen frame renderer for unit testing &amp; visual proof generation,
        /// delegating directly to the same SkiaSharp rendering pipeline used by UpdateLayeredWindow.
        /// </summary>
        internal static byte[] RenderFlashFrameToBgra(
            int screenX,
            int screenY,
            bool isWarning,
            string? label,
            double progress,
            out int width,
            out int height)
        {
            width = CanvasWidth;
            height = CanvasHeight;
            double clamped = Math.Clamp(progress, 0.0, 1.0);
            byte[] pixels = new byte[CanvasWidth * CanvasHeight * 4];
            var imgInfo = new SKImageInfo(CanvasWidth, CanvasHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(imgInfo);
            using var canvas = new SKCanvas(bitmap);
            using var tfLabel = SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Bold);
            using var tfCoord = SKTypeface.FromFamilyName("Consolas", SKFontStyle.Normal);
            using var fontLabel = new SKFont(tfLabel, 11.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };
            using var fontCoord = new SKFont(tfCoord, 10.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };

            var req = new FlashRequest(screenX, screenY, isWarning, label, 0);
            RenderFrame(canvas, bitmap, pixels, clamped, req, fontLabel, fontCoord);
            return pixels;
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
                        Name = "ClickVisualOverlayThread"
                    };
                    t.SetApartmentState(ApartmentState.STA);
                    t.Start();
                }
            }
            WindowReadySignal.Wait(80);
        }

        private static void OverlayLoop()
        {
            nint hwnd = CreateOverlayWindow();
            WindowReadySignal.Set();
            if (hwnd == nint.Zero) return;

            byte[] pixels = new byte[CanvasWidth * CanvasHeight * 4];
            var imgInfo = new SKImageInfo(CanvasWidth, CanvasHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(imgInfo);
            using var canvas = new SKCanvas(bitmap);
            using var tfLabel = SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Bold);
            using var tfCoord = SKTypeface.FromFamilyName("Consolas", SKFontStyle.Normal);
            using var fontLabel = new SKFont(tfLabel, 11.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };
            using var fontCoord = new SKFont(tfCoord, 10.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };

            while (true)
            {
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

                FlashRequest? active = null;
                long now = Environment.TickCount64;
                lock (StateLock)
                {
                    _hasPendingShow = false;
                    if (!IsEnabled)
                    {
                        _activeRequest = null;
                    }
                    else if (_activeRequest is not null)
                    {
                        long elapsed = now - _activeRequest.TimestampMs;
                        if (elapsed >= AnimationMs)
                        {
                            _activeRequest = null;
                        }
                        else
                        {
                            active = _activeRequest;
                            _isRendering = true;
                        }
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
                    if (SyncHideAcks.IsEmpty)
                    {
                        WakeSignal.WaitOne(450);
                    }
                    continue;
                }

                try
                {
                    long elapsed = Math.Max(0, now - active.TimestampMs);
                    double progress = Math.Clamp(elapsed / (double)AnimationMs, 0.0, 1.0);
                    RenderFrame(canvas, bitmap, pixels, progress, active, fontLabel, fontCoord);

                    bool abortPresent;
                    lock (StateLock)
                    {
                        abortPresent = !IsEnabled || !ReferenceEquals(_activeRequest, active);
                        if (abortPresent)
                        {
                            _isRendering = false;
                        }
                    }

                    if (!abortPresent)
                    {
                        PresentLayeredBitmap(hwnd, active.ScreenX - ReticleHalf, active.ScreenY - ReticleHalf, pixels);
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
                catch (Exception ex)
                {
                    Trace.WriteLine($"[ClickVisualOverlay] Render exception: {ex.Message}");
                    lock (StateLock)
                    {
                        if (ReferenceEquals(_activeRequest, active))
                        {
                            _activeRequest = null;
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
            }
        }

        private static void RenderFrame(
            SKCanvas canvas,
            SKBitmap bitmap,
            byte[] bgra,
            double t,
            FlashRequest req,
            SKFont fontLabel,
            SKFont fontCoord)
        {
            canvas.Clear(SKColors.Transparent);

            SKColor accent = req.IsWarning
                ? new SKColor(239, 68, 68)   // Coral red (blocked / warning)
                : new SKColor(16, 185, 129); // Emerald (clean hit)
            SKColor secondary = req.IsWarning
                ? new SKColor(251, 191, 36)  // Amber secondary
                : new SKColor(56, 189, 248); // Electric sky cyan secondary (cohesive with OcrVisualOverlay)

            double fade = t < 0.45 ? 1.0 : Math.Pow(1.0 - (t - 0.45) / 0.55, 1.35);
            byte Alpha(double a) => (byte)Math.Clamp((int)Math.Round(a * fade * 255.0), 0, 255);

            float cx = ReticleHalf;
            float cy = ReticleHalf;
            double p1 = Math.Min(1.0, t * 1.35);
            float rippleR1 = 12f + (float)(p1 * 38.0);

            // 1. Primary soft radial fill + expanding primary shockwave ripple
            using (var fillPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = accent.WithAlpha(Alpha(0.14)) })
            using (var ripplePaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.6f, Color = accent.WithAlpha(Alpha(0.90 * (1.0 - Math.Min(1.0, t * 1.12)))) })
            {
                canvas.DrawCircle(cx, cy, rippleR1, fillPaint);
                canvas.DrawCircle(cx, cy, rippleR1, ripplePaint);
            }

            // 1b. Secondary staggered shockwave ripple for layered kinetic depth
            if (t > 0.14)
            {
                double t2 = Math.Clamp((t - 0.14) / 0.86, 0.0, 1.0);
                float rippleR2 = 10f + (float)(Math.Min(1.0, t2 * 1.25) * 34.0);
                using var ripple2Paint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.8f,
                    Color = secondary.WithAlpha(Alpha(0.82 * (1.0 - t2)))
                };
                canvas.DrawCircle(cx, cy, rippleR2, ripple2Paint);
            }

            // 2. Rotating / pulsing outer arc brackets around the inner reticle
            float arcRadius = 17.5f + (float)(Math.Sin(t * Math.PI * 3.0) * 1.6);
            var arcBounds = new SKRect(cx - arcRadius, cy - arcRadius, cx + arcRadius, cy + arcRadius);
            float baseAngle = (float)(t * 110.0);
            using (var arcPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.0f,
                StrokeCap = SKStrokeCap.Round,
                Color = secondary.WithAlpha(Alpha(0.88))
            })
            {
                for (int i = 0; i < 4; i++)
                {
                    canvas.DrawArc(arcBounds, baseAngle + i * 90f, 38f, false, arcPaint);
                }
            }

            // 3. Steady inner target circle + precision crosshair ticks + center beacon
            using (var ringPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.0f, Color = accent.WithAlpha(Alpha(0.96)) })
            using (var tickPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, StrokeCap = SKStrokeCap.Round, Color = accent.WithAlpha(Alpha(0.92)) })
            using (var dotPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = accent.WithAlpha(Alpha(1.0)) })
            using (var whiteRing = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, Color = new SKColor(255, 255, 255, Alpha(0.92)) })
            {
                canvas.DrawCircle(cx, cy, 12f, ringPaint);
                canvas.DrawLine(cx, cy - 22f, cx, cy - 6f, tickPaint);
                canvas.DrawLine(cx, cy + 6f, cx, cy + 22f, tickPaint);
                canvas.DrawLine(cx - 22f, cy, cx - 6f, cy, tickPaint);
                canvas.DrawLine(cx + 6f, cy, cx + 22f, cy, tickPaint);
                canvas.DrawCircle(cx, cy, 3.8f, dotPaint);
                canvas.DrawCircle(cx, cy, 3.8f, whiteRing);
            }

            // 4. Sleek frosted dark callout pill right beside the reticle showing action label & coordinates
            string rawLabel = string.IsNullOrWhiteSpace(req.Label) ? (req.IsWarning ? "受阻点击" : "自动点击") : req.Label!;
            string coordTxt = $"({req.ScreenX}, {req.ScreenY})";

            float w2 = fontCoord.MeasureText(coordTxt);
            float iconOffset = 12f;
            float maxPillW = CanvasWidth - (cx + 28f) - 4f;
            float maxLabelW = Math.Max(40f, maxPillW - (10f + iconOffset + 7f + w2 + 10f));
            string candidate = OcrVisualOverlay.TruncateText(rawLabel, 15);
            if (string.IsNullOrEmpty(candidate))
            {
                candidate = req.IsWarning ? "受阻点击" : "自动点击";
            }
            string mainTxt = OcrVisualOverlay.TruncateToWidth(candidate, fontLabel, maxLabelW);

            float w1 = fontLabel.MeasureText(mainTxt);
            float pillW = Math.Min(maxPillW, 10f + iconOffset + w1 + 7f + w2 + 10f);
            float pillH = 24f;
            float pillX = cx + 26f;
            float pillY = cy - pillH * 0.5f;

            if (pillW > 54f)
            {
                var pillRect = new SKRect(pillX, pillY, pillX + pillW, pillY + pillH);
                var shadowRect = new SKRect(pillX, pillY + 1.5f, pillX + pillW, pillY + pillH + 2.5f);

                using (var linePaint = new SKPaint { IsAntialias = true, StrokeWidth = 1.4f, Color = secondary.WithAlpha(Alpha(0.80)) })
                {
                    canvas.DrawLine(cx + 13f, cy, pillX, cy, linePaint);
                }
                using (var shadow = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, Alpha(0.35)) })
                using (var bg = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = new SKColor(11, 18, 34, Alpha(0.92)) })
                using (var rim = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.25f, Color = accent.WithAlpha(Alpha(0.90)) })
                {
                    canvas.DrawRoundRect(shadowRect, 6f, 6f, shadow);
                    canvas.DrawRoundRect(pillRect, 6f, 6f, bg);
                    canvas.DrawRoundRect(pillRect, 6f, 6f, rim);
                }

                canvas.Save();
                canvas.ClipRect(new SKRect(pillX + 4f, pillY, pillX + pillW - 4f, pillY + pillH));

                // Vector icon (play triangle or warning exclamation) to avoid missing-glyph tofu boxes
                float ix = pillX + 11f;
                float iy = pillY + pillH * 0.5f;
                using (var iconPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = accent.WithAlpha(Alpha(1.0)) })
                using (var iconPath = new SKPath())
                {
                    if (req.IsWarning)
                    {
                        iconPath.MoveTo(ix, iy - 4.5f);
                        iconPath.LineTo(ix + 4.5f, iy + 4.0f);
                        iconPath.LineTo(ix - 4.5f, iy + 4.0f);
                        iconPath.Close();
                    }
                    else
                    {
                        iconPath.MoveTo(ix - 3.0f, iy - 4.0f);
                        iconPath.LineTo(ix + 4.0f, iy);
                        iconPath.LineTo(ix - 3.0f, iy + 4.0f);
                        iconPath.Close();
                    }
                    canvas.DrawPath(iconPath, iconPaint);
                }

                using (var txtPaint = new SKPaint { IsAntialias = true, Color = new SKColor(248, 250, 252, Alpha(1.0)) })
                using (var coordPaint = new SKPaint { IsAntialias = true, Color = req.IsWarning ? new SKColor(252, 165, 165, Alpha(0.95)) : new SKColor(125, 211, 252, Alpha(0.95)) })
                {
                    float ty = pillY + 16f;
                    float textX = pillX + 9f + iconOffset;
                    canvas.DrawText(mainTxt, textX, ty, SKTextAlign.Left, fontLabel, txtPaint);
                    canvas.DrawText(coordTxt, textX + w1 + 6f, ty - 0.3f, SKTextAlign.Left, fontCoord, coordPaint);
                }
                canvas.Restore();
            }

            Marshal.Copy(bitmap.GetPixels(), bgra, 0, bgra.Length);
        }

        private static void PumpMessages()
        {
            while (PeekMessage(out var msg, nint.Zero, 0, 0, PM_REMOVE))
            {
                _ = TranslateMessage(ref msg);
                _ = DispatchMessage(ref msg);
            }
        }

        private static void PresentLayeredBitmap(nint hwnd, int x, int y, byte[] bgraPixels)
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
                        biWidth = CanvasWidth,
                        biHeight = -CanvasHeight,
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
                var sz = new SIZE { cx = CanvasWidth, cy = CanvasHeight };
                var ptSrc = new POINT { X = 0, Y = 0 };
                var blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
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
                0, 0, CanvasWidth, CanvasHeight,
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
