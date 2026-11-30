using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Client.Services
{
    /// <summary>
    /// Lightweight click-through Win32 layered overlay powered by SkiaSharp that flashes a pulsing
    /// target reticle + frosted action label pill (operation name &amp; screen coordinates) at every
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
        private const int FrameIntervalMs = 26;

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
            long TimestampMs,
            bool ClearOnly = false,
            ManualResetEventSlim? HideAck = null);

        private static readonly ConcurrentQueue<FlashRequest> Queue = new();
        private static readonly AutoResetEvent WakeSignal = new(false);
        private static readonly object StartLock = new();
        private static bool _started;
        private static volatile bool _isCurrentlyVisible;

        internal static bool IsEnabled { get; set; } = true;
        internal static bool IsVisible => _isCurrentlyVisible;

        internal static void FlashAt(int screenX, int screenY, bool isWarning = false, string? label = null)
        {
            if (!IsEnabled) return;
            EnsureThreadStarted();
            Queue.Enqueue(new FlashRequest(screenX, screenY, isWarning, label, Environment.TickCount64));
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
            if (!_started || !_isCurrentlyVisible) return null;
            var ack = new ManualResetEventSlim(false);
            Queue.Enqueue(new FlashRequest(0, 0, false, null, Environment.TickCount64, ClearOnly: true, HideAck: ack));
            WakeSignal.Set();
            return ack;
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
                    Name = "ClickVisualOverlayThread"
                };
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
            }
        }

        private static void OverlayLoop()
        {
            nint hwnd = CreateOverlayWindow();
            if (hwnd == nint.Zero) return;

            byte[] pixels = new byte[CanvasWidth * CanvasHeight * 4];
            var imgInfo = new SKImageInfo(CanvasWidth, CanvasHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(imgInfo);
            using var canvas = new SKCanvas(bitmap);
            using var fontLabel = new SKFont(SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Bold), 11.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };
            using var fontCoord = new SKFont(SKTypeface.FromFamilyName("Consolas", SKFontStyle.Normal), 10.5f) { Subpixel = true, Edging = SKFontEdging.Antialias };

            FlashRequest? active = null;

            while (true)
            {
                while (Queue.TryDequeue(out var next))
                {
                    if (next.ClearOnly)
                    {
                        active = null;
                        _ = ShowWindow(hwnd, SW_HIDE);
                        _isCurrentlyVisible = false;
                        next.HideAck?.Set();
                    }
                    else
                    {
                        active = next;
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
                    WakeSignal.WaitOne(450);
                    continue;
                }

                long elapsed = Environment.TickCount64 - active.TimestampMs;
                if (elapsed >= AnimationMs)
                {
                    active = null;
                    _ = ShowWindow(hwnd, SW_HIDE);
                    _isCurrentlyVisible = false;
                    continue;
                }

                double progress = Math.Clamp(elapsed / (double)AnimationMs, 0.0, 1.0);
                RenderFrame(canvas, bitmap, pixels, progress, active, fontLabel, fontCoord);
                PresentLayeredBitmap(hwnd, active.ScreenX - ReticleHalf, active.ScreenY - ReticleHalf, pixels);
                if (!_isCurrentlyVisible)
                {
                    _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                    _isCurrentlyVisible = true;
                }

                PumpMessages();
                WakeSignal.WaitOne(FrameIntervalMs);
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

            double fade = t < 0.45 ? 1.0 : Math.Pow(1.0 - (t - 0.45) / 0.55, 1.35);
            byte alpha(double a) => (byte)Math.Clamp((int)Math.Round(a * fade * 255.0), 0, 255);

            float cx = ReticleHalf;
            float cy = ReticleHalf;
            float rippleR = 13f + (float)(Math.Min(1.0, t * 1.35) * 34.0);

            // 1. Soft radial fill + expanding outer ripple ring
            using (var fillPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = accent.WithAlpha(alpha(0.14)) })
            using (var ripplePaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.4f, Color = accent.WithAlpha(alpha(0.88 * (1.0 - Math.Min(1.0, t * 1.15)))) })
            {
                canvas.DrawCircle(cx, cy, rippleR, fillPaint);
                canvas.DrawCircle(cx, cy, rippleR, ripplePaint);
            }

            // 2. Steady inner target circle + precision crosshair ticks
            using (var ringPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.0f, Color = accent.WithAlpha(alpha(0.95)) })
            using (var tickPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, StrokeCap = SKStrokeCap.Round, Color = accent.WithAlpha(alpha(0.92)) })
            using (var dotPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = accent.WithAlpha(alpha(1.0)) })
            using (var whiteRing = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, Color = new SKColor(255, 255, 255, alpha(0.9)) })
            {
                canvas.DrawCircle(cx, cy, 12f, ringPaint);
                canvas.DrawLine(cx, cy - 21f, cx, cy - 6f, tickPaint);
                canvas.DrawLine(cx, cy + 6f, cx, cy + 21f, tickPaint);
                canvas.DrawLine(cx - 21f, cy, cx - 6f, cy, tickPaint);
                canvas.DrawLine(cx + 6f, cy, cx + 21f, cy, tickPaint);
                canvas.DrawCircle(cx, cy, 3.6f, dotPaint);
                canvas.DrawCircle(cx, cy, 3.6f, whiteRing);
            }

            // 3. Sleek frosted dark callout pill right beside the reticle showing action label & coordinates
            string cleanLabel = string.IsNullOrWhiteSpace(req.Label) ? (req.IsWarning ? "受阻点击" : "自动点击") : req.Label.Trim();
            if (cleanLabel.Length > 15) cleanLabel = cleanLabel[..15] + "…";
            string mainTxt = (req.IsWarning ? "⚠ " : "▸ ") + cleanLabel;
            string coordTxt = $"({req.ScreenX}, {req.ScreenY})";

            float w1 = fontLabel.MeasureText(mainTxt);
            float w2 = fontCoord.MeasureText(coordTxt);
            float pillW = Math.Min(CanvasWidth - (cx + 28f) - 4f, 12f + w1 + 7f + w2 + 10f);
            float pillH = 24f;
            float pillX = cx + 26f;
            float pillY = cy - pillH * 0.5f;

            if (pillW > 54f)
            {
                var pillRect = new SKRect(pillX, pillY, pillX + pillW, pillY + pillH);
                var shadowRect = new SKRect(pillX, pillY + 1.5f, pillX + pillW, pillY + pillH + 2.5f);

                // Connector leader line from reticle to pill
                using (var linePaint = new SKPaint { IsAntialias = true, StrokeWidth = 1.4f, Color = accent.WithAlpha(alpha(0.75)) })
                {
                    canvas.DrawLine(cx + 13f, cy, pillX, cy, linePaint);
                }
                using (var shadow = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, alpha(0.32)) })
                using (var bg = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = new SKColor(15, 23, 42, alpha(0.92)) })
                using (var rim = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, Color = accent.WithAlpha(alpha(0.88)) })
                {
                    canvas.DrawRoundRect(shadowRect, 6f, 6f, shadow);
                    canvas.DrawRoundRect(pillRect, 6f, 6f, bg);
                    canvas.DrawRoundRect(pillRect, 6f, 6f, rim);
                }

                canvas.Save();
                canvas.ClipRect(new SKRect(pillX + 4f, pillY, pillX + pillW - 4f, pillY + pillH));
                using (var txtPaint = new SKPaint { IsAntialias = true, Color = new SKColor(248, 250, 252, alpha(1.0)) })
                using (var coordPaint = new SKPaint { IsAntialias = true, Color = req.IsWarning ? new SKColor(252, 165, 165, alpha(0.95)) : new SKColor(110, 231, 183, alpha(0.95)) })
                {
                    float ty = pillY + 16f;
                    canvas.DrawText(mainTxt, pillX + 9f, ty, SKTextAlign.Left, fontLabel, txtPaint);
                    canvas.DrawText(coordTxt, pillX + 9f + w1 + 6f, ty - 0.3f, SKTextAlign.Left, fontCoord, coordPaint);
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
