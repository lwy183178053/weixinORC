using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.Graphics.Imaging;

namespace ClientE2E.Tests.Helpers;

public sealed record MockInputEvent(
    string WindowRole,
    string EventType,
    int ClientX,
    int ClientY,
    long TimestampMs);

public sealed record MockScreenRect(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;
}

/// <summary>
/// Self-hosted Win32 GDI mock WeChat 4.x host window + "的聊天记录" popup window running on a dedicated STA thread.
/// Supports Light/Dark theme, 100%-200% logical scale, private vs group mode, unread badge rendering,
/// downward drag multi-select in popup, clipboard copy simulation, and Win32 input event logging.
/// </summary>
public sealed class MockWeChatWindowHarness : IDisposable
{
    private const uint CS_HREDRAW = 0x0002;
    private const uint CS_VREDRAW = 0x0001;
    private const uint CS_DBLCLKS = 0x0008;

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private static readonly nint HWND_TOPMOST = new(-1);
    private static readonly nint HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int SW_SHOWNOACTIVATE = 4;

    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_PAINT = 0x000F;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_APP_SHOW_POPUP = 0x8001;
    private const uint WM_APP_HIDE_POPUP = 0x8002;
    private const uint WM_APP_REFRESH = 0x8003;
    private const uint WM_APP_SHOW_PROFILE_CARD = 0x8004;
    private const uint WM_APP_HIDE_PROFILE_CARD = 0x8005;
    private const int VK_ESCAPE = 0x1B;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const int TRANSPARENT = 1;
    private const int FW_NORMAL = 400;
    private const int FW_BOLD = 700;
    private const uint DEFAULT_CHARSET = 1;
    private const uint CLEARTYPE_QUALITY = 5;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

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
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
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
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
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
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowTextW(nint hWnd, string lpString);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(nint hWnd, nint lpRect, bool bErase);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint BeginPaint(nint hWnd, out PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(nint hWnd, ref PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    private static extern int FillRect(nint hDC, ref RECT lprc, nint hbr);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(nint hdc, string lpchText, int cchText, ref RECT lprc, uint format);

    [DllImport("user32.dll")]
    private static extern nint LoadCursorW(nint hInstance, nint lpCursorName);

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint crColor);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(nint hdc, uint color);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(nint hdc, int mode);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateFontW(
        int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
        uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet,
        uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern bool Ellipse(nint hdc, int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern nint CreatePen(int iStyle, int cWidth, uint color);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    private static uint Rgb(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));

    private readonly string _mainClassName;
    private readonly string _popupClassName;
    private readonly string _profileCardClassName;
    private readonly WndProcDelegate _mainWndProcDelegate;
    private readonly WndProcDelegate _popupWndProcDelegate;
    private readonly WndProcDelegate _profileCardWndProcDelegate;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly ConcurrentQueue<MockInputEvent> _events = new();
    private readonly Thread _uiThread;

    private volatile bool _disposed;
    private volatile bool _isGroup;
    private volatile bool _darkTheme;
    private volatile bool _hasUnreadBadge = true;
    private volatile bool _sidebarExpanded;
    private volatile bool _popupVisible;
    private volatile bool _profileCardVisible;
    private volatile bool _popupDragActive;
    private volatile bool _popupSelectionActive;
    private int _popupDragStartY;
    private string _chatTitle;
    private readonly string[]? _unreadCycleTitles;
    private int _unreadCycleIndex = -1;
    private readonly ConcurrentQueue<string> _clickedTopSessionTitles = new();
    private string _copiedHistoryText = "客户张三: 请确认今天测试交付清单\n客服小美: 已完成核对并同步服务端";

    private int _run1DoubleClickCount;
    private int _topSessionClickCount;
    private int _chatHistoryClickCount;
    private int _popupDragCount;
    private int _popupCopyClickCount;
    private int _groupMoreClickCount;
    private int _sidebarExpandedCount;
    private int _privateAvatarClickCount;
    private int _profileCardOpenedCount;
    private int _profileCardDismissedCount;
    private long _firstInputTimestampTicks;
    private readonly bool _createLiveWindows;

    public int Left { get; }
    public int Top { get; }
    public int Width { get; }
    public int Height { get; }
    public double Scale { get; }
    public int PopupLeft => Left + Math.Max(40, Width / 6);
    public int PopupTop => Top + Math.Max(40, Height / 6);
    public int PopupWidth => Math.Clamp((int)(460 * Scale), 360, 680);
    public int PopupHeight => Math.Clamp((int)(420 * Scale), 320, 620);
    public int ProfileCardWidth => Math.Clamp((int)Math.Round(300 * Scale), 240, 520);
    public int ProfileCardHeight => Math.Clamp((int)Math.Round(390 * Scale), 290, 660);
    public int ProfileCardLeft
    {
        get
        {
            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vw = Math.Max(640, GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int desired = Left + Width - (int)Math.Round(130 * Scale);
            return Math.Clamp(desired, vx + 8, Math.Max(vx + 8, vx + vw - ProfileCardWidth - 8));
        }
    }
    public int ProfileCardTop
    {
        get
        {
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vh = Math.Max(480, GetSystemMetrics(SM_CYVIRTUALSCREEN));
            int desired = Top + (int)Math.Round(68 * Scale);
            return Math.Clamp(desired, vy + 8, Math.Max(vy + 8, vy + vh - ProfileCardHeight - 8));
        }
    }

    public nint MainHwnd { get; private set; }
    public nint PopupHwnd { get; private set; }
    public nint ProfileCardHwnd { get; private set; }

    public int Run1DoubleClickCount => Volatile.Read(ref _run1DoubleClickCount);
    public int TopSessionClickCount => Volatile.Read(ref _topSessionClickCount);
    public int ChatHistoryClickCount => Volatile.Read(ref _chatHistoryClickCount);
    public int PopupDragCount => Volatile.Read(ref _popupDragCount);
    public int PopupCopyClickCount => Volatile.Read(ref _popupCopyClickCount);
    public int GroupMoreClickCount => Volatile.Read(ref _groupMoreClickCount);
    public int MoreClickCount => Volatile.Read(ref _groupMoreClickCount);
    public int SidebarToggleClickCount => GroupMoreClickCount;
    public int SidebarExpandedCount => Volatile.Read(ref _sidebarExpandedCount);
    public int PrivateAvatarClickCount => Volatile.Read(ref _privateAvatarClickCount);
    public int ProfileCardOpenedCount => Volatile.Read(ref _profileCardOpenedCount);
    public int ProfileCardDismissedCount => Volatile.Read(ref _profileCardDismissedCount);
    public long FirstInputTimestampTicks => Volatile.Read(ref _firstInputTimestampTicks);
    public bool SidebarExpanded => _sidebarExpanded;
    public bool PopupVisible => _popupVisible;
    public bool ProfileCardVisible => _profileCardVisible;
    public bool PopupSelectionActive => _popupSelectionActive;
    public string CopiedHistoryText => _copiedHistoryText;
    public IReadOnlyList<MockInputEvent> Events => _events.ToArray();
    public IReadOnlyList<string> ClickedTopSessionTitles => _clickedTopSessionTitles.ToArray();

    private string CurrentTopSessionTitle =>
        _unreadCycleTitles is { Length: > 0 }
            ? (_unreadCycleIndex >= 0
                ? _unreadCycleTitles[_unreadCycleIndex % _unreadCycleTitles.Length]
                : "初始占位会话")
            : _chatTitle;

    public MockWeChatWindowHarness(
        int left = 120,
        int top = 90,
        int width = 1040,
        int height = 720,
        double? scale = null,
        bool isGroup = false,
        bool darkTheme = false,
        bool hasUnreadBadge = true,
        string? title = null,
        bool createLiveWindows = true,
        string[]? unreadCycleTitles = null)
    {
        double resolvedScale = scale ?? (createLiveWindows ? Math.Max(1.0, GetDpiForSystem() / 96.0) : 1.0);
        Left = left;
        Top = top;
        Width = width;
        Height = height;
        Scale = resolvedScale;
        _isGroup = isGroup;
        _darkTheme = darkTheme;
        _hasUnreadBadge = hasUnreadBadge;
        _chatTitle = title ?? (isGroup ? "VIP项目沟通群 (6)" : "客户张三");
        _unreadCycleTitles = unreadCycleTitles is { Length: > 0 } ? [.. unreadCycleTitles] : null;

        string suffix = Guid.NewGuid().ToString("N")[..10];
        _mainClassName = $"MockWeChat4Main_{suffix}";
        _popupClassName = $"MockWeChat4HistoryPopup_{suffix}";
        _profileCardClassName = $"MockWeChat4ProfileCard_{suffix}";
        _mainWndProcDelegate = MainWndProc;
        _popupWndProcDelegate = PopupWndProc;
        _profileCardWndProcDelegate = ProfileCardWndProc;
        _createLiveWindows = createLiveWindows;

        if (!createLiveWindows)
        {
            _uiThread = new Thread(() => { });
            _ready.Set();
            return;
        }

        _uiThread = new Thread(RunMessageLoop)
        {
            IsBackground = true,
            Name = $"MockWeChat_{suffix}"
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        try
        {
            _uiThread.Start();
            if (!_ready.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("MockWeChatWindowHarness failed to initialize Win32 window.");
            }
            if (MainHwnd == 0 || PopupHwnd == 0 || ProfileCardHwnd == 0)
            {
                throw new InvalidOperationException("Failed to create mock WeChat Win32 windows.");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void SetMode(bool isGroup, string title, bool hasUnreadBadge = true, bool sidebarExpanded = false)
    {
        _isGroup = isGroup;
        _chatTitle = title;
        _hasUnreadBadge = hasUnreadBadge;
        _sidebarExpanded = sidebarExpanded;
        _profileCardVisible = false;
        if (ProfileCardHwnd != 0)
        {
            PostMessageW(ProfileCardHwnd, WM_APP_HIDE_PROFILE_CARD, 0, 0);
        }
        if (PopupHwnd != 0)
        {
            SetWindowTextW(PopupHwnd, $"{StripMemberCount(title)}的聊天记录");
        }
        if (MainHwnd != 0)
        {
            PostMessageW(MainHwnd, WM_APP_REFRESH, 0, 0);
        }
    }

    public void ShowPopupWindow()
    {
        _popupVisible = true;
        if (PopupHwnd != 0)
        {
            PostMessageW(PopupHwnd, WM_APP_SHOW_POPUP, 0, 0);
        }
    }

    public void HidePopupWindow()
    {
        _popupVisible = false;
        if (PopupHwnd != 0)
        {
            PostMessageW(PopupHwnd, WM_APP_HIDE_POPUP, 0, 0);
        }
    }

    public void ShowProfileCardWindow()
    {
        _profileCardVisible = true;
        if (ProfileCardHwnd != 0)
        {
            PostMessageW(ProfileCardHwnd, WM_APP_SHOW_PROFILE_CARD, 0, 0);
        }
    }

    public void HideProfileCardWindow()
    {
        _profileCardVisible = false;
        if (ProfileCardHwnd != 0)
        {
            PostMessageW(ProfileCardHwnd, WM_APP_HIDE_PROFILE_CARD, 0, 0);
        }
    }

    public void BringToFront()
    {
        if (MainHwnd != 0)
        {
            ShowWindow(MainHwnd, SW_SHOW);
            SetWindowPos(MainHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetWindowPos(MainHwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetForegroundWindow(MainHwnd);
        }
    }

    public void ResetCounters()
    {
        Interlocked.Exchange(ref _run1DoubleClickCount, 0);
        Interlocked.Exchange(ref _topSessionClickCount, 0);
        Interlocked.Exchange(ref _chatHistoryClickCount, 0);
        Interlocked.Exchange(ref _popupDragCount, 0);
        Interlocked.Exchange(ref _popupCopyClickCount, 0);
        Interlocked.Exchange(ref _groupMoreClickCount, 0);
        Interlocked.Exchange(ref _sidebarExpandedCount, 0);
        Interlocked.Exchange(ref _privateAvatarClickCount, 0);
        Interlocked.Exchange(ref _profileCardOpenedCount, 0);
        Interlocked.Exchange(ref _profileCardDismissedCount, 0);
        Interlocked.Exchange(ref _firstInputTimestampTicks, 0);
        _popupSelectionActive = false;
        _profileCardVisible = false;
        if (ProfileCardHwnd != 0)
        {
            PostMessageW(ProfileCardHwnd, WM_APP_HIDE_PROFILE_CARD, 0, 0);
        }
        while (_events.TryDequeue(out _)) { }
    }

    public MockScreenRect GetLeftRailRun1ScreenRect()
    {
        int railW = Math.Clamp((int)Math.Round(56 * Scale), 42, 140);
        int topY = (int)Math.Round(72 * Scale);
        int h = Math.Max(24, (int)Math.Round(34 * Scale));
        return new MockScreenRect(Left + 8, Top + topY, railW - 16, h);
    }

    public MockScreenRect GetTopSessionScreenRect()
    {
        int railW = Math.Clamp((int)Math.Round(56 * Scale), 42, 140);
        int listW = Math.Clamp((int)Math.Round(240 * Scale), 160, Width / 3);
        int headerH = (int)Math.Round(56 * Scale);
        int rowH = (int)Math.Round(60 * Scale);
        return new MockScreenRect(Left + railW + 4, Top + headerH + 4, listW - 8, rowH);
    }

    public MockScreenRect GetChatHistoryButtonScreenRect()
    {
        int rightMargin = (int)Math.Round(54 * Scale);
        int btnW = (int)Math.Round(68 * Scale);
        int btnH = (int)Math.Round(28 * Scale);
        int paneRight = _sidebarExpanded ? Width - GetSidebarWidth() : Width;
        return new MockScreenRect(Left + paneRight - rightMargin - btnW, Top + (int)Math.Round(14 * Scale), btnW, btnH);
    }

    public MockScreenRect GetMoreButtonScreenRect()
    {
        int btnW = (int)Math.Round(34 * Scale);
        int btnH = (int)Math.Round(28 * Scale);
        int paneRight = _sidebarExpanded ? Width - GetSidebarWidth() : Width;
        return new MockScreenRect(Left + paneRight - btnW - (int)Math.Round(10 * Scale), Top + (int)Math.Round(14 * Scale), btnW, btnH);
    }

    public MockScreenRect GetChatMessagePaneScreenRect()
    {
        int railW = Math.Clamp((int)Math.Round(56 * Scale), 42, 140);
        int listW = Math.Clamp((int)Math.Round(240 * Scale), 160, Width / 3);
        int headerH = (int)Math.Round(56 * Scale);
        int inputH = (int)Math.Round(110 * Scale);
        int paneLeft = railW + listW + 2;
        int paneRight = _sidebarExpanded ? Width - GetSidebarWidth() : Width;
        return new MockScreenRect(Left + paneLeft, Top + headerH + 2, Math.Max(80, paneRight - paneLeft - 4), Math.Max(80, Height - headerH - inputH));
    }

    public MockScreenRect GetRightSidebarScreenRect()
    {
        int sidebarW = GetSidebarWidth();
        int headerH = (int)Math.Round(56 * Scale);
        return new MockScreenRect(Left + Width - sidebarW, Top + headerH, sidebarW, Height - headerH);
    }

    public MockScreenRect GetPrivateSidebarAvatarScreenRect()
    {
        var r = GetPrivateSidebarAvatarClientRect();
        return new MockScreenRect(Left + r.Left, Top + r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    public MockScreenRect GetProfileCardScreenRect() =>
        new(ProfileCardLeft, ProfileCardTop, ProfileCardWidth, ProfileCardHeight);

    public MockScreenRect GetPopupMessageListScreenRect()
    {
        int headerH = (int)Math.Round(54 * Scale);
        int footerH = (int)Math.Round(58 * Scale);
        return new MockScreenRect(PopupLeft + 16, PopupTop + headerH, PopupWidth - 32, PopupHeight - headerH - footerH);
    }

    public MockScreenRect GetPopupCopyButtonScreenRect()
    {
        int btnW = (int)Math.Round(96 * Scale);
        int btnH = (int)Math.Round(32 * Scale);
        return new MockScreenRect(PopupLeft + (PopupWidth - btnW) / 2, PopupTop + PopupHeight - btnH - (int)Math.Round(12 * Scale), btnW, btnH);
    }

    /// <summary>
    /// Renders the synthetic WeChat 4.x main surface offline to a BGRA SoftwareBitmap (for DPI/size/theme anchor tests).
    /// </summary>
    public SoftwareBitmap RenderMainSurfaceToSoftwareBitmap()
    {
        nint screenDc = GetDC(0);
        nint memDc = CreateCompatibleDC(screenDc);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = Width,
                biHeight = -Height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            }
        };
        nint dib = CreateDIBSection(memDc, ref bmi, 0, out nint bitsPtr, 0, 0);
        nint oldObj = SelectObject(memDc, dib);
        try
        {
            PaintMainWindowSurface(memDc);
            byte[] pixels = new byte[Width * Height * 4];
            Marshal.Copy(bitsPtr, pixels, 0, pixels.Length);
            var bmp = new SoftwareBitmap(BitmapPixelFormat.Bgra8, Width, Height, BitmapAlphaMode.Premultiplied);
            bmp.CopyFromBuffer(pixels.AsBuffer());
            return bmp;
        }
        finally
        {
            SelectObject(memDc, oldObj);
            DeleteObject(dib);
            DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    private int GetSidebarWidth() => Math.Clamp((int)Math.Round(Width * 0.25), 180, 320);

    private static string StripMemberCount(string title)
    {
        int idx = title.LastIndexOf(" (", StringComparison.Ordinal);
        return idx > 0 ? title[..idx] : title;
    }

    private void RunMessageLoop()
    {
        bool mainReg = false;
        bool popupReg = false;
        bool cardReg = false;
        nint hInst = GetModuleHandleW(null);
        try
        {
            nint cursor = LoadCursorW(0, 32512); // IDC_ARROW

            var mainWc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_mainWndProcDelegate),
                hInstance = hInst,
                hCursor = cursor,
                lpszClassName = _mainClassName
            };
            mainReg = RegisterClassExW(ref mainWc) != 0;

            var popupWc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_popupWndProcDelegate),
                hInstance = hInst,
                hCursor = cursor,
                lpszClassName = _popupClassName
            };
            popupReg = RegisterClassExW(ref popupWc) != 0;

            var cardWc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_profileCardWndProcDelegate),
                hInstance = hInst,
                hCursor = cursor,
                lpszClassName = _profileCardClassName
            };
            cardReg = RegisterClassExW(ref cardWc) != 0;

            MainHwnd = CreateWindowExW(
                0,
                _mainClassName,
                "微信",
                WS_POPUP | WS_VISIBLE,
                Left, Top, Width, Height,
                0, 0, hInst, 0);

            PopupHwnd = CreateWindowExW(
                WS_EX_TOPMOST,
                _popupClassName,
                $"{StripMemberCount(_chatTitle)}的聊天记录",
                WS_POPUP,
                PopupLeft, PopupTop, PopupWidth, PopupHeight,
                0, 0, hInst, 0);

            ProfileCardHwnd = CreateWindowExW(
                WS_EX_TOPMOST,
                _profileCardClassName,
                string.Empty,
                WS_POPUP,
                ProfileCardLeft, ProfileCardTop, ProfileCardWidth, ProfileCardHeight,
                0, 0, hInst, 0);

            if (MainHwnd != 0 && PopupHwnd != 0 && ProfileCardHwnd != 0)
            {
                SetWindowPos(MainHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                SetWindowPos(MainHwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            }
        }
        finally
        {
            _ready.Set();
        }

        if (MainHwnd == 0 || PopupHwnd == 0 || ProfileCardHwnd == 0)
        {
            if (ProfileCardHwnd != 0) { DestroyWindow(ProfileCardHwnd); ProfileCardHwnd = 0; }
            if (PopupHwnd != 0) { DestroyWindow(PopupHwnd); PopupHwnd = 0; }
            if (MainHwnd != 0) { DestroyWindow(MainHwnd); MainHwnd = 0; }
            if (cardReg) UnregisterClassW(_profileCardClassName, hInst);
            if (popupReg) UnregisterClassW(_popupClassName, hInst);
            if (mainReg) UnregisterClassW(_mainClassName, hInst);
            return;
        }

        while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private nint MainWndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                return 1;
            case WM_PAINT:
            {
                nint hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
                PaintMainWindowSurface(hdc);
                EndPaint(hWnd, ref ps);
                return 0;
            }
            case WM_LBUTTONDBLCLK:
            {
                RecordFirstInputTimestamp();
                var (x, y) = ExtractPoint(lParam);
                _events.Enqueue(new MockInputEvent("main", "WM_LBUTTONDBLCLK", x, y, Environment.TickCount64));
                var run1 = GetLeftRailRun1ClientRect();
                if (Contains(run1, x, y))
                {
                    Interlocked.Increment(ref _run1DoubleClickCount);
                    if (_unreadCycleTitles is { Length: > 0 })
                    {
                        Interlocked.Increment(ref _unreadCycleIndex);
                    }
                    _hasUnreadBadge = true;
                    InvalidateRect(hWnd, 0, false);
                }
                return 0;
            }
            case WM_LBUTTONDOWN:
            {
                RecordFirstInputTimestamp();
                var (x, y) = ExtractPoint(lParam);
                _events.Enqueue(new MockInputEvent("main", "WM_LBUTTONDOWN", x, y, Environment.TickCount64));
                return 0;
            }
            case WM_LBUTTONUP:
            {
                RecordFirstInputTimestamp();
                var (x, y) = ExtractPoint(lParam);
                _events.Enqueue(new MockInputEvent("main", "WM_LBUTTONUP", x, y, Environment.TickCount64));
                if (Contains(GetTopSessionClientRect(), x, y))
                {
                    Interlocked.Increment(ref _topSessionClickCount);
                    _clickedTopSessionTitles.Enqueue(CurrentTopSessionTitle);
                    InvalidateRect(hWnd, 0, false);
                }
                else if (Contains(GetChatHistoryClientRect(), x, y))
                {
                    Interlocked.Increment(ref _chatHistoryClickCount);
                    _popupVisible = true;
                    if (PopupHwnd != 0)
                    {
                        ShowWindow(PopupHwnd, SW_SHOWNOACTIVATE);
                        InvalidateRect(PopupHwnd, 0, false);
                    }
                }
                else if (!_isGroup && _sidebarExpanded && Contains(GetPrivateSidebarAvatarHitClientRect(), x, y))
                {
                    Interlocked.Increment(ref _privateAvatarClickCount);
                    if (!_profileCardVisible)
                    {
                        Interlocked.Increment(ref _profileCardOpenedCount);
                    }
                    _profileCardVisible = true;
                    if (ProfileCardHwnd != 0)
                    {
                        ShowWindow(ProfileCardHwnd, SW_SHOW);
                        SetWindowPos(ProfileCardHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                        SetForegroundWindow(ProfileCardHwnd);
                        InvalidateRect(ProfileCardHwnd, 0, false);
                    }
                    _events.Enqueue(new MockInputEvent("main", "PRIVATE_AVATAR_CLICK", x, y, Environment.TickCount64));
                }
                else if (Contains(GetMoreButtonClientRect(), x, y))
                {
                    Interlocked.Increment(ref _groupMoreClickCount);
                    _sidebarExpanded = !_sidebarExpanded;
                    if (_sidebarExpanded)
                    {
                        Interlocked.Increment(ref _sidebarExpandedCount);
                    }
                    InvalidateRect(hWnd, 0, false);
                }
                return 0;
            }
            case WM_KEYDOWN:
            {
                if ((int)wParam == VK_ESCAPE && _profileCardVisible)
                {
                    _profileCardVisible = false;
                    Interlocked.Increment(ref _profileCardDismissedCount);
                    if (ProfileCardHwnd != 0)
                    {
                        PostMessageW(ProfileCardHwnd, WM_APP_HIDE_PROFILE_CARD, 0, 0);
                    }
                    _events.Enqueue(new MockInputEvent("main", "VK_ESCAPE_DISMISS_CARD", 0, 0, Environment.TickCount64));
                }
                return 0;
            }
            case WM_APP_REFRESH:
                InvalidateRect(hWnd, 0, false);
                return 0;
            case WM_CLOSE:
                DestroyWindow(hWnd);
                return 0;
            case WM_DESTROY:
                PostQuitMessage(0);
                return 0;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private nint ProfileCardWndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                return 1;
            case WM_PAINT:
            {
                nint hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
                PaintProfileCardSurface(hdc);
                EndPaint(hWnd, ref ps);
                return 0;
            }
            case WM_KEYDOWN:
            {
                if ((int)wParam == VK_ESCAPE)
                {
                    ShowWindow(hWnd, SW_HIDE);
                    if (_profileCardVisible)
                    {
                        _profileCardVisible = false;
                        Interlocked.Increment(ref _profileCardDismissedCount);
                    }
                    _events.Enqueue(new MockInputEvent("profile_card", "WM_KEYDOWN_ESCAPE", 0, 0, Environment.TickCount64));
                }
                return 0;
            }
            case WM_APP_SHOW_PROFILE_CARD:
                ShowWindow(hWnd, SW_SHOWNOACTIVATE);
                InvalidateRect(hWnd, 0, false);
                return 0;
            case WM_APP_HIDE_PROFILE_CARD:
                ShowWindow(hWnd, SW_HIDE);
                return 0;
            case WM_CLOSE:
                if (!_disposed)
                {
                    ShowWindow(hWnd, SW_HIDE);
                    if (_profileCardVisible)
                    {
                        _profileCardVisible = false;
                        Interlocked.Increment(ref _profileCardDismissedCount);
                    }
                    return 0;
                }
                DestroyWindow(hWnd);
                return 0;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private nint PopupWndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                return 1;
            case WM_PAINT:
            {
                nint hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
                PaintPopupSurface(hdc);
                EndPaint(hWnd, ref ps);
                return 0;
            }
            case WM_LBUTTONDOWN:
            {
                var (x, y) = ExtractPoint(lParam);
                _events.Enqueue(new MockInputEvent("popup", "WM_LBUTTONDOWN", x, y, Environment.TickCount64));
                int headerH = (int)Math.Round(54 * Scale);
                int footerH = (int)Math.Round(58 * Scale);
                if (y >= headerH && y <= PopupHeight - footerH)
                {
                    _popupDragActive = true;
                    _popupDragStartY = y;
                }
                return 0;
            }
            case WM_MOUSEMOVE:
            {
                if (_popupDragActive)
                {
                    var (x, y) = ExtractPoint(lParam);
                    _events.Enqueue(new MockInputEvent("popup", "WM_MOUSEMOVE", x, y, Environment.TickCount64));
                    if (Math.Abs(y - _popupDragStartY) >= 24)
                    {
                        _popupSelectionActive = true;
                        InvalidateRect(hWnd, 0, false);
                    }
                }
                return 0;
            }
            case WM_LBUTTONUP:
            {
                var (x, y) = ExtractPoint(lParam);
                _events.Enqueue(new MockInputEvent("popup", "WM_LBUTTONUP", x, y, Environment.TickCount64));
                if (_popupDragActive)
                {
                    _popupDragActive = false;
                    if (Math.Abs(y - _popupDragStartY) >= 24)
                    {
                        _popupSelectionActive = true;
                        Interlocked.Increment(ref _popupDragCount);
                        InvalidateRect(hWnd, 0, false);
                    }
                }
                if (Contains(GetPopupCopyClientRect(), x, y))
                {
                    Interlocked.Increment(ref _popupCopyClickCount);
                    WriteClipboardText(_copiedHistoryText);
                }
                return 0;
            }
            case WM_APP_SHOW_POPUP:
                ShowWindow(hWnd, SW_SHOWNOACTIVATE);
                InvalidateRect(hWnd, 0, false);
                return 0;
            case WM_APP_HIDE_POPUP:
                ShowWindow(hWnd, SW_HIDE);
                return 0;
            case WM_CLOSE:
                DestroyWindow(hWnd);
                return 0;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void PaintMainWindowSurface(nint hdc)
    {
        bool dark = _darkTheme;
        uint railBg = dark ? Rgb(32, 32, 34) : Rgb(46, 46, 46);
        uint listBg = dark ? Rgb(38, 38, 40) : Rgb(245, 245, 245);
        uint paneBg = dark ? Rgb(25, 25, 27) : Rgb(243, 243, 243);
        uint dividerCol = dark ? Rgb(62, 62, 66) : Rgb(218, 218, 218);
        uint textCol = dark ? Rgb(235, 235, 235) : Rgb(26, 26, 26);
        uint subTextCol = dark ? Rgb(165, 165, 170) : Rgb(110, 110, 110);
        uint iconCol = Rgb(190, 195, 200);
        uint activeIconCol = Rgb(7, 193, 96);
        uint redBadge = Rgb(250, 81, 81);

        int railW = Math.Clamp((int)Math.Round(56 * Scale), 42, 140);
        int listW = Math.Clamp((int)Math.Round(240 * Scale), 160, Width / 3);
        int headerH = (int)Math.Round(56 * Scale);
        int paneLeft = railW + listW + 1;
        int paneRight = _sidebarExpanded ? Width - GetSidebarWidth() : Width;

        FillSolid(hdc, 0, 0, railW, Height, railBg);
        FillSolid(hdc, railW, 0, railW + 1, Height, dividerCol);
        FillSolid(hdc, railW + 1, 0, railW + listW, Height, listBg);
        FillSolid(hdc, railW + listW, 0, paneLeft, Height, dividerCol);
        FillSolid(hdc, paneLeft, 0, Width, Height, paneBg);
        FillSolid(hdc, paneLeft, headerH, Width, headerH + 1, dividerCol);

        // Left rail 4 distinct icons (Run 0 Avatar, Run 1 Messages + badge, Run 2 Contacts, Run 3 Favorites)
        int iconSize = Math.Max(18, (int)Math.Round(24 * Scale));
        int iconX = (railW - iconSize) / 2;
        int[] iconYs =
        [
            (int)Math.Round(18 * Scale),
            (int)Math.Round(74 * Scale),
            (int)Math.Round(128 * Scale),
            (int)Math.Round(182 * Scale)
        ];
        FillSolid(hdc, iconX, iconYs[0], iconX + iconSize, iconYs[0] + iconSize, Rgb(90, 155, 235));
        FillSolid(hdc, iconX, iconYs[1], iconX + iconSize, iconYs[1] + iconSize, activeIconCol);
        FillSolid(hdc, iconX, iconYs[2], iconX + iconSize, iconYs[2] + iconSize, iconCol);
        FillSolid(hdc, iconX, iconYs[3], iconX + iconSize, iconYs[3] + iconSize, iconCol);

        if (_hasUnreadBadge)
        {
            int badgeR = Math.Max(6, (int)Math.Round(8 * Scale));
            int bx = iconX + iconSize - badgeR / 2;
            int by = iconYs[1] - badgeR / 2;
            nint bBrush = CreateSolidBrush(redBadge);
            nint bPen = CreatePen(0, 1, redBadge);
            nint oldB = SelectObject(hdc, bBrush);
            nint oldP = SelectObject(hdc, bPen);
            Ellipse(hdc, bx, by, bx + badgeR * 2, by + badgeR * 2);
            SelectObject(hdc, oldB);
            SelectObject(hdc, oldP);
            DeleteObject(bBrush);
            DeleteObject(bPen);
        }

        nint titleFont = CreateFontW((int)Math.Round(18 * Scale), 0, 0, 0, FW_BOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, "Microsoft YaHei UI");
        nint bodyFont = CreateFontW((int)Math.Round(15 * Scale), 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, "Microsoft YaHei UI");
        nint oldFont = SelectObject(hdc, bodyFont);
        SetBkMode(hdc, TRANSPARENT);

        // Top unread session row
        int rowTop = headerH + (int)Math.Round(6 * Scale);
        int rowBottom = rowTop + (int)Math.Round(56 * Scale);
        FillSolid(hdc, railW + 4, rowTop, railW + listW - 4, rowBottom, dark ? Rgb(54, 54, 58) : Rgb(226, 226, 226));
        if (_hasUnreadBadge)
        {
            FillSolid(hdc, railW + 10, rowTop + 10, railW + 20, rowTop + 20, redBadge);
        }
        string topRowTitle = CurrentTopSessionTitle;
        string topRowPreview = string.Equals(topRowTitle, _chatTitle, StringComparison.Ordinal)
            ? "请确认今天测试交付清单"
            : "最新资讯推送提醒";
        DrawTextBlock(hdc, topRowTitle, railW + 26, rowTop + 8, railW + listW - 10, rowTop + 30, textCol);
        DrawTextBlock(hdc, topRowPreview, railW + 26, rowTop + 32, railW + listW - 10, rowBottom - 4, subTextCol);

        // Chat header title + "聊天记录" + "..."
        SelectObject(hdc, titleFont);
        DrawTextBlock(hdc, _chatTitle, paneLeft + 18, (int)Math.Round(16 * Scale), paneRight - 140, headerH - 8, textCol);

        SelectObject(hdc, bodyFont);
        var histRect = GetChatHistoryClientRect();
        FillSolid(hdc, histRect.Left, histRect.Top, histRect.Right, histRect.Bottom, dark ? Rgb(55, 55, 60) : Rgb(230, 234, 240));
        DrawTextBlock(hdc, "聊天记录", histRect.Left + 4, histRect.Top + 4, histRect.Right - 4, histRect.Bottom - 2, textCol);

        var moreRect = GetMoreButtonClientRect();
        FillSolid(hdc, moreRect.Left, moreRect.Top, moreRect.Right, moreRect.Bottom, dark ? Rgb(55, 55, 60) : Rgb(230, 234, 240));
        DrawTextBlock(hdc, "...", moreRect.Left + 6, moreRect.Top + 2, moreRect.Right - 4, moreRect.Bottom - 2, textCol);

        // Chat message bubbles (high-contrast text for RapidOcrEngine)
        int msgX = paneLeft + 24;
        int msgY = headerH + (int)Math.Round(28 * Scale);
        FillSolid(hdc, msgX, msgY, paneRight - 40, msgY + (int)Math.Round(40 * Scale), dark ? Rgb(44, 44, 48) : Rgb(255, 255, 255));
        DrawTextBlock(hdc, "客户消息: 请确认今天测试交付清单", msgX + 12, msgY + 10, paneRight - 48, msgY + (int)Math.Round(36 * Scale), textCol);

        int msgY2 = msgY + (int)Math.Round(56 * Scale);
        FillSolid(hdc, msgX, msgY2, paneRight - 40, msgY2 + (int)Math.Round(40 * Scale), dark ? Rgb(44, 72, 54) : Rgb(149, 236, 105));
        DrawTextBlock(hdc, "工作台回复: 已完成核对并同步服务端", msgX + 12, msgY2 + 10, paneRight - 48, msgY2 + (int)Math.Round(36 * Scale), Rgb(20, 20, 20));

        // Optional ~25%W right sidebar (Group info vs Private contact card entry)
        if (_sidebarExpanded)
        {
            int sbLeft = Width - GetSidebarWidth();
            FillSolid(hdc, sbLeft, headerH + 1, sbLeft + 1, Height, dividerCol);
            FillSolid(hdc, sbLeft + 1, headerH + 1, Width, Height, dark ? Rgb(34, 34, 36) : Rgb(250, 250, 250));
            if (_isGroup)
            {
                int sy = headerH + (int)Math.Round(20 * Scale);
                int step = (int)Math.Round(42 * Scale);
                DrawTextBlock(hdc, "搜索群成员", sbLeft + 16, sy, Width - 16, sy + 28, subTextCol);
                DrawTextBlock(hdc, "群聊名称", sbLeft + 16, sy + step, Width - 16, sy + step + 24, subTextCol);
                DrawTextBlock(hdc, StripMemberCount(_chatTitle), sbLeft + 16, sy + step + 22, Width - 16, sy + step + 48, textCol);
                DrawTextBlock(hdc, "群公告", sbLeft + 16, sy + step * 2 + 18, Width - 16, sy + step * 2 + 42, subTextCol);
                DrawTextBlock(hdc, "我在本群的昵称", sbLeft + 16, sy + step * 3 + 18, Width - 16, sy + step * 3 + 42, subTextCol);
            }
            else
            {
                var avRect = GetPrivateSidebarAvatarClientRect();
                FillSolid(hdc, avRect.Left, avRect.Top, avRect.Right, avRect.Bottom, Rgb(72, 148, 224));
                FillSolid(hdc, avRect.Left + 8, avRect.Top + 8, avRect.Right - 8, avRect.Bottom - 8, Rgb(235, 245, 255));

                int addLeft = avRect.Right + (int)Math.Round(16 * Scale);
                int addSize = avRect.Right - avRect.Left;
                FillSolid(hdc, addLeft, avRect.Top, addLeft + addSize, avRect.Bottom, dark ? Rgb(52, 52, 56) : Rgb(236, 238, 242));
                DrawTextBlock(hdc, "+", addLeft + addSize / 3, avRect.Top + addSize / 4, addLeft + addSize - 4, avRect.Bottom - 4, subTextCol);

                int nameTop = avRect.Bottom + (int)Math.Round(6 * Scale);
                DrawTextBlock(hdc, _chatTitle, avRect.Left, nameTop, Width - 12, nameTop + (int)Math.Round(24 * Scale), textCol);

                int row1Top = nameTop + (int)Math.Round(36 * Scale);
                int rowStep = (int)Math.Round(36 * Scale);
                DrawTextBlock(hdc, "查找聊天内容", sbLeft + 16, row1Top, Width - 12, row1Top + 26, textCol);
                DrawTextBlock(hdc, "消息免打扰", sbLeft + 16, row1Top + rowStep, Width - 12, row1Top + rowStep + 26, subTextCol);
                DrawTextBlock(hdc, "置顶聊天", sbLeft + 16, row1Top + rowStep * 2, Width - 12, row1Top + rowStep * 2 + 26, subTextCol);
            }
        }

        SelectObject(hdc, oldFont);
        DeleteObject(titleFont);
        DeleteObject(bodyFont);
    }

    private void PaintPopupSurface(nint hdc)
    {
        uint bg = Rgb(248, 248, 248);
        uint headerBg = Rgb(255, 255, 255);
        uint selBg = _popupSelectionActive ? Rgb(210, 232, 255) : Rgb(255, 255, 255);
        uint textCol = Rgb(28, 28, 28);
        uint btnBg = Rgb(7, 193, 96);

        int headerH = (int)Math.Round(54 * Scale);
        int footerH = (int)Math.Round(58 * Scale);

        FillSolid(hdc, 0, 0, PopupWidth, PopupHeight, bg);
        FillSolid(hdc, 0, 0, PopupWidth, headerH, headerBg);
        FillSolid(hdc, 16, headerH + 8, PopupWidth - 16, PopupHeight - footerH, selBg);

        nint font = CreateFontW((int)Math.Round(16 * Scale), 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, "Microsoft YaHei UI");
        nint oldFont = SelectObject(hdc, font);
        SetBkMode(hdc, TRANSPARENT);

        DrawTextBlock(hdc, $"{StripMemberCount(_chatTitle)}的聊天记录", 16, 14, PopupWidth - 16, headerH - 8, textCol);
        DrawTextBlock(hdc, "客户张三: 请确认今天测试交付清单", 28, headerH + 22, PopupWidth - 28, headerH + 54, textCol);
        DrawTextBlock(hdc, "客服小美: 已完成核对并同步服务端", 28, headerH + 66, PopupWidth - 28, headerH + 98, textCol);
        DrawTextBlock(hdc, "客户张三: 收到谢谢", 28, headerH + 110, PopupWidth - 28, headerH + 142, textCol);

        var copyRect = GetPopupCopyClientRect();
        FillSolid(hdc, copyRect.Left, copyRect.Top, copyRect.Right, copyRect.Bottom, btnBg);
        DrawTextBlock(hdc, "复制", copyRect.Left + 26, copyRect.Top + 6, copyRect.Right - 8, copyRect.Bottom - 4, Rgb(255, 255, 255));

        SelectObject(hdc, oldFont);
        DeleteObject(font);
    }

    private void PaintProfileCardSurface(nint hdc)
    {
        bool dark = _darkTheme;
        uint borderCol = dark ? Rgb(78, 78, 84) : Rgb(210, 214, 220);
        uint bg = dark ? Rgb(40, 40, 44) : Rgb(255, 255, 255);
        uint textCol = dark ? Rgb(240, 240, 240) : Rgb(24, 24, 24);
        uint subCol = dark ? Rgb(175, 175, 182) : Rgb(105, 108, 115);
        uint btnBg = Rgb(7, 193, 96);

        FillSolid(hdc, 0, 0, ProfileCardWidth, ProfileCardHeight, borderCol);
        FillSolid(hdc, 2, 2, ProfileCardWidth - 2, ProfileCardHeight - 2, bg);

        int pad = (int)Math.Round(20 * Scale);
        int avSize = Math.Clamp((int)Math.Round(48 * Scale), 36, 92);
        FillSolid(hdc, pad, pad, pad + avSize, pad + avSize, Rgb(72, 148, 224));

        nint titleFont = CreateFontW((int)Math.Round(18 * Scale), 0, 0, 0, FW_BOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, "Microsoft YaHei UI");
        nint bodyFont = CreateFontW((int)Math.Round(15 * Scale), 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, "Microsoft YaHei UI");
        nint oldFont = SelectObject(hdc, titleFont);
        SetBkMode(hdc, TRANSPARENT);

        DrawTextBlock(hdc, _chatTitle, pad + avSize + 14, pad + 6, ProfileCardWidth - pad, pad + 34, textCol);

        SelectObject(hdc, bodyFont);
        int y = pad + avSize + (int)Math.Round(18 * Scale);
        int step = (int)Math.Round(30 * Scale);
        DrawTextBlock(hdc, $"昵称: {_chatTitle}", pad, y, ProfileCardWidth - pad, y + 26, subCol);
        y += step;
        DrawTextBlock(hdc, "微信号: wxid_mock_zhangsan", pad, y, ProfileCardWidth - pad, y + 26, textCol);
        y += step;
        DrawTextBlock(hdc, "地区: 上海 浦东新区", pad, y, ProfileCardWidth - pad, y + 26, textCol);
        y += step;
        DrawTextBlock(hdc, "朋友资料", pad, y, ProfileCardWidth - pad, y + 26, subCol);
        y += step;
        DrawTextBlock(hdc, "共同群聊: 2个", pad, y, ProfileCardWidth - pad, y + 26, textCol);
        y += step;
        DrawTextBlock(hdc, "来源: 通过扫一扫添加", pad, y, ProfileCardWidth - pad, y + 26, textCol);

        int btnW = Math.Clamp((int)Math.Round(110 * Scale), 86, ProfileCardWidth - pad * 2);
        int btnH = Math.Clamp((int)Math.Round(34 * Scale), 26, 60);
        int btnX = (ProfileCardWidth - btnW) / 2;
        int btnY = ProfileCardHeight - btnH - (int)Math.Round(20 * Scale);
        FillSolid(hdc, btnX, btnY, btnX + btnW, btnY + btnH, btnBg);
        DrawTextBlock(hdc, "发消息", btnX + 26, btnY + 6, btnX + btnW - 8, btnY + btnH - 4, Rgb(255, 255, 255));

        SelectObject(hdc, oldFont);
        DeleteObject(titleFont);
        DeleteObject(bodyFont);
    }

    private RECT GetPrivateSidebarAvatarClientRect()
    {
        int sbLeft = Width - GetSidebarWidth();
        int headerH = (int)Math.Round(56 * Scale);
        int avSize = Math.Clamp((int)Math.Round(42 * Scale), 32, 88);
        int avLeft = sbLeft + (int)Math.Round(16 * Scale);
        int avTop = headerH + (int)Math.Round(16 * Scale);
        return new RECT { Left = avLeft, Top = avTop, Right = avLeft + avSize, Bottom = avTop + avSize };
    }

    private RECT GetPrivateSidebarAvatarHitClientRect()
    {
        var r = GetPrivateSidebarAvatarClientRect();
        int pad = Math.Max(6, (int)Math.Round(8 * Scale));
        return new RECT { Left = r.Left - pad, Top = r.Top - pad, Right = r.Right + pad, Bottom = r.Bottom + pad };
    }

    private RECT GetLeftRailRun1ClientRect()
    {
        int railW = Math.Clamp((int)Math.Round(56 * Scale), 42, 140);
        int topY = (int)Math.Round(72 * Scale);
        int h = Math.Max(24, (int)Math.Round(34 * Scale));
        return new RECT { Left = 8, Top = topY, Right = railW - 8, Bottom = topY + h };
    }

    private RECT GetTopSessionClientRect()
    {
        int railW = Math.Clamp((int)Math.Round(56 * Scale), 42, 140);
        int listW = Math.Clamp((int)Math.Round(240 * Scale), 160, Width / 3);
        int headerH = (int)Math.Round(56 * Scale);
        int rowH = (int)Math.Round(60 * Scale);
        return new RECT { Left = railW + 4, Top = headerH + 4, Right = railW + listW - 4, Bottom = headerH + 4 + rowH };
    }

    private RECT GetChatHistoryClientRect()
    {
        int rightMargin = (int)Math.Round(54 * Scale);
        int btnW = (int)Math.Round(68 * Scale);
        int btnH = (int)Math.Round(28 * Scale);
        int paneRight = _sidebarExpanded ? Width - GetSidebarWidth() : Width;
        int left = paneRight - rightMargin - btnW;
        int top = (int)Math.Round(14 * Scale);
        return new RECT { Left = left, Top = top, Right = left + btnW, Bottom = top + btnH };
    }

    private RECT GetMoreButtonClientRect()
    {
        int btnW = (int)Math.Round(34 * Scale);
        int btnH = (int)Math.Round(28 * Scale);
        int paneRight = _sidebarExpanded ? Width - GetSidebarWidth() : Width;
        int left = paneRight - btnW - (int)Math.Round(10 * Scale);
        int top = (int)Math.Round(14 * Scale);
        return new RECT { Left = left, Top = top, Right = left + btnW, Bottom = top + btnH };
    }

    private RECT GetPopupCopyClientRect()
    {
        int btnW = (int)Math.Round(96 * Scale);
        int btnH = (int)Math.Round(32 * Scale);
        int left = (PopupWidth - btnW) / 2;
        int top = PopupHeight - btnH - (int)Math.Round(12 * Scale);
        return new RECT { Left = left, Top = top, Right = left + btnW, Bottom = top + btnH };
    }

    private static bool Contains(RECT r, int x, int y) =>
        x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom;

    private static (int X, int Y) ExtractPoint(nint lParam)
    {
        long v = lParam.ToInt64();
        int x = unchecked((short)(v & 0xFFFF));
        int y = unchecked((short)((v >> 16) & 0xFFFF));
        return (x, y);
    }

    private static void FillSolid(nint hdc, int left, int top, int right, int bottom, uint color)
    {
        var r = new RECT { Left = left, Top = top, Right = right, Bottom = bottom };
        nint brush = CreateSolidBrush(color);
        FillRect(hdc, ref r, brush);
        DeleteObject(brush);
    }

    private static void DrawTextBlock(nint hdc, string text, int left, int top, int right, int bottom, uint color)
    {
        SetTextColor(hdc, color);
        var r = new RECT { Left = left, Top = top, Right = right, Bottom = bottom };
        DrawTextW(hdc, text, text.Length, ref r, 0x0000);
    }

    private void RecordFirstInputTimestamp()
    {
        Interlocked.CompareExchange(ref _firstInputTimestampTicks, Stopwatch.GetTimestamp(), 0);
    }

    private static void WriteClipboardText(string text)
    {
        bool opened = false;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(0))
            {
                opened = true;
                break;
            }
            Thread.Sleep(25);
        }
        if (!opened) return;
        try
        {
            EmptyClipboard();
            byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
            nint hMem = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes.Length);
            if (hMem == 0) return;
            nint ptr = GlobalLock(hMem);
            if (ptr != 0)
            {
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
                GlobalUnlock(hMem);
                SetClipboardData(CF_UNICODETEXT, hMem);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_createLiveWindows)
        {
            if (ProfileCardHwnd != 0)
            {
                PostMessageW(ProfileCardHwnd, WM_CLOSE, 0, 0);
            }
            if (PopupHwnd != 0)
            {
                PostMessageW(PopupHwnd, WM_CLOSE, 0, 0);
            }
            if (MainHwnd != 0)
            {
                PostMessageW(MainHwnd, WM_CLOSE, 0, 0);
            }
            if (_uiThread.IsAlive)
            {
                _uiThread.Join(TimeSpan.FromSeconds(3));
            }
            nint hInst = GetModuleHandleW(null);
            UnregisterClassW(_profileCardClassName, hInst);
            UnregisterClassW(_popupClassName, hInst);
            UnregisterClassW(_mainClassName, hInst);
        }
        _ready.Dispose();
    }
}
