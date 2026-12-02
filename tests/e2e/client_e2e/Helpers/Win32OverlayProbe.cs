using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Client.Models;
using Client.Services;
using NUnit.Framework;
using Windows.Graphics.Imaging;

namespace ClientE2E.Tests.Helpers;

internal static class ClientE2EDpiInitializer
{
    private static readonly nint DpiAwarenessContextPerMonitorAwareV2 = new(-4);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(nint value);

    [ModuleInitializer]
    internal static void Initialize()
    {
        try
        {
            _ = SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
        }
        catch
        {
        }
    }
}

public sealed record ObservedWindowInfo(
    nint Hwnd,
    string ClassName,
    nint ExStyle,
    int Left,
    int Top,
    int Right,
    int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>
/// Independent Win32 P/Invoke probe + solid-color backdrop window + strict reflection adapter
/// for verifying R3 animated click-through overlays and zero-occlusion screen captures.
/// </summary>
public static class Win32OverlayProbe
{
    public const string OcrHudWindowClass = "WeixinOrcOcrHudOverlayClass";
    public const string ClickOverlayWindowClass = "WeixinOrcClickOverlayClass";

    public const long WS_EX_TOPMOST = 0x00000008L;
    public const long WS_EX_TRANSPARENT = 0x00000020L;
    public const long WS_EX_TOOLWINDOW = 0x00000080L;
    public const long WS_EX_LAYERED = 0x00080000L;
    public const long WS_EX_NOACTIVATE = 0x08000000L;

    private const int GWL_EXSTYLE = -20;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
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

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr64(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern nint WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    public static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(nint hdcDest, int x, int y, int cx, int cy, nint hdcSrc, int x1, int y1, uint rop);

    [DllImport("dwmapi.dll")]
    public static extern int DwmFlush();

    public static List<ObservedWindowInfo> FindVisibleWindowsByClass(string className)
    {
        var found = new List<ObservedWindowInfo>();
        var sb = new StringBuilder(256);

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            sb.Clear();
            _ = GetClassNameW(hWnd, sb, sb.Capacity);
            if (!string.Equals(sb.ToString(), className, StringComparison.Ordinal)) return true;

            nint exStyle = GetWindowLongPtr64(hWnd, GWL_EXSTYLE);
            GetWindowRect(hWnd, out RECT r);
            found.Add(new ObservedWindowInfo(hWnd, sb.ToString(), exStyle, r.Left, r.Top, r.Right, r.Bottom));
            return true;
        }, 0);

        return found;
    }

    public static void AssertClickThroughTopmostNoActivateStyles(ObservedWindowInfo win)
    {
        long ex = win.ExStyle.ToInt64();
        long required = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
        Assert.That(
            (ex & required) == required,
            Is.True,
            $"Window {win.ClassName} (0x{win.Hwnd:X}) missing required WS_EX flags. Actual=0x{ex:X}, Required=0x{required:X}");
    }

    /// <summary>
    /// Raw BitBlt screen capture WITHOUT hiding overlays, used to observe actual rendered overlay animation frames.
    /// Always checks handle creation and BitBlt return value; throws Win32Exception instead of returning zeros on failure.
    /// </summary>
    public static byte[] CaptureRawScreenRectBgra(int left, int top, int width, int height)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        nint screenDc = GetDC(0);
        if (screenDc == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetDC(0) failed.");
        }

        nint memDc = 0;
        nint dib = 0;
        nint oldObj = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleDC failed.");
            }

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
            dib = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out nint bitsPtr, 0, 0);
            if (dib == 0 || bitsPtr == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateDIBSection failed.");
            }

            oldObj = SelectObject(memDc, dib);
            if (oldObj == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SelectObject failed.");
            }

            if (!BitBlt(memDc, 0, 0, width, height, screenDc, left, top, SRCCOPY | CAPTUREBLT))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"BitBlt failed at ({left},{top},{width}x{height}) with Win32 error {err}.");
            }

            byte[] buf = new byte[checked(width * height * 4)];
            Marshal.Copy(bitsPtr, buf, 0, buf.Length);
            return buf;
        }
        finally
        {
            if (oldObj != 0 && memDc != 0) SelectObject(memDc, oldObj);
            if (dib != 0) DeleteObject(dib);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    public static int CountNonBackdropPixels(byte[] bgra, byte bgR, byte bgG, byte bgB, int tolerance = 4)
    {
        int count = 0;
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            int db = Math.Abs(bgra[i] - bgB);
            int dg = Math.Abs(bgra[i + 1] - bgG);
            int dr = Math.Abs(bgra[i + 2] - bgR);
            if (db > tolerance || dg > tolerance || dr > tolerance)
            {
                count++;
            }
        }
        return count;
    }

    public static int CountPixelDifferences(byte[] frameA, byte[] frameB, int tolerance = 6)
    {
        int len = Math.Min(frameA.Length, frameB.Length);
        int diffs = 0;
        for (int i = 0; i + 3 < len; i += 4)
        {
            int db = Math.Abs(frameA[i] - frameB[i]);
            int dg = Math.Abs(frameA[i + 1] - frameB[i + 1]);
            int dr = Math.Abs(frameA[i + 2] - frameB[i + 2]);
            if (db > tolerance || dg > tolerance || dr > tolerance)
            {
                diffs++;
            }
        }
        return diffs;
    }

    public static int CountRegionPixelDifferences(
        byte[] frameA, byte[] frameB, int fullWidth, int rx, int ry, int rw, int rh, int tolerance = 6)
    {
        int diffs = 0;
        int maxY = ry + rh;
        int maxX = rx + rw;
        for (int y = Math.Max(0, ry); y < maxY; y++)
        {
            for (int x = Math.Max(0, rx); x < maxX; x++)
            {
                int idx = (y * fullWidth + x) * 4;
                if (idx + 3 >= frameA.Length || idx + 3 >= frameB.Length) continue;
                int db = Math.Abs(frameA[idx] - frameB[idx]);
                int dg = Math.Abs(frameA[idx + 1] - frameB[idx + 1]);
                int dr = Math.Abs(frameA[idx + 2] - frameB[idx + 2]);
                if (db > tolerance || dg > tolerance || dr > tolerance)
                {
                    diffs++;
                }
            }
        }
        return diffs;
    }

    public static Type ResolveRequiredClientType(string fullTypeName)
    {
        Type? t = typeof(AppServices).Assembly.GetType(fullTypeName, throwOnError: false);
        Assert.That(t, Is.Not.Null, $"Missing required Client type: {fullTypeName}");
        return t!;
    }

    public static MethodInfo ResolveRequiredMethod(Type type, string methodName)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var candidates = type.GetMethods(Flags).Where(m => m.Name == methodName).ToList();
        Assert.That(candidates, Is.Not.Empty, $"Missing required method {type.FullName}.{methodName}");
        return candidates[0];
    }

    public static PropertyInfo ResolveRequiredProperty(Type type, string propName)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var prop = type.GetProperty(propName, Flags);
        Assert.That(prop, Is.Not.Null, $"Missing required property {type.FullName}.{propName}");
        return prop!;
    }

    public static void SetOverlayEnabled(bool ocrEnabled, bool clickEnabled)
    {
        var ocrType = ResolveRequiredClientType("Client.Services.OcrVisualOverlay");
        var clickType = ResolveRequiredClientType("Client.Services.ClickVisualOverlay");
        ResolveRequiredProperty(ocrType, "IsEnabled").SetValue(null, ocrEnabled);
        ResolveRequiredProperty(clickType, "IsEnabled").SetValue(null, clickEnabled);
    }

    public static bool GetOcrOverlayIsVisible()
    {
        var ocrType = ResolveRequiredClientType("Client.Services.OcrVisualOverlay");
        return (bool)ResolveRequiredProperty(ocrType, "IsVisible").GetValue(null)!;
    }

    public static bool GetClickOverlayIsVisible()
    {
        var clickType = ResolveRequiredClientType("Client.Services.ClickVisualOverlay");
        return (bool)ResolveRequiredProperty(clickType, "IsVisible").GetValue(null)!;
    }

    public static void InvokeHideAllOverlaysForCapture()
    {
        var ocrType = ResolveRequiredClientType("Client.Services.OcrVisualOverlay");
        ResolveRequiredMethod(ocrType, "HideAllOverlaysForCapture").Invoke(null, null);
    }

    public static void InvokeFlashAt(int x, int y, bool isWarning = false, string? label = "E2E-Click")
    {
        var clickType = ResolveRequiredClientType("Client.Services.ClickVisualOverlay");
        ResolveRequiredMethod(clickType, "FlashAt").Invoke(null, [x, y, isWarning, label]);
    }

    public static void InvokeBeginScanSession(int left, int top, int width, int height, string stageTitle, int stepIndex, int totalSteps)
    {
        var ocrType = ResolveRequiredClientType("Client.Services.OcrVisualOverlay");
        var m = ResolveRequiredMethod(ocrType, "BeginScanSession");
        var ps = m.GetParameters();
        Assert.That(ps.Length, Is.GreaterThanOrEqualTo(4), "BeginScanSession must accept (rect, stageTitle, stepIndex, totalSteps)");
        object rectArg = BuildRectArg(ps[0].ParameterType, left, top, width, height);
        object?[] args = ps.Length == 4
            ? [rectArg, stageTitle, stepIndex, totalSteps]
            : BuildTrailingDefaults(ps, rectArg, stageTitle, stepIndex, totalSteps);
        m.Invoke(null, args);
    }

    public static void InvokeUpdateScanTarget(int left, int top, int width, int height, string targetLabel, string statusText, bool showScanSweep = true)
    {
        var ocrType = ResolveRequiredClientType("Client.Services.OcrVisualOverlay");
        var m = ResolveRequiredMethod(ocrType, "UpdateScanTarget");
        var ps = m.GetParameters();
        Assert.That(ps.Length, Is.GreaterThanOrEqualTo(3), "UpdateScanTarget must accept (rect, targetLabel, statusText, showScanSweep)");
        object rectArg = BuildRectArg(ps[0].ParameterType, left, top, width, height);
        object?[] args = ps.Length switch
        {
            3 => [rectArg, targetLabel, statusText],
            4 => [rectArg, targetLabel, statusText, showScanSweep],
            _ => BuildTrailingDefaults(ps, rectArg, targetLabel, statusText, showScanSweep)
        };
        m.Invoke(null, args);
    }

    public static void InvokeUpdateDragTrail(int startX, int startY, int endX, int endY, string label)
    {
        var ocrType = ResolveRequiredClientType("Client.Services.OcrVisualOverlay");
        var m = ResolveRequiredMethod(ocrType, "UpdateDragTrail");
        var ps = m.GetParameters();
        Assert.That(ps.Length, Is.GreaterThanOrEqualTo(3), "UpdateDragTrail must accept (startPoint, endPoint, label)");
        object p1 = BuildPointArg(ps[0].ParameterType, startX, startY);
        object p2 = BuildPointArg(ps[1].ParameterType, endX, endY);
        object?[] args = ps.Length == 3
            ? [p1, p2, label]
            : BuildTrailingDefaults(ps, p1, p2, label);
        m.Invoke(null, args);
    }

    public static void InvokeAppendRecognizedLines(
        IReadOnlyList<(double X, double Y, double W, double H, int Index, string Text, float Confidence, bool IsMatched)> boxes,
        string summaryTitle,
        IReadOnlyList<string> streamingLines)
    {
        var ocrType = ResolveRequiredClientType("Client.Services.OcrVisualOverlay");
        var m = ResolveRequiredMethod(ocrType, "AppendRecognizedLines");
        var ps = m.GetParameters();
        Assert.That(ps.Length, Is.GreaterThanOrEqualTo(3), "AppendRecognizedLines must accept (boxes, summaryTitle, streamingLines)");

        Type listParamType = ps[0].ParameterType;
        Type boxType = listParamType.IsGenericType
            ? listParamType.GetGenericArguments()[0]
            : ResolveRequiredClientType("Client.Services.OcrVisualBox");

        var listType = typeof(List<>).MakeGenericType(boxType);
        var boxList = (System.Collections.IList)Activator.CreateInstance(listType)!;
        foreach (var b in boxes)
        {
            boxList.Add(BuildOverlayBox(boxType, b.X, b.Y, b.W, b.H, b.Index, b.Text, b.Confidence, b.IsMatched));
        }

        m.Invoke(null, [boxList, summaryTitle, streamingLines]);
    }

    public static void InvokeEndScanSession(int fadeMs = 0)
    {
        var ocrType = ResolveRequiredClientType("Client.Services.OcrVisualOverlay");
        var m = ResolveRequiredMethod(ocrType, "EndScanSession");
        var ps = m.GetParameters();
        if (ps.Length == 0)
        {
            m.Invoke(null, null);
        }
        else
        {
            m.Invoke(null, [fadeMs]);
        }
    }

    public static byte[]? InvokeClientCaptureScreenRectBgra(int left, int top, int width, int height)
    {
        var helperType = ResolveRequiredClientType("Client.Services.Win32WindowHelper");
        var m = ResolveRequiredMethod(helperType, "CaptureScreenRectBgra");
        return (byte[]?)m.Invoke(null, [left, top, width, height]);
    }

    public static async Task<OcrRecognitionResult> RecognizeBgraAsync(
        RapidOcrEngine engine, byte[] bgra, int width, int height, CancellationToken ct = default)
    {
        using var bmp = new SoftwareBitmap(BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
        bmp.CopyFromBuffer(bgra.AsBuffer());
        return await engine.RecognizeAsync(bmp, ct);
    }

    private static object?[] BuildTrailingDefaults(ParameterInfo[] ps, params object?[] prefix)
    {
        var result = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            result[i] = i < prefix.Length ? prefix[i] : ps[i].DefaultValue;
        }
        return result;
    }

    public static object BuildRectArg(Type rectType, int left, int top, int width, int height)
    {
        object box = Activator.CreateInstance(rectType)!;
        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var fLeft = rectType.GetField("Left", flags);
        var fRight = rectType.GetField("Right", flags);
        var fTop = rectType.GetField("Top", flags);
        var fBottom = rectType.GetField("Bottom", flags);
        if (fLeft is not null && fRight is not null && fTop is not null && fBottom is not null)
        {
            fLeft.SetValue(box, left);
            fTop.SetValue(box, top);
            fRight.SetValue(box, left + width);
            fBottom.SetValue(box, top + height);
            return box;
        }

        var fX = rectType.GetField("X", flags);
        var fY = rectType.GetField("Y", flags);
        var fW = rectType.GetField("Width", flags);
        var fH = rectType.GetField("Height", flags);
        if (fX is not null && fY is not null && fW is not null && fH is not null)
        {
            fX.SetValue(box, left);
            fY.SetValue(box, top);
            fW.SetValue(box, width);
            fH.SetValue(box, height);
            return box;
        }

        var pX = rectType.GetProperty("X", flags);
        var pY = rectType.GetProperty("Y", flags);
        var pW = rectType.GetProperty("Width", flags);
        var pH = rectType.GetProperty("Height", flags);
        if (pX is not null && pY is not null && pW is not null && pH is not null)
        {
            pX.SetValue(box, left);
            pY.SetValue(box, top);
            pW.SetValue(box, width);
            pH.SetValue(box, height);
            return box;
        }

        var ctor = rectType.GetConstructors().FirstOrDefault(c => c.GetParameters().Length == 4);
        if (ctor is not null)
        {
            return ctor.Invoke([left, top, width, height]);
        }

        throw new InvalidOperationException($"Unsupported rect type: {rectType.FullName}");
    }

    public static object BuildPointArg(Type pointType, int x, int y)
    {
        object pt = Activator.CreateInstance(pointType)!;
        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var fX = pointType.GetField("X", flags);
        var fY = pointType.GetField("Y", flags);
        if (fX is not null && fY is not null)
        {
            fX.SetValue(pt, x);
            fY.SetValue(pt, y);
            return pt;
        }
        var pX = pointType.GetProperty("X", flags);
        var pY = pointType.GetProperty("Y", flags);
        if (pX is not null && pY is not null)
        {
            pX.SetValue(pt, x);
            pY.SetValue(pt, y);
            return pt;
        }
        var ctor = pointType.GetConstructors().FirstOrDefault(c => c.GetParameters().Length == 2);
        if (ctor is not null)
        {
            return ctor.Invoke([x, y]);
        }
        throw new InvalidOperationException($"Unsupported point type: {pointType.FullName}");
    }

    private static object BuildOverlayBox(
        Type boxType,
        double x, double y, double w, double h,
        int index, string text, float confidence, bool isMatched)
    {
        var ctor = boxType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length)
            .FirstOrDefault();
        Assert.That(ctor, Is.Not.Null, $"No constructor found for overlay box type {boxType.FullName}");

        var ps = ctor!.GetParameters();
        var args = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            string name = (ps[i].Name ?? string.Empty).ToLowerInvariant();
            Type pt = ps[i].ParameterType;
            args[i] = name switch
            {
                "screenx" or "x" or "left" => Convert.ChangeType(x, pt),
                "screeny" or "y" or "top" => Convert.ChangeType(y, pt),
                "width" or "w" => Convert.ChangeType(w, pt),
                "height" or "h" => Convert.ChangeType(h, pt),
                "index" => index,
                "text" or "label" => text,
                "confidence" or "score" => confidence,
                "ismatched" or "matched" => isMatched,
                "iswarning" => false,
                "tag" => null,
                _ => ps[i].HasDefaultValue ? ps[i].DefaultValue : (pt.IsValueType ? Activator.CreateInstance(pt) : null)
            };
        }
        return ctor.Invoke(args);
    }

    /// <summary>
    /// Dedicated STA Win32 solid-color backdrop window for verifying click-through, focus preservation, and BitBlt pixels.
    /// </summary>
    public sealed class SolidBackdropWindow : IDisposable
    {
        private const uint CS_HREDRAW = 0x0002;
        private const uint CS_VREDRAW = 0x0001;
        private const uint WS_POPUP = 0x80000000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_DESTROY = 0x0002;
        private const uint WM_PAINT = 0x000F;
        private const uint WM_ERASEBKGND = 0x0014;
        private static readonly nint HWND_TOPMOST = new(-1);
        private static readonly nint HWND_NOTOPMOST = new(-2);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;

        private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEXW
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
        private struct MSG
        {
            public nint hwnd;
            public uint message;
            public nint wParam;
            public nint lParam;
            public uint time;
            public POINT pt;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PAINTSTRUCT
        {
            public nint hdc;
            public int fErase;
            public RECT rcPaint;
            public int fRestore;
            public int fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] rgbReserved;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern nint GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint CreateWindowExW(
            uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight,
            nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

        [DllImport("user32.dll")]
        private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern nint DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll")]
        private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern nint BeginPaint(nint hWnd, out PAINTSTRUCT lpPaint);

        [DllImport("user32.dll")]
        private static extern bool EndPaint(nint hWnd, ref PAINTSTRUCT lpPaint);

        [DllImport("user32.dll")]
        private static extern int FillRect(nint hDC, ref RECT lprc, nint hbr);

        [DllImport("gdi32.dll")]
        private static extern nint CreateSolidBrush(uint crColor);

        private readonly string _className;
        private readonly WndProcDelegate _wndProc;
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _thread;
        private readonly uint _colorRef;
        private volatile bool _disposed;

        public int Left { get; }
        public int Top { get; }
        public int Width { get; }
        public int Height { get; }
        public byte R { get; }
        public byte G { get; }
        public byte B { get; }
        public nint Hwnd { get; private set; }

        public SolidBackdropWindow(int left = 180, int top = 120, int width = 760, int height = 520, byte r = 0x12, byte g = 0x24, byte b = 0x36)
        {
            Left = left;
            Top = top;
            Width = width;
            Height = height;
            R = r;
            G = g;
            B = b;
            _colorRef = (uint)(r | (g << 8) | (b << 16));
            _className = $"E2EOverlayBackdrop_{Guid.NewGuid():N}";
            _wndProc = WndProc;

            _thread = new Thread(MessageLoop)
            {
                IsBackground = true,
                Name = "E2ESolidBackdrop"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            try
            {
                _thread.Start();
                if (!_ready.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("SolidBackdropWindow failed to start.");
                }
                if (Hwnd == 0)
                {
                    throw new InvalidOperationException("Failed to create SolidBackdropWindow.");
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void BringToFront()
        {
            if (Hwnd == 0) return;
            SetWindowPos(Hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW | SWP_NOACTIVATE);
            SetWindowPos(Hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW | SWP_NOACTIVATE);
            SetForegroundWindow(Hwnd);
        }

        private void MessageLoop()
        {
            bool registered = false;
            try
            {
                nint hInst = GetModuleHandleW(null);
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    style = CS_HREDRAW | CS_VREDRAW,
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                    hInstance = hInst,
                    lpszClassName = _className
                };
                registered = RegisterClassExW(ref wc) != 0;

                Hwnd = CreateWindowExW(
                    0,
                    _className,
                    "E2EBackdrop",
                    WS_POPUP | WS_VISIBLE,
                    Left, Top, Width, Height,
                    0, 0, hInst, 0);

                if (Hwnd != 0)
                {
                    SetWindowPos(Hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW | SWP_NOACTIVATE);
                    SetWindowPos(Hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW | SWP_NOACTIVATE);
                }
            }
            finally
            {
                _ready.Set();
            }

            if (Hwnd == 0)
            {
                if (registered) UnregisterClassW(_className, GetModuleHandleW(null));
                return;
            }

            while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }

        private nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam)
        {
            switch (msg)
            {
                case WM_ERASEBKGND:
                    return 1;
                case WM_PAINT:
                {
                    nint hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
                    var r = new RECT { Left = 0, Top = 0, Right = Width, Bottom = Height };
                    nint brush = CreateSolidBrush(_colorRef);
                    FillRect(hdc, ref r, brush);
                    DeleteObject(brush);
                    EndPaint(hWnd, ref ps);
                    return 0;
                }
                case WM_CLOSE:
                    DestroyWindow(hWnd);
                    return 0;
                case WM_DESTROY:
                    PostQuitMessage(0);
                    return 0;
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (Hwnd != 0)
            {
                PostMessageW(Hwnd, WM_CLOSE, 0, 0);
            }
            if (_thread.IsAlive)
            {
                _thread.Join(TimeSpan.FromSeconds(3));
            }
            UnregisterClassW(_className, GetModuleHandleW(null));
            _ready.Dispose();
        }
    }
}
