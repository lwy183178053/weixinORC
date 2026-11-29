using System.Runtime.InteropServices;

namespace Client.Services
{
    /// <summary>
    /// Lightweight native Win32 system tray icon (Shell_NotifyIconW + hidden message window) for WinUI 3.
    /// Zero third-party NuGet dependencies, 100% PublishTrimmed-safe, handles TaskbarCreated recovery.
    /// </summary>
    public sealed class SystemTrayService : IDisposable
    {
        private const uint WM_USER = 0x0400;
        private const uint WM_TRAYICON = WM_USER + 0x51;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_LBUTTONDBLCLK = 0x0203;
        private const uint WM_RBUTTONUP = 0x0205;
        private const uint WM_CONTEXTMENU = 0x007B;
        private const uint WM_NULL = 0x0000;

        private const uint NIM_ADD = 0x00000000;
        private const uint NIM_MODIFY = 0x00000001;
        private const uint NIM_DELETE = 0x00000002;
        private const uint NIF_MESSAGE = 0x00000001;
        private const uint NIF_ICON = 0x00000002;
        private const uint NIF_TIP = 0x00000004;

        private const uint IMAGE_ICON = 1;
        private const uint LR_LOADFROMFILE = 0x00000010;
        private const uint LR_DEFAULTSIZE = 0x00000040;
        private static readonly nint IDI_APPLICATION = 32512;

        private const uint MF_STRING = 0x00000000;
        private const uint MF_SEPARATOR = 0x00000800;
        private const uint TPM_RETURNCMD = 0x0100;
        private const uint TPM_RIGHTBUTTON = 0x0002;

        private const uint CMD_SHOW_WINDOW = 1001;
        private const uint CMD_OPEN_CONNECTOR = 1002;
        private const uint CMD_TOGGLE_CONNECTOR = 1003;
        private const uint CMD_EXIT_APP = 1009;

        private delegate nint WndProcDelegate(nint hWnd, uint msg, nuint wParam, nint lParam);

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

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATAW
        {
            public uint cbSize;
            public nint hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public nint hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public nint hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern nint GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateWindowExW(
            uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight,
            nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyWindow(nint hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint DefWindowProcW(nint hWnd, uint uMsg, nuint wParam, nint lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessageW(string lpString);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint LoadIconW(nint hInstance, nint lpIconName);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(nint hIcon);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

        [DllImport("user32.dll")]
        private static extern nint CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

        [DllImport("user32.dll")]
        private static extern bool DestroyMenu(nint hMenu);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern uint TrackPopupMenuEx(nint hmenu, uint fuFlags, int x, int y, nint hwnd, nint lptpm);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

        private readonly WndProcDelegate _wndProc;
        private readonly string _className = $"ZhimeiTrayHost_{Environment.ProcessId}";
        private uint _taskbarCreatedMsg;
        private nint _msgHwnd;
        private nint _hIcon;
        private bool _ownsIcon;
        private bool _iconAdded;
        private string _tooltip = "智美 AI 微信连接器";
        private bool _disposed;

        public bool IsInitialized => _msgHwnd != 0 && _iconAdded;
        public Func<bool>? IsConnectorRunningProvider { get; set; }
        public event Action? ShowWindowRequested;
        public event Action? OpenConnectorPageRequested;
        public event Action? ToggleConnectorRequested;
        public event Action? ExitRequested;

        public SystemTrayService()
        {
            _wndProc = WndProc;
        }

        public void Initialize(string? iconPath = null, string? initialTooltip = null)
        {
            if (_disposed || _msgHwnd != 0) return;

            try
            {
                if (!string.IsNullOrWhiteSpace(initialTooltip))
                {
                    _tooltip = TruncateTip(initialTooltip);
                }

                nint hInstance = GetModuleHandleW(null);
                _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                    hInstance = hInstance,
                    lpszClassName = _className
                };
                _ = RegisterClassExW(ref wc);

                _msgHwnd = CreateWindowExW(
                    0, _className, "ZhimeiTrayHost", 0,
                    0, 0, 0, 0, 0, 0, hInstance, 0);
                if (_msgHwnd == 0) return;

                LoadTrayIcon(iconPath);
                AddOrUpdateNotifyIcon(NIM_ADD);
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("TRAY", $"初始化系统托盘失败：{ex.Message}");
            }
        }

        public void UpdateTooltip(string tooltip)
        {
            if (_disposed || _msgHwnd == 0) return;
            _tooltip = TruncateTip(tooltip);
            AddOrUpdateNotifyIcon(_iconAdded ? NIM_MODIFY : NIM_ADD);
        }

        private void LoadTrayIcon(string? iconPath)
        {
            if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
            {
                nint loaded = LoadImageW(0, iconPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
                if (loaded != 0)
                {
                    _hIcon = loaded;
                    _ownsIcon = true;
                    return;
                }
            }
            _hIcon = LoadIconW(0, IDI_APPLICATION);
            _ownsIcon = false;
        }

        private void AddOrUpdateNotifyIcon(uint message)
        {
            if (_msgHwnd == 0) return;
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _msgHwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_TRAYICON,
                hIcon = _hIcon,
                szTip = _tooltip,
                szInfo = string.Empty,
                szInfoTitle = string.Empty
            };
            bool ok = Shell_NotifyIconW(message, ref nid);
            if (message == NIM_ADD) _iconAdded = ok;
        }

        private nint WndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
        {
            if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
            {
                AddOrUpdateNotifyIcon(NIM_ADD);
                return 0;
            }

            if (msg == WM_TRAYICON)
            {
                uint ev = (uint)(lParam.ToInt64() & 0xFFFF);
                if (ev is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
                {
                    ShowWindowRequested?.Invoke();
                }
                else if (ev is WM_RBUTTONUP or WM_CONTEXTMENU)
                {
                    ShowContextMenu();
                }
                return 0;
            }

            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private void ShowContextMenu()
        {
            if (_msgHwnd == 0) return;
            nint menu = CreatePopupMenu();
            if (menu == 0) return;

            try
            {
                bool running = IsConnectorRunningProvider?.Invoke() ?? false;
                AppendMenuW(menu, MF_STRING, CMD_SHOW_WINDOW, "显示主窗口");
                AppendMenuW(menu, MF_STRING, CMD_OPEN_CONNECTOR, "打开智美 IM 连接器面板");
                AppendMenuW(menu, MF_SEPARATOR, 0, null);
                AppendMenuW(menu, MF_STRING, CMD_TOGGLE_CONNECTOR, running ? "停止智美连接器" : "启动智美连接器");
                AppendMenuW(menu, MF_SEPARATOR, 0, null);
                AppendMenuW(menu, MF_STRING, CMD_EXIT_APP, "退出程序");

                _ = GetCursorPos(out var pt);
                _ = SetForegroundWindow(_msgHwnd);
                uint cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, _msgHwnd, 0);
                _ = PostMessageW(_msgHwnd, WM_NULL, 0, 0);

                switch (cmd)
                {
                    case CMD_SHOW_WINDOW:
                        ShowWindowRequested?.Invoke();
                        break;
                    case CMD_OPEN_CONNECTOR:
                        ShowWindowRequested?.Invoke();
                        OpenConnectorPageRequested?.Invoke();
                        break;
                    case CMD_TOGGLE_CONNECTOR:
                        ToggleConnectorRequested?.Invoke();
                        break;
                    case CMD_EXIT_APP:
                        ExitRequested?.Invoke();
                        break;
                }
            }
            finally
            {
                _ = DestroyMenu(menu);
            }
        }

        private static string TruncateTip(string s)
        {
            string clean = (s ?? string.Empty).Trim();
            return clean.Length > 120 ? clean[..120] : clean;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_msgHwnd != 0 && _iconAdded)
                {
                    var nid = new NOTIFYICONDATAW
                    {
                        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                        hWnd = _msgHwnd,
                        uID = 1,
                        szTip = string.Empty,
                        szInfo = string.Empty,
                        szInfoTitle = string.Empty
                    };
                    _ = Shell_NotifyIconW(NIM_DELETE, ref nid);
                    _iconAdded = false;
                }
                if (_msgHwnd != 0)
                {
                    _ = DestroyWindow(_msgHwnd);
                    _msgHwnd = 0;
                }
                if (_ownsIcon && _hIcon != 0)
                {
                    _ = DestroyIcon(_hIcon);
                    _hIcon = 0;
                }
            }
            catch { }
        }
    }
}
