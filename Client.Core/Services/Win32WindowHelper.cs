using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.Graphics;
using Windows.Graphics.Imaging;

namespace Client.Services
{
    internal static class Win32WindowHelper
    {
        internal delegate bool EnumWindowsProc(nint hWnd, nint lParam);

        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public int Width => Right - Left;
            public int Height => Bottom - Top;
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

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion u;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public nuint dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public nuint dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        internal const int SW_HIDE = 0;
        internal const int SW_SHOWNORMAL = 1;
        internal const int SW_SHOW = 5;
        internal const int SW_MINIMIZE = 6;
        internal const int SW_RESTORE = 9;

        private const uint INPUT_MOUSE = 0;
        private const uint INPUT_KEYBOARD = 1;
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;
        internal const ushort VK_BACK = 0x08;
        internal const ushort VK_RETURN = 0x0D;
        internal const ushort VK_CONTROL = 0x11;
        internal const ushort VK_MENU = 0x12;
        internal const ushort VK_ESCAPE = 0x1B;
        internal const ushort VK_HOME = 0x24;
        internal const ushort VK_DOWN = 0x28;
        internal const ushort VK_A = 0x41;
        internal const ushort VK_F = 0x46;
        internal const ushort VK_V = 0x56;
        internal const ushort VK_W = 0x57;
        private const uint CF_UNICODETEXT = 13;
        private const uint CF_HDROP = 15;
        private const uint GMEM_MOVEABLE = 0x0002;
        private const uint GMEM_ZEROINIT = 0x0040;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private static readonly nint HWND_TOPMOST = new(-1);
        private static readonly nint HWND_NOTOPMOST = new(-2);
        private const int WHEEL_DELTA = 120;
        private const uint WM_MOUSEMOVE = 0x0200;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP = 0x0202;
        private const nuint MK_LBUTTON = 0x0001;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int DWMWA_CLOAK = 13;
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint TOKEN_QUERY = 0x0008;
        private const int TokenElevation = 20;

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_ELEVATION
        {
            public uint TokenIsElevated;
        }

        private const uint BI_RGB = 0;
        private const uint DIB_RGB_COLORS = 0;
        private const int SRCCOPY = 0x00CC0020;
        private const int CAPTUREBLT = 0x40000000;
        private const int OFN_FILEMUSTEXIST = 0x00001000;
        private const int OFN_PATHMUSTEXIST = 0x00000800;
        private const int OFN_NOCHANGEDIR = 0x00000008;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OPENFILENAME
        {
            public int lStructSize;
            public nint hwndOwner;
            public nint hInstance;
            public string lpstrFilter;
            public string? lpstrCustomFilter;
            public int nMaxCustFilter;
            public int nFilterIndex;
            public nint lpstrFile;
            public int nMaxFile;
            public nint lpstrFileTitle;
            public int nMaxFileTitle;
            public string? lpstrInitialDir;
            public string? lpstrTitle;
            public int Flags;
            public short nFileOffset;
            public short nFileExtension;
            public string? lpstrDefExt;
            public nint lCustData;
            public nint lpfnHook;
            public string? lpTemplateName;
            public nint pvReserved;
            public int dwReserved;
            public int FlagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetOpenFileName(ref OPENFILENAME lpofn);

        internal static string? PickImageFilePath(nint ownerHwnd) =>
            PickFilePath(
                ownerHwnd,
                "图片文件 (*.png;*.jpg;*.jpeg;*.bmp)\0*.png;*.jpg;*.jpeg;*.bmp\0所有文件 (*.*)\0*.*\0\0",
                "选择需要识别的图片");

        internal static string? PickAudioFilePath(nint ownerHwnd) =>
            PickFilePath(
                ownerHwnd,
                "音频文件 (*.wav;*.mp3;*.m4a;*.silk;*.amr;*.ogg;*.aac;*.wma)\0*.wav;*.mp3;*.m4a;*.silk;*.amr;*.ogg;*.aac;*.wma\0所有文件 (*.*)\0*.*\0\0",
                "选择要发送为微信语音的音频文件");

        private static string? PickFilePath(nint ownerHwnd, string filter, string title)
        {
            const int maxChars = 4096;
            nint fileBuffer = Marshal.AllocHGlobal(maxChars * sizeof(char));
            try
            {
                // Zero-initialize first character so GetOpenFileName starts with an empty filename.
                Marshal.WriteInt16(fileBuffer, 0);
                var ofn = new OPENFILENAME
                {
                    lStructSize = Marshal.SizeOf<OPENFILENAME>(),
                    hwndOwner = ownerHwnd,
                    lpstrFilter = filter,
                    nFilterIndex = 1,
                    lpstrFile = fileBuffer,
                    nMaxFile = maxChars,
                    lpstrTitle = title,
                    Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR
                };

                return GetOpenFileName(ref ofn) ? Marshal.PtrToStringUni(fileBuffer) : null;
            }
            finally
            {
                Marshal.FreeHGlobal(fileBuffer);
            }
        }

        [DllImport("user32.dll")]
        internal static extern uint GetDpiForWindow(nint hwnd);

        [DllImport("user32.dll")]
        internal static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

        [DllImport("user32.dll")]
        internal static extern bool IsWindow(nint hWnd);

        [DllImport("user32.dll")]
        internal static extern bool IsWindowVisible(nint hWnd);

        [DllImport("user32.dll")]
        internal static extern bool IsIconic(nint hWnd);

        [DllImport("user32.dll")]
        internal static extern bool IsZoomed(nint hWnd);

        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const int WS_MAXIMIZEBOX = 0x00010000;
        private const int WS_THICKFRAME = 0x00040000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern int GetWindowLong32(nint hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern nint GetWindowLongPtr64(nint hWnd, int nIndex);

        private static long GetWindowStyleFlags(nint hWnd, int index)
        {
            if (hWnd == nint.Zero || !IsWindow(hWnd)) return 0;
            return nint.Size == 8
                ? GetWindowLongPtr64(hWnd, index).ToInt64()
                : GetWindowLong32(hWnd, index);
        }

        internal static bool IsWindowToolWindow(nint hWnd) =>
            (GetWindowStyleFlags(hWnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0;

        internal static bool IsWindowResizableOrMaximizable(nint hWnd)
        {
            long style = GetWindowStyleFlags(hWnd, GWL_STYLE);
            return (style & (WS_MAXIMIZEBOX | WS_THICKFRAME)) != 0;
        }

        /// <summary>
        /// Returns true if the window is hidden, minimized, squeezed into a tiny/collapsed floating strip,
        /// or edge-docked / pushed mostly off-screen (e.g. WeChat / WeCom auto-hide docked to monitor edge).
        /// </summary>
        internal static bool IsWindowCollapsedOrOffScreen(nint hWnd)
        {
            if (hWnd == nint.Zero || !IsWindow(hWnd)) return true;
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;

            if (!GetVisibleWindowRect(hWnd, out var visRect)) return true;
            if (visRect.Width < 360 || visRect.Height < 260) return true;

            nint hMon = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
            if (hMon == nint.Zero) return false;

            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(hMon, ref mi) || mi.rcWork.Width <= 0 || mi.rcWork.Height <= 0)
            {
                return false;
            }

            int interLeft = Math.Max(visRect.Left, mi.rcWork.Left);
            int interTop = Math.Max(visRect.Top, mi.rcWork.Top);
            int interRight = Math.Min(visRect.Right, mi.rcWork.Right);
            int interBottom = Math.Min(visRect.Bottom, mi.rcWork.Bottom);
            long interArea = (interRight > interLeft && interBottom > interTop)
                ? (long)(interRight - interLeft) * (interBottom - interTop)
                : 0;
            long fullArea = (long)visRect.Width * visRect.Height;
            return fullArea <= 0 || (double)interArea / fullArea < 0.65;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(nint hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

        internal static bool SetWindowCloaked(nint hWnd, bool cloaked)
        {
            if (hWnd == nint.Zero || !IsWindow(hWnd)) return false;
            int value = cloaked ? 1 : 0;
            return DwmSetWindowAttribute(hWnd, DWMWA_CLOAK, ref value, sizeof(int)) == 0;
        }

        [DllImport("user32.dll")]
        private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern nint WindowFromPoint(POINT point);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(nint hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(uint dwProcessId);

        [DllImport("user32.dll")]
        private static extern nint GetAncestor(nint hwnd, uint gaFlags);

        private const uint GA_ROOT = 2;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(nint hObject);

        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        private static readonly nint INVALID_HANDLE_VALUE = new(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public nuint th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32FirstW(nint hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32NextW(nint hSnapshot, ref PROCESSENTRY32W lppe);

        /// <summary>
        /// Returns PIDs of background child WXWork.exe subprocesses (--broker / --switch-account)
        /// whose parent process is another running WXWork.exe process.
        /// These child processes hold hidden, unpainted black WeWorkWindow handles that must NEVER be forced visible.
        /// </summary>
        internal static HashSet<int> GetChildSubprocessPidsByExeName(string exeFileName)
        {
            var result = new HashSet<int>();
            nint snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == nint.Zero || snap == INVALID_HANDLE_VALUE) return result;
            try
            {
                var matchingPids = new HashSet<int>();
                var parentByPid = new Dictionary<int, int>();

                var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (Process32FirstW(snap, ref entry))
                {
                    do
                    {
                        int pid = unchecked((int)entry.th32ProcessID);
                        int ppid = unchecked((int)entry.th32ParentProcessID);
                        if (string.Equals(entry.szExeFile, exeFileName, StringComparison.OrdinalIgnoreCase))
                        {
                            matchingPids.Add(pid);
                            parentByPid[pid] = ppid;
                        }
                    }
                    while (Process32NextW(snap, ref entry));
                }

                foreach (var kv in parentByPid)
                {
                    if (matchingPids.Contains(kv.Value))
                    {
                        result.Add(kv.Key);
                    }
                }
            }
            catch { }
            finally
            {
                _ = CloseHandle(snap);
            }
            return result;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(nint tokenHandle, int tokenInformationClass, out TOKEN_ELEVATION tokenInformation, int tokenInformationLength, out int returnLength);

        internal static bool GetVisibleWindowRect(nint hWnd, out RECT rect)
        {
            if (IsWindow(hWnd) && DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>()) == 0 && rect.Width > 0 && rect.Height > 0)
            {
                return true;
            }
            return GetWindowRect(hWnd, out rect);
        }

        private const int ERROR_ACCESS_DENIED = 5;

        internal static string? GetPrivilegeMismatchDetail(nint targetHwnd)
        {
            try
            {
                if (!IsWindow(targetHwnd)) return null;
                _ = GetWindowThreadProcessId(targetHwnd, out uint targetPid);
                if (targetPid == 0) return null;

                bool selfElevated = TryCheckProcessElevated((uint)Environment.ProcessId, out bool selfDenied);
                if (selfElevated) return null;

                bool targetElevated = TryCheckProcessElevated(targetPid, out bool targetDenied);
                if (targetElevated || targetDenied)
                {
                    return $"检测到微信 (PID {targetPid}) 正以「管理员权限」运行，而当前工作台为普通权限（{(targetDenied ? "OpenProcessToken=ACCESS_DENIED" : "TokenIsElevated=1")}）。" +
                           "Windows 安全机制 (UIPI) 会允许鼠标移动到微信按钮上触发悬停高亮，但会静默拦截所有模拟点击。\n" +
                           "解决方法：① 彻底退出微信后重新普通打开微信；或 ② 右键「以管理员身份运行」本工作台后再试。";
                }
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static bool TryCheckProcessElevated(uint pid, out bool accessDenied)
        {
            accessDenied = false;
            nint proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (proc == nint.Zero)
            {
                if (Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED)
                {
                    accessDenied = true;
                }
                return false;
            }
            try
            {
                if (!OpenProcessToken(proc, TOKEN_QUERY, out nint token))
                {
                    // A Medium-integrity process calling OpenProcessToken on a High-integrity (Admin) process
                    // receives ERROR_ACCESS_DENIED (5). That itself confirms the target process is elevated!
                    if (Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED)
                    {
                        accessDenied = true;
                    }
                    return false;
                }
                try
                {
                    if (GetTokenInformation(token, TokenElevation, out var elev, Marshal.SizeOf<TOKEN_ELEVATION>(), out _))
                    {
                        return elev.TokenIsElevated != 0;
                    }
                    return false;
                }
                finally
                {
                    _ = CloseHandle(token);
                }
            }
            finally
            {
                _ = CloseHandle(proc);
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(nint hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        internal static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern nint FindWindow(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern nint FindWindowEx(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

        [DllImport("user32.dll")]
        internal static extern bool ShowWindow(nint hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        internal static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll")]
        internal static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        internal static bool ForceBringToForeground(nint hWnd)
        {
            if (!IsWindow(hWnd)) return false;

            // Fast path: if the window is ALREADY visible, un-minimized, and foreground,
            // return immediately! Never call AttachThreadInput or SetWindowPos(TOPMOST) on an
            // already-active Qt6 WeChat window (attaching a windowless background thread to Qt6's
            // active UI/IME/popup queue can freeze WeChat's mouse & keyboard input).
            if (IsWindowVisible(hWnd) && !IsIconic(hWnd) && GetForegroundWindow() == hWnd)
            {
                return true;
            }

            if (IsIconic(hWnd))
            {
                _ = ShowWindow(hWnd, SW_RESTORE);
            }
            else if (!IsWindowVisible(hWnd))
            {
                // NEVER call raw ShowWindow(SW_SHOW) on a tray-hidden Qt 6 window (mmui::MainWindow):
                // it flips WS_VISIBLE behind Qt's back while QWidget::isVisible() stays false, freezing the UI!
                if (TrayWindowWaker.IsQtWindow(hWnd))
                {
                    if (!TrayWindowWaker.TryWakeHiddenWindowNatively(hWnd, isEnterprise: false))
                    {
                        return false;
                    }
                }
                else
                {
                    _ = ShowWindow(hWnd, SW_RESTORE);
                }
            }

            uint targetThread = GetWindowThreadProcessId(hWnd, out uint targetPid);
            if (targetPid != 0)
            {
                _ = AllowSetForegroundWindow(targetPid);
            }

            // First try clean, non-invasive Win32 activation WITHOUT AttachThreadInput
            _ = BringWindowToTop(hWnd);
            _ = SetForegroundWindow(hWnd);
            if (GetForegroundWindow() == hWnd)
            {
                return IsWindowVisible(hWnd) && !IsIconic(hWnd);
            }

            // Only fall back to brief AttachThreadInput if Windows foreground lock refused activation,
            // NEVER double-attaching the same thread and NEVER calling SetWindowPos while attached!
            nint fg = GetForegroundWindow();
            uint curThread = GetCurrentThreadId();
            uint fgThread = fg != nint.Zero ? GetWindowThreadProcessId(fg, out _) : 0;

            bool attachedFg = false;
            bool attachedTarget = false;
            try
            {
                if (fgThread != 0 && fgThread != curThread)
                {
                    attachedFg = AttachThreadInput(curThread, fgThread, true);
                }
                if (targetThread != 0 && targetThread != curThread && targetThread != fgThread)
                {
                    attachedTarget = AttachThreadInput(curThread, targetThread, true);
                }

                _ = BringWindowToTop(hWnd);
                _ = SetForegroundWindow(hWnd);
            }
            finally
            {
                if (attachedTarget) _ = AttachThreadInput(curThread, targetThread, false);
                if (attachedFg) _ = AttachThreadInput(curThread, fgThread, false);
            }

            // If foreground lock STILL held another window above target, perform Z-order bump ONLY AFTER detaching
            // (and never pass SWP_SHOWWINDOW here so we can't accidentally unhide a hidden Qt window behind Qt's back).
            if (GetForegroundWindow() != hWnd && IsWindowVisible(hWnd))
            {
                _ = SetWindowPos(hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                _ = SetWindowPos(hWnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                _ = BringWindowToTop(hWnd);
                _ = SetForegroundWindow(hWnd);
            }

            return IsWindowVisible(hWnd) && !IsIconic(hWnd);
        }

        /// <summary>
        /// Ensures the target window is genuinely the ACTIVE foreground window (not merely on top visually).
        /// Fast-returns immediately when already foreground so active Qt6 popups/IME are never disrupted;
        /// if Windows foreground lock prevented SetForegroundWindow from activating Qt/WeChat,
        /// performs one real mouse click on a safe neutral titlebar spot to activate it cleanly.
        /// </summary>
        internal static bool EnsureWindowTrulyActive(nint hWnd, bool humanJitter = false)
        {
            if (!IsWindow(hWnd)) return false;
            if (IsWindowVisible(hWnd) && !IsIconic(hWnd) && GetForegroundWindow() == hWnd)
            {
                return true;
            }

            _ = ForceBringToForeground(hWnd);
            if (GetForegroundWindow() == hWnd) return true;

            Thread.Sleep(humanJitter ? Random.Shared.Next(48, 82) : 60);
            if (GetForegroundWindow() == hWnd) return true;

            if (GetVisibleWindowRect(hWnd, out var visRect) && visRect.Width > 200 && visRect.Height > 120)
            {
                uint dpi = GetDpiForWindow(hWnd);
                double scale = dpi > 0 ? dpi / 96.0 : 1.0;
                int safeX = visRect.Left + (int)Math.Round(visRect.Width * 0.62);
                int safeY = visRect.Top + (int)Math.Round(12 * scale);

                // Only click the neutral titlebar if the point actually belongs to this window's process
                if (IsPointOwnedByWindowProcess(safeX, safeY, hWnd))
                {
                    SendHardwareLeftClick(safeX, safeY, holdMs: humanJitter ? Random.Shared.Next(38, 64) : 45, humanJitter: humanJitter);
                    Thread.Sleep(humanJitter ? Random.Shared.Next(90, 140) : 110);
                }
            }

            if (GetForegroundWindow() != hWnd)
            {
                _ = ForceBringToForeground(hWnd);
                Thread.Sleep(humanJitter ? Random.Shared.Next(48, 82) : 60);
            }
            return GetForegroundWindow() == hWnd;
        }

        internal static bool IsPointOwnedByWindowProcess(int screenX, int screenY, nint expectedHwnd)
        {
            if (!IsWindow(expectedHwnd)) return false;
            _ = GetWindowThreadProcessId(expectedHwnd, out uint expectedPid);
            if (expectedPid == 0) return false;
            nint hit = WindowFromPoint(new POINT { X = screenX, Y = screenY });
            if (hit == nint.Zero) return false;
            _ = GetWindowThreadProcessId(hit, out uint hitPid);
            return hitPid == expectedPid;
        }

        [DllImport("user32.dll")]
        internal static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        internal static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        internal static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private const uint WM_CLOSE = 0x0010;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(nint hWnd, uint msg, nuint wParam, nint lParam);

        internal static bool PostCloseMessage(nint hWnd)
        {
            if (hWnd == nint.Zero || !IsWindow(hWnd)) return false;
            return PostMessage(hWnd, WM_CLOSE, 0, nint.Zero);
        }

        /// <summary>
        /// Wakes an already-running window in-place from system tray (SW_HIDE), taskbar minimize (IsIconic),
        /// compact small window, or off-screen edge-docking WITHOUT ever spawning a new process.
        /// For tray-hidden windows (especially Qt 6 WeChat 4.x <c>mmui::MainWindow</c>), wakes natively via
        /// Windows system tray icon / hotkey so Qt 6 executes its own <c>QWidget::show()</c> and never freezes.
        /// </summary>
        internal static bool WakeExistingWindow(
            nint hWnd,
            int standardLogicalW,
            int standardLogicalH,
            bool isEnterprise = false)
        {
            if (hWnd == nint.Zero || !IsWindow(hWnd)) return false;

            bool wasHidden = !IsWindowVisible(hWnd);
            bool wasMin = IsIconic(hWnd);
            bool isQt = TrayWindowWaker.IsQtWindow(hWnd);

            if (wasHidden)
            {
                // First wake through the app's own native tray icon (and Ctrl+Alt+W fallback for personal WeChat)
                // so Qt 6 / WeCom executes its own show() handler with full internal state synchronization.
                bool wokeNatively = TrayWindowWaker.TryWakeHiddenWindowNatively(hWnd, isEnterprise);
                if (!wokeNatively && !IsWindowVisible(hWnd))
                {
                    if (isQt)
                    {
                        AppServices.Logs.Warn("WIN",
                            "未能通过系统托盘或快捷键原生唤起隐藏的微信 4.x (Qt6) 主窗口；已禁止强行调用 ShowWindow(SW_SHOW) 以免造成微信界面卡死。");
                        return false;
                    }

                    // Non-Qt legacy fallback (WeChat 3.x DirectUI / WeCom WeWorkWindow)
                    _ = ShowWindow(hWnd, SW_RESTORE);
                    Thread.Sleep(160);
                }

                if (IsWindowVisible(hWnd) && IsIconic(hWnd))
                {
                    _ = ShowWindow(hWnd, SW_RESTORE);
                    Thread.Sleep(160);
                }
            }
            else if (wasMin)
            {
                // Taskbar-minimized window: Qt keeps QWidget::isVisible()==true, so a single SW_RESTORE is safe and clean.
                _ = ShowWindow(hWnd, SW_RESTORE);
                Thread.Sleep(180);
            }

            if (!IsWindowVisible(hWnd)) return false;

            if (IsWindowCollapsedOrOffScreen(hWnd))
            {
                _ = EnsureFixedOcrWindowLayout(hWnd, standardLogicalW, standardLogicalH);
                Thread.Sleep(160);
            }

            _ = ForceBringToForeground(hWnd);
            return IsWindowVisible(hWnd) && !IsIconic(hWnd);
        }

        /// <summary>
        /// Fast safety check for tray-restored WeCom windows: detects an unpainted solid-black helper frame
        /// so we can immediately re-hide it instead of leaving a black rectangle on the user's desktop.
        /// </summary>
        internal static bool LooksLikeUnpaintedBlackWindow(nint hWnd)
        {
            try
            {
                if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return false;
                if (!GetVisibleWindowRect(hWnd, out var rect) || rect.Width < 200 || rect.Height < 160) return false;

                int insetX = Math.Min(40, rect.Width / 6);
                int insetY = Math.Min(40, rect.Height / 6);
                int sampleW = Math.Max(40, rect.Width - insetX * 2);
                int sampleH = Math.Max(40, rect.Height - insetY * 2);
                byte[]? bgra = CaptureScreenRectBgra(rect.Left + insetX, rect.Top + insetY, sampleW, sampleH);
                if (bgra is null || bgra.Length < sampleW * sampleH * 4) return false;

                int total = 0;
                int nonBlack = 0;
                int stepX = Math.Max(1, sampleW / 12);
                int stepY = Math.Max(1, sampleH / 8);
                for (int y = 0; y < sampleH; y += stepY)
                {
                    int rowOff = y * sampleW * 4;
                    for (int x = 0; x < sampleW; x += stepX)
                    {
                        int off = rowOff + x * 4;
                        total++;
                        if (bgra[off] + bgra[off + 1] + bgra[off + 2] > 18)
                        {
                            nonBlack++;
                        }
                    }
                }
                return total >= 16 && nonBlack * 50 < total; // < 2% non-black pixels => solid black frame
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsEscapePressed() => (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0;

        internal const int StandardOcrWeChatLogicalWidth = 1040;
        internal const int StandardOcrWeChatLogicalHeight = 720;
        internal const int StandardOcrWeComLogicalWidth = 1120;
        internal const int StandardOcrWeComLogicalHeight = 760;

        /// <summary>
        /// Normalizes a WeChat or WeCom main window to a deterministic, fixed DPI-scaled size
        /// centered cleanly within its current monitor's work area before OCR/RPA operations.
        /// Skips resizing (returning false) when the window is already restored, inside work area,
        /// and within ±14px of the target visible dimensions so repeated sends never jump or flicker.
        /// </summary>
        internal static bool EnsureFixedOcrWindowLayout(nint hWnd, int logicalW, int logicalH)
        {
            if (!IsWindow(hWnd)) return false;

            bool restoredFromZoomOrMin = false;
            if (!IsWindowVisible(hWnd))
            {
                if (TrayWindowWaker.IsQtWindow(hWnd))
                {
                    if (!TrayWindowWaker.TryWakeHiddenWindowNatively(hWnd, isEnterprise: false))
                    {
                        return false;
                    }
                }
                else
                {
                    _ = ShowWindow(hWnd, SW_RESTORE);
                    Thread.Sleep(120);
                }
                restoredFromZoomOrMin = true;
            }
            else if (IsIconic(hWnd) || IsZoomed(hWnd))
            {
                _ = ShowWindow(hWnd, SW_RESTORE);
                Thread.Sleep(140);
                restoredFromZoomOrMin = true;
            }

            uint dpi = GetDpiForWindow(hWnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;

            int targetVisW = (int)Math.Round(logicalW * scale);
            int targetVisH = (int)Math.Round(logicalH * scale);
            int workLeft = 0, workTop = 0, workRight = 1920, workBottom = 1040;
            bool hasWork = false;

            nint hMon = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
            if (hMon != nint.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMon, ref mi) && mi.rcWork.Width > 300 && mi.rcWork.Height > 300)
                {
                    workLeft = mi.rcWork.Left;
                    workTop = mi.rcWork.Top;
                    workRight = mi.rcWork.Right;
                    workBottom = mi.rcWork.Bottom;
                    hasWork = true;

                    int maxW = Math.Max(460, mi.rcWork.Width - 24);
                    int maxH = Math.Max(380, mi.rcWork.Height - 24);
                    targetVisW = Math.Min(targetVisW, maxW);
                    targetVisH = Math.Min(targetVisH, maxH);
                }
            }

            bool hasRaw = GetWindowRect(hWnd, out var rawRect);
            bool hasVis = GetVisibleWindowRect(hWnd, out var visRect);
            if (!hasVis) visRect = rawRect;

            // Fast no-op check: already at fixed standard size and completely visible inside monitor work area
            if (!restoredFromZoomOrMin && hasRaw && visRect.Width > 200 && visRect.Height > 200)
            {
                bool sizeMatches = Math.Abs(visRect.Width - targetVisW) <= 14 &&
                                   Math.Abs(visRect.Height - targetVisH) <= 14;
                bool insideWork = !hasWork || (
                    visRect.Left >= workLeft - 4 &&
                    visRect.Top >= workTop - 4 &&
                    visRect.Right <= workRight + 4 &&
                    visRect.Bottom <= workBottom + 4);
                if (sizeMatches && insideWork)
                {
                    return false;
                }
            }

            int targetX = hasWork
                ? workLeft + Math.Max(8, (workRight - workLeft - targetVisW) / 2)
                : 80;
            int targetY = hasWork
                ? workTop + Math.Max(8, (workBottom - workTop - targetVisH) / 2)
                : 60;

            int finalX = targetX;
            int finalY = targetY;
            int finalW = targetVisW;
            int finalH = targetVisH;

            // Compensate for invisible DWM drop-shadow margins so visible client chrome hits exact dimensions
            if (hasRaw && hasVis)
            {
                int shadowL = Math.Max(0, visRect.Left - rawRect.Left);
                int shadowR = Math.Max(0, rawRect.Right - visRect.Right);
                int shadowT = Math.Max(0, visRect.Top - rawRect.Top);
                int shadowB = Math.Max(0, rawRect.Bottom - visRect.Bottom);
                if (shadowL + shadowR <= 60 && shadowT + shadowB <= 60)
                {
                    finalX -= shadowL;
                    finalY -= shadowT;
                    finalW += shadowL + shadowR;
                    finalH += shadowT + shadowB;
                }
            }

            if (!IsWindowVisible(hWnd)) return false;
            _ = SetWindowPos(hWnd, nint.Zero, finalX, finalY, finalW, finalH, SWP_NOZORDER | SWP_NOACTIVATE);
            return true;
        }

        private static bool TryComputeVirtualDesktopNormalized(int screenX, int screenY, out int normX, out int normY)
        {
            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            if (vw > 1 && vh > 1)
            {
                normX = Math.Clamp((int)Math.Round((screenX - vx) * 65535.0 / (vw - 1)), 0, 65535);
                normY = Math.Clamp((int)Math.Round((screenY - vy) * 65535.0 / (vh - 1)), 0, 65535);
                return true;
            }
            normX = 0;
            normY = 0;
            return false;
        }

        private static void MoveCursorAbsolute(int screenX, int screenY, bool humanJitter = false)
        {
            // Perform a short smooth multi-step cursor glide (~50ms total) when moving across the window,
            // avoiding unnatural 0ms cursor teleports while keeping automation responsive.
            if (GetCursorPos(out var cur))
            {
                double dx = screenX - cur.X;
                double dy = screenY - cur.Y;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist > 48)
                {
                    int steps = dist > 350 ? 4 : 3;
                    for (int i = 1; i < steps; i++)
                    {
                        double t = (double)i / steps;
                        double eased = t * t * (3 - 2 * t);
                        int jitterX = humanJitter ? Random.Shared.Next(-1, 2) : 0;
                        int jitterY = humanJitter ? Random.Shared.Next(-1, 2) : 0;
                        int ix = cur.X + (int)Math.Round((screenX - cur.X) * eased) + jitterX;
                        int iy = cur.Y + (int)Math.Round((screenY - cur.Y) * eased) + jitterY;
                        if (TryComputeVirtualDesktopNormalized(ix, iy, out int inx, out int iny))
                        {
                            var stepMove = new INPUT[1];
                            stepMove[0].type = INPUT_MOUSE;
                            stepMove[0].u.mi.dx = inx;
                            stepMove[0].u.mi.dy = iny;
                            stepMove[0].u.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
                            _ = SendInput(1, stepMove, Marshal.SizeOf<INPUT>());
                        }
                        Thread.Sleep(humanJitter ? Random.Shared.Next(5, 12) : 6);
                    }
                }
            }

            if (TryComputeVirtualDesktopNormalized(screenX, screenY, out int normX, out int normY))
            {
                var move = new INPUT[1];
                move[0].type = INPUT_MOUSE;
                move[0].u.mi.dx = normX;
                move[0].u.mi.dy = normY;
                move[0].u.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
                _ = SendInput(1, move, Marshal.SizeOf<INPUT>());
            }

            // Always follow up with exact physical SetCursorPos so rounding on virtual desktop never drifts even 1px
            _ = SetCursorPos(screenX, screenY);
        }

        internal static bool SendHardwareLeftClickAt(int screenX, int screenY, int holdMs = 45) =>
            SendHardwareLeftClick(screenX, screenY, holdMs);

        private static bool SendHardwareLeftClick(int screenX, int screenY, int holdMs, bool humanJitter = false)
        {
            MoveCursorAbsolute(screenX, screenY, humanJitter);
            Thread.Sleep(humanJitter ? Random.Shared.Next(50, 88) : 65);

            bool hasNorm = TryComputeVirtualDesktopNormalized(screenX, screenY, out int normX, out int normY);
            uint posFlags = hasNorm ? (MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK) : 0;

            var down = new INPUT[1];
            down[0].type = INPUT_MOUSE;
            down[0].u.mi.dx = normX;
            down[0].u.mi.dy = normY;
            down[0].u.mi.dwFlags = posFlags | MOUSEEVENTF_LEFTDOWN;
            uint sentDown = SendInput(1, down, Marshal.SizeOf<INPUT>());
            int errDown = sentDown == 0 ? Marshal.GetLastWin32Error() : 0;

            Thread.Sleep(humanJitter ? Random.Shared.Next(42, 72) : Math.Max(50, holdMs));

            var up = new INPUT[1];
            up[0].type = INPUT_MOUSE;
            up[0].u.mi.dx = normX;
            up[0].u.mi.dy = normY;
            up[0].u.mi.dwFlags = posFlags | MOUSEEVENTF_LEFTUP;
            uint sentUp = SendInput(1, up, Marshal.SizeOf<INPUT>());
            int errUp = sentUp == 0 ? Marshal.GetLastWin32Error() : 0;

            if (sentDown != 1 || sentUp != 1)
            {
                int err = errDown != 0 ? errDown : errUp;
                string deskTelemetry = FormatDesktopIsolationSuffix(err);
                AppServices.Logs.Warn("WIN32", $"SendInput 点击异常: sentDown={sentDown}(err={errDown}), sentUp={sentUp}(err={errUp}) at ({screenX},{screenY}){deskTelemetry}");
                return false;
            }
            return true;
        }

        internal static bool PostWindowLeftClickAt(nint fallbackHwnd, int screenX, int screenY, out int lastError)
        {
            lastError = 0;
            nint target = WindowFromPoint(new POINT { X = screenX, Y = screenY });
            if (target == nint.Zero || !IsWindow(target)) target = fallbackHwnd;
            if (target == nint.Zero || !IsWindow(target)) return false;

            var pt = new POINT { X = screenX, Y = screenY };
            if (!ScreenToClient(target, ref pt)) return false;

            nint lParam = new(((pt.Y & 0xFFFF) << 16) | (pt.X & 0xFFFF));
            bool okMove = PostMessage(target, WM_MOUSEMOVE, 0, lParam);
            if (!okMove) lastError = Marshal.GetLastWin32Error();
            Thread.Sleep(35);
            bool okDown = PostMessage(target, WM_LBUTTONDOWN, MK_LBUTTON, lParam);
            if (!okDown) lastError = Marshal.GetLastWin32Error();
            Thread.Sleep(55);
            bool okUp = PostMessage(target, WM_LBUTTONUP, 0, lParam);
            if (!okUp) lastError = Marshal.GetLastWin32Error();

            if (!okDown || !okUp)
            {
                AppServices.Logs.Warn("WIN32", $"PostMessage 点击失败: okDown={okDown}, okUp={okUp}, err={lastError} (err=5 代表权限不足/UIPI拦截)");
                return false;
            }
            return true;
        }

        internal sealed record ClickDiagnostic(
            int RequestedX,
            int RequestedY,
            int ActualCursorX,
            int ActualCursorY,
            bool ForegroundMatched,
            bool HitTargetProcess,
            string HitWindowClass,
            uint HitPid,
            uint SendDown,
            uint SendUp,
            int LastError)
        {
            public string Summary =>
                $"坐标=({RequestedX},{RequestedY}) 实落=({ActualCursorX},{ActualCursorY}) | 命中={HitWindowClass}(PID {HitPid}, 匹配={(HitTargetProcess ? "是" : "否")}) | 前景={(ForegroundMatched ? "是" : "否")} | SendInput={SendDown}/{SendUp}(err={LastError})";
        }

        internal static ClickDiagnostic LeftClickAt(int screenX, int screenY, nint expectedTargetHwnd = 0, string? debugLabel = null, bool skipReactivate = false, bool humanJitter = false)
        {
            bool active = true;
            if (expectedTargetHwnd != nint.Zero && IsWindow(expectedTargetHwnd))
            {
                if (!skipReactivate)
                {
                    active = EnsureWindowTrulyActive(expectedTargetHwnd, humanJitter);
                    if (!IsPointOwnedByWindowProcess(screenX, screenY, expectedTargetHwnd))
                    {
                        nint blocker = WindowFromPoint(new POINT { X = screenX, Y = screenY });
                        string blockerCls = blocker != nint.Zero ? GetWindowClassName(GetAncestor(blocker, GA_ROOT)) : "none";
                        AppServices.Logs.Warn("WIN32", $"点击坐标 ({screenX},{screenY}) 被窗口 {blockerCls} 遮挡，重新置顶目标窗口...");
                        _ = ForceBringToForeground(expectedTargetHwnd);
                        Thread.Sleep(humanJitter ? Random.Shared.Next(85, 135) : 100);
                        active = GetForegroundWindow() == expectedTargetHwnd;
                    }
                }
                else
                {
                    // Clicking an active floating popup belonging to the same process (e.g. WeChat search dropdown):
                    // do NOT reactivate main window, otherwise Qt dismisses the popup before the click lands!
                    active = IsPointOwnedByWindowProcess(screenX, screenY, expectedTargetHwnd);
                }
            }

            MoveCursorAbsolute(screenX, screenY, humanJitter);
            _ = GetCursorPos(out var actualPt);

            // Inspect which window & process sits directly under the click point BEFORE flashing overlay
            nint hitHwnd = WindowFromPoint(new POINT { X = screenX, Y = screenY });
            uint hitPid = 0;
            string hitCls = "none";
            if (hitHwnd != nint.Zero)
            {
                _ = GetWindowThreadProcessId(hitHwnd, out hitPid);
                hitCls = GetWindowClassName(GetAncestor(hitHwnd, GA_ROOT));
            }
            bool hitTarget = true;
            if (expectedTargetHwnd != nint.Zero && IsWindow(expectedTargetHwnd))
            {
                _ = GetWindowThreadProcessId(expectedTargetHwnd, out uint expPid);
                hitTarget = expPid != 0 && hitPid == expPid;
            }

            // Show click-through visual target reticle + action label pill right at the click point!
            ClickVisualOverlay.FlashAt(screenX, screenY, isWarning: !hitTarget || !active, label: debugLabel);

            Thread.Sleep(humanJitter ? Random.Shared.Next(28, 56) : 35);

            bool hasNorm = TryComputeVirtualDesktopNormalized(screenX, screenY, out int normX, out int normY);
            uint posFlags = hasNorm ? (MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK) : 0;

            var down = new INPUT[1];
            down[0].type = INPUT_MOUSE;
            down[0].u.mi.dx = normX;
            down[0].u.mi.dy = normY;
            down[0].u.mi.dwFlags = posFlags | MOUSEEVENTF_LEFTDOWN;
            uint sentDown = SendInput(1, down, Marshal.SizeOf<INPUT>());
            int lastErr = sentDown == 0 ? Marshal.GetLastWin32Error() : 0;

            Thread.Sleep(humanJitter ? Random.Shared.Next(36, 68) : 45);

            var up = new INPUT[1];
            up[0].type = INPUT_MOUSE;
            up[0].u.mi.dx = normX;
            up[0].u.mi.dy = normY;
            up[0].u.mi.dwFlags = posFlags | MOUSEEVENTF_LEFTUP;
            uint sentUp = SendInput(1, up, Marshal.SizeOf<INPUT>());
            if (sentUp == 0 && lastErr == 0) lastErr = Marshal.GetLastWin32Error();

            var diag = new ClickDiagnostic(
                screenX, screenY, actualPt.X, actualPt.Y,
                active, hitTarget, hitCls, hitPid,
                sentDown, sentUp, lastErr);

            string prefix = string.IsNullOrWhiteSpace(debugLabel) ? "点击" : debugLabel;
            if (sentDown != 1 || sentUp != 1 || !hitTarget)
            {
                string deskTelemetry = (sentDown != 1 || sentUp != 1) ? FormatDesktopIsolationSuffix(lastErr) : string.Empty;
                AppServices.Logs.Warn("CLICK", $"{prefix} [异常] | {diag.Summary}{deskTelemetry}");
                if ((sentDown != 1 || sentUp != 1) && expectedTargetHwnd != nint.Zero)
                {
                    _ = PostWindowLeftClickAt(expectedTargetHwnd, screenX, screenY, out _);
                }
            }

            return diag;
        }

        internal static ClickDiagnostic DoubleClickAt(
            int screenX,
            int screenY,
            nint expectedTargetHwnd = 0,
            string? debugLabel = null,
            bool skipReactivate = false,
            bool humanJitter = false)
        {
            var first = LeftClickAt(screenX, screenY, expectedTargetHwnd, debugLabel, skipReactivate, humanJitter);
            Thread.Sleep(humanJitter ? Random.Shared.Next(45, 82) : 55);

            bool hasNorm = TryComputeVirtualDesktopNormalized(screenX, screenY, out int normX, out int normY);
            uint posFlags = hasNorm ? (MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK) : 0;

            var down = new INPUT[1];
            down[0].type = INPUT_MOUSE;
            down[0].u.mi.dx = normX;
            down[0].u.mi.dy = normY;
            down[0].u.mi.dwFlags = posFlags | MOUSEEVENTF_LEFTDOWN;
            uint sentDown = SendInput(1, down, Marshal.SizeOf<INPUT>());
            int err2 = sentDown == 0 ? Marshal.GetLastWin32Error() : 0;

            Thread.Sleep(humanJitter ? Random.Shared.Next(28, 56) : 35);

            var up = new INPUT[1];
            up[0].type = INPUT_MOUSE;
            up[0].u.mi.dx = normX;
            up[0].u.mi.dy = normY;
            up[0].u.mi.dwFlags = posFlags | MOUSEEVENTF_LEFTUP;
            uint sentUp = SendInput(1, up, Marshal.SizeOf<INPUT>());
            if (sentUp == 0 && err2 == 0) err2 = Marshal.GetLastWin32Error();

            int mergedErr = err2 != 0 ? err2 : first.LastError;
            if (sentDown != 1 || sentUp != 1)
            {
                string prefix = string.IsNullOrWhiteSpace(debugLabel) ? "双击" : debugLabel;
                string deskTelemetry = FormatDesktopIsolationSuffix(mergedErr);
                AppServices.Logs.Warn("CLICK", $"{prefix} 第二击[异常] | SendInput={sentDown}/{sentUp}(err={mergedErr}) at ({screenX},{screenY}){deskTelemetry}");
            }

            return first with
            {
                SendDown = sentDown == 1 ? first.SendDown : sentDown,
                SendUp = sentUp == 1 ? first.SendUp : sentUp,
                LastError = mergedErr
            };
        }

        internal static ClickDiagnostic LeftDragAt(
            int startX,
            int startY,
            int endX,
            int endY,
            nint expectedTargetHwnd = 0,
            string? debugLabel = null,
            int steps = 16,
            int durationMs = 240,
            bool skipReactivate = false,
            bool humanJitter = false)
        {
            bool active = true;
            if (expectedTargetHwnd != nint.Zero && IsWindow(expectedTargetHwnd))
            {
                if (!skipReactivate)
                {
                    active = EnsureWindowTrulyActive(expectedTargetHwnd, humanJitter);
                    if (!IsPointOwnedByWindowProcess(startX, startY, expectedTargetHwnd))
                    {
                        _ = ForceBringToForeground(expectedTargetHwnd);
                        Thread.Sleep(humanJitter ? Random.Shared.Next(85, 135) : 100);
                        active = GetForegroundWindow() == expectedTargetHwnd;
                    }
                }
                else
                {
                    active = IsPointOwnedByWindowProcess(startX, startY, expectedTargetHwnd);
                }
            }

            MoveCursorAbsolute(startX, startY, humanJitter);
            _ = GetCursorPos(out var actualPt);

            nint hitHwnd = WindowFromPoint(new POINT { X = startX, Y = startY });
            uint hitPid = 0;
            string hitCls = "none";
            if (hitHwnd != nint.Zero)
            {
                _ = GetWindowThreadProcessId(hitHwnd, out hitPid);
                hitCls = GetWindowClassName(GetAncestor(hitHwnd, GA_ROOT));
            }
            bool hitTarget = true;
            if (expectedTargetHwnd != nint.Zero && IsWindow(expectedTargetHwnd))
            {
                _ = GetWindowThreadProcessId(expectedTargetHwnd, out uint expPid);
                hitTarget = expPid != 0 && hitPid == expPid;
            }

            string effectiveLabel = string.IsNullOrWhiteSpace(debugLabel) ? "下拉全选" : debugLabel.Trim();
            ClickVisualOverlay.FlashAt(startX, startY, isWarning: !hitTarget || !active, label: effectiveLabel);
            OcrVisualOverlay.UpdateDragTrail(new PointInt32(startX, startY), new PointInt32(endX, endY), effectiveLabel);

            Thread.Sleep(humanJitter ? Random.Shared.Next(28, 54) : 35);

            bool hasStartNorm = TryComputeVirtualDesktopNormalized(startX, startY, out int startNormX, out int startNormY);
            uint startPosFlags = hasStartNorm ? (MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK) : 0;

            var down = new INPUT[1];
            down[0].type = INPUT_MOUSE;
            down[0].u.mi.dx = startNormX;
            down[0].u.mi.dy = startNormY;
            down[0].u.mi.dwFlags = startPosFlags | MOUSEEVENTF_LEFTDOWN;
            uint sentDown = SendInput(1, down, Marshal.SizeOf<INPUT>());
            int lastErr = sentDown == 0 ? Marshal.GetLastWin32Error() : 0;

            int curX = startX;
            int curY = startY;
            uint sentUp = 0;
            try
            {
                if (sentDown == 1)
                {
                    Thread.Sleep(humanJitter ? Random.Shared.Next(28, 52) : 35);
                    int safeSteps = Math.Clamp(steps, 4, 48);
                    int stepDelayMs = Math.Clamp(durationMs / safeSteps, 8, 28);
                    for (int i = 1; i <= safeSteps; i++)
                    {
                        if (IsEscapePressed())
                        {
                            break;
                        }
                        double t = (double)i / safeSteps;
                        double eased = t * t * (3.0 - 2.0 * t);
                        curX = startX + (int)Math.Round((endX - startX) * eased);
                        curY = startY + (int)Math.Round((endY - startY) * eased);
                        if (TryComputeVirtualDesktopNormalized(curX, curY, out int stepNormX, out int stepNormY))
                        {
                            var move = new INPUT[1];
                            move[0].type = INPUT_MOUSE;
                            move[0].u.mi.dx = stepNormX;
                            move[0].u.mi.dy = stepNormY;
                            move[0].u.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
                            _ = SendInput(1, move, Marshal.SizeOf<INPUT>());
                        }
                        _ = SetCursorPos(curX, curY);
                        Thread.Sleep(humanJitter
                            ? Math.Clamp(Random.Shared.Next(stepDelayMs - 5, stepDelayMs + 7), 6, 36)
                            : stepDelayMs);
                    }
                    Thread.Sleep(humanJitter ? Random.Shared.Next(28, 54) : 35);
                }
            }
            finally
            {
                if (sentDown == 1)
                {
                    bool hasEndNorm = TryComputeVirtualDesktopNormalized(curX, curY, out int endNormX, out int endNormY);
                    uint endPosFlags = hasEndNorm ? (MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK) : 0;
                    var up = new INPUT[1];
                    up[0].type = INPUT_MOUSE;
                    up[0].u.mi.dx = endNormX;
                    up[0].u.mi.dy = endNormY;
                    up[0].u.mi.dwFlags = endPosFlags | MOUSEEVENTF_LEFTUP;
                    sentUp = SendInput(1, up, Marshal.SizeOf<INPUT>());
                    if (sentUp == 0 && lastErr == 0)
                    {
                        lastErr = Marshal.GetLastWin32Error();
                    }
                }
            }

            var diag = new ClickDiagnostic(
                startX, startY, actualPt.X, actualPt.Y,
                active, hitTarget, hitCls, hitPid,
                sentDown, sentUp, lastErr);

            if (sentDown != 1 || sentUp != 1 || !hitTarget)
            {
                string deskTelemetry = (sentDown != 1 || sentUp != 1) ? FormatDesktopIsolationSuffix(lastErr) : string.Empty;
                AppServices.Logs.Warn("CLICK", $"{effectiveLabel} 拖拽[异常] | {diag.Summary}{deskTelemetry}");
            }

            return diag;
        }

        internal static void ScrollWheelAt(int screenX, int screenY, int notches)
        {
            MoveCursorAbsolute(screenX, screenY);
            Thread.Sleep(40);
            var inputs = new INPUT[1];
            inputs[0].type = INPUT_MOUSE;
            inputs[0].u.mi.dwFlags = MOUSEEVENTF_WHEEL;
            inputs[0].u.mi.mouseData = unchecked((uint)(notches * WHEEL_DELTA));
            _ = SendInput(1, inputs, Marshal.SizeOf<INPUT>());
        }

        internal sealed record RailIconBounds(int CenterX, int CenterY, int Top, int Bottom, int Width, int Height);

        /// <summary>
        /// Visually detects the top icons on WeChat's left navigation rail directly from window pixels
        /// (Run 0 = Avatar, Run 1 = Messages, Run 2 = Contacts, Run 3 = Favorites...).
        /// Works across WeChat 3.x / 4.x, 100%~250% DPI, and Light / Dark themes without hardcoded offsets.
        /// </summary>
        internal static List<RailIconBounds> DetectWeChatLeftRailIcons(SoftwareBitmap bmp, double scale)
        {
            var results = new List<RailIconBounds>();
            int w = bmp.PixelWidth;
            int h = bmp.PixelHeight;
            if (w < 120 || h < 200) return results;

            byte[] pixels = CoreMediaImagingService.CopyBgraPixels(bmp);

            // Sample solid rail background color near the left inner edge (y in 25%..75%)
            int sampleX = Math.Clamp((int)Math.Round(5 * scale), 2, Math.Max(2, w / 20));
            var bSamples = new List<byte>(64);
            var gSamples = new List<byte>(64);
            var rSamples = new List<byte>(64);
            int yStartBg = (int)(h * 0.25);
            int yEndBg = (int)(h * 0.75);
            int stepBg = Math.Max(1, (yEndBg - yStartBg) / 48);
            for (int y = yStartBg; y < yEndBg; y += stepBg)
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

            // Auto-detect rail right boundary where the sidebar meets the white/dark chat list column
            int maxAllowed = Math.Max(34, w - 8);
            int minRailW = Math.Clamp((int)Math.Round(42 * scale), 24, Math.Max(24, maxAllowed - 10));
            int maxRailW = Math.Clamp((int)Math.Round(76 * scale), minRailW + 10, maxAllowed);
            int railRight = Math.Clamp((int)Math.Round(56 * scale), minRailW, maxRailW);
            for (int x = minRailW; x <= maxRailW; x++)
            {
                int diffRows = 0;
                int checkedRows = 0;
                for (int y = yStartBg; y < yEndBg; y += stepBg)
                {
                    checkedRows++;
                    int idx = (y * w + x) * 4;
                    int diff = Math.Abs(pixels[idx] - bgB) + Math.Abs(pixels[idx + 1] - bgG) + Math.Abs(pixels[idx + 2] - bgR);
                    if (diff > 14) diffRows++;
                }
                if (checkedRows > 0 && diffRows >= checkedRows * 0.72)
                {
                    railRight = x;
                    break;
                }
            }

            int scanXMin = Math.Clamp((int)Math.Round(railRight * 0.14), 3, railRight - 4);
            int scanXMax = Math.Clamp((int)Math.Round(railRight * 0.86), scanXMin + 4, railRight - 2);
            int scanYMin = Math.Clamp((int)Math.Round(6 * scale), 2, h / 10);
            int scanYMax = Math.Min(h - 10, (int)Math.Round(420 * scale));
            int maxMergeGap = Math.Clamp((int)Math.Round(4 * scale), 2, 10);
            int minIconHeight = Math.Clamp((int)Math.Round(12 * scale), 8, 36);
            int maxIconHeight = Math.Clamp((int)Math.Round(64 * scale), 40, 160);
            int minFgPerRow = Math.Max(3, (int)((scanXMax - scanXMin + 1) * 0.10));

            int runStart = -1;
            int gap = 0;
            int runMinX = int.MaxValue;
            int runMaxX = -1;

            void FlushRun(int runEnd)
            {
                int runH = runEnd - runStart + 1;
                if (runH >= minIconHeight && runH <= maxIconHeight && runMaxX >= runMinX)
                {
                    results.Add(new RailIconBounds(
                        CenterX: (runMinX + runMaxX) / 2,
                        CenterY: (runStart + runEnd) / 2,
                        Top: runStart,
                        Bottom: runEnd,
                        Width: runMaxX - runMinX + 1,
                        Height: runH));
                }
                runStart = -1;
                gap = 0;
                runMinX = int.MaxValue;
                runMaxX = -1;
            }

            for (int y = scanYMin; y <= scanYMax; y++)
            {
                int fg = 0;
                int rowMinX = int.MaxValue;
                int rowMaxX = -1;
                int rowOff = y * w * 4;

                for (int x = scanXMin; x <= scanXMax; x++)
                {
                    int idx = rowOff + x * 4;
                    int diff = Math.Abs(pixels[idx] - bgB) + Math.Abs(pixels[idx + 1] - bgG) + Math.Abs(pixels[idx + 2] - bgR);
                    if (diff > 24)
                    {
                        fg++;
                        if (x < rowMinX) rowMinX = x;
                        if (x > rowMaxX) rowMaxX = x;
                    }
                }

                if (fg >= minFgPerRow)
                {
                    if (runStart < 0) runStart = y;
                    gap = 0;
                    if (rowMinX < runMinX) runMinX = rowMinX;
                    if (rowMaxX > runMaxX) runMaxX = rowMaxX;
                }
                else if (runStart >= 0)
                {
                    gap++;
                    if (gap > maxMergeGap)
                    {
                        FlushRun(y - gap);
                    }
                }
            }

            if (runStart >= 0)
            {
                FlushRun(scanYMax - gap);
            }

            return results;
        }

        internal static void SendVirtualKey(ushort vk)
        {
            var down = new INPUT[1];
            down[0].type = INPUT_KEYBOARD;
            down[0].u.ki.wVk = vk;
            _ = SendInput(1, down, Marshal.SizeOf<INPUT>());
            Thread.Sleep(35);

            var up = new INPUT[1];
            up[0].type = INPUT_KEYBOARD;
            up[0].u.ki.wVk = vk;
            up[0].u.ki.dwFlags = KEYEVENTF_KEYUP;
            _ = SendInput(1, up, Marshal.SizeOf<INPUT>());
        }

        internal static void SendKeyCombo(ushort modifierVk, ushort keyVk)
        {
            // Send separated key events with realistic millisecond gaps so Qt / Chromium / WXWork 5.x
            // message loops reliably observe modifier state before the target key arrives (never drop Ctrl+V / Ctrl+F),
            // and ALWAYS guarantee releasing the modifier key in finally so Ctrl can never stick down!
            var modDown = new INPUT[1];
            modDown[0].type = INPUT_KEYBOARD;
            modDown[0].u.ki.wVk = modifierVk;
            _ = SendInput(1, modDown, Marshal.SizeOf<INPUT>());
            try
            {
                Thread.Sleep(22);

                var keyDown = new INPUT[1];
                keyDown[0].type = INPUT_KEYBOARD;
                keyDown[0].u.ki.wVk = keyVk;
                _ = SendInput(1, keyDown, Marshal.SizeOf<INPUT>());
                Thread.Sleep(32);

                var keyUp = new INPUT[1];
                keyUp[0].type = INPUT_KEYBOARD;
                keyUp[0].u.ki.wVk = keyVk;
                keyUp[0].u.ki.dwFlags = KEYEVENTF_KEYUP;
                _ = SendInput(1, keyUp, Marshal.SizeOf<INPUT>());
                Thread.Sleep(22);
            }
            finally
            {
                var modUp = new INPUT[1];
                modUp[0].type = INPUT_KEYBOARD;
                modUp[0].u.ki.wVk = modifierVk;
                modUp[0].u.ki.dwFlags = KEYEVENTF_KEYUP;
                _ = SendInput(1, modUp, Marshal.SizeOf<INPUT>());
                Thread.Sleep(15);
            }
        }

        internal static void SendKeyCombo3(ushort mod1Vk, ushort mod2Vk, ushort keyVk)
        {
            var m1Down = new INPUT[1];
            m1Down[0].type = INPUT_KEYBOARD;
            m1Down[0].u.ki.wVk = mod1Vk;
            _ = SendInput(1, m1Down, Marshal.SizeOf<INPUT>());
            try
            {
                Thread.Sleep(25);
                var m2Down = new INPUT[1];
                m2Down[0].type = INPUT_KEYBOARD;
                m2Down[0].u.ki.wVk = mod2Vk;
                _ = SendInput(1, m2Down, Marshal.SizeOf<INPUT>());
                try
                {
                    Thread.Sleep(30);
                    var keyDown = new INPUT[1];
                    keyDown[0].type = INPUT_KEYBOARD;
                    keyDown[0].u.ki.wVk = keyVk;
                    _ = SendInput(1, keyDown, Marshal.SizeOf<INPUT>());
                    Thread.Sleep(45);

                    var keyUp = new INPUT[1];
                    keyUp[0].type = INPUT_KEYBOARD;
                    keyUp[0].u.ki.wVk = keyVk;
                    keyUp[0].u.ki.dwFlags = KEYEVENTF_KEYUP;
                    _ = SendInput(1, keyUp, Marshal.SizeOf<INPUT>());
                    Thread.Sleep(30);
                }
                finally
                {
                    var m2Up = new INPUT[1];
                    m2Up[0].type = INPUT_KEYBOARD;
                    m2Up[0].u.ki.wVk = mod2Vk;
                    m2Up[0].u.ki.dwFlags = KEYEVENTF_KEYUP;
                    _ = SendInput(1, m2Up, Marshal.SizeOf<INPUT>());
                    Thread.Sleep(20);
                }
            }
            finally
            {
                var m1Up = new INPUT[1];
                m1Up[0].type = INPUT_KEYBOARD;
                m1Up[0].u.ki.wVk = mod1Vk;
                m1Up[0].u.ki.dwFlags = KEYEVENTF_KEYUP;
                _ = SendInput(1, m1Up, Marshal.SizeOf<INPUT>());
                Thread.Sleep(20);
            }
        }

        internal static void SendUnicodeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var inputs = new INPUT[text.Length * 2];
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                inputs[i * 2].type = INPUT_KEYBOARD;
                inputs[i * 2].u.ki.wScan = ch;
                inputs[i * 2].u.ki.dwFlags = KEYEVENTF_UNICODE;

                inputs[i * 2 + 1].type = INPUT_KEYBOARD;
                inputs[i * 2 + 1].u.ki.wScan = ch;
                inputs[i * 2 + 1].u.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
            }
            _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(nint hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint SetClipboardData(uint uFormat, nint hMem);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint GetClipboardData(uint uFormat);

        [DllImport("user32.dll")]
        private static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint GlobalLock(nint hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(nint hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint GlobalFree(nint hMem);

        private static readonly object ClipboardLock = new();

        /// <summary>
        /// Thread-safe Win32 Unicode clipboard writer (works reliably from background automation threads
        /// without requiring the WinRT UI Dispatcher thread).
        /// </summary>
        internal static bool SetClipboardUnicodeText(string text)
        {
            text ??= string.Empty;
            byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
            lock (ClipboardLock)
            {
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    if (!OpenClipboard(nint.Zero))
                    {
                        Thread.Sleep(25);
                        continue;
                    }

                    nint hGlobal = nint.Zero;
                    try
                    {
                        if (!EmptyClipboard()) return false;
                        hGlobal = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes.Length);
                        if (hGlobal == nint.Zero) return false;

                        nint ptr = GlobalLock(hGlobal);
                        if (ptr == nint.Zero) return false;
                        try
                        {
                            Marshal.Copy(bytes, 0, ptr, bytes.Length);
                        }
                        finally
                        {
                            _ = GlobalUnlock(hGlobal);
                        }

                        if (SetClipboardData(CF_UNICODETEXT, hGlobal) == nint.Zero)
                        {
                            return false;
                        }
                        // Ownership transferred to Windows clipboard; do not free hGlobal
                        hGlobal = nint.Zero;
                        return true;
                    }
                    finally
                    {
                        if (hGlobal != nint.Zero) _ = GlobalFree(hGlobal);
                        _ = CloseClipboard();
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Thread-safe Win32 CF_HDROP file clipboard writer so WeChat / WeCom chat inputs can paste
        /// local images, videos, and arbitrary files directly via Ctrl+V.
        /// </summary>
        internal static bool SetClipboardFileDropList(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
            string fullPath = Path.GetFullPath(filePath);
            // DROPFILES struct (20 bytes): pFiles=20, pt=(0,0), fNC=0, fWide=1, followed by UTF-16LE path + "\0\0"
            byte[] pathBytes = Encoding.Unicode.GetBytes(fullPath + "\0\0");
            int totalBytes = 20 + pathBytes.Length;
            byte[] payload = new byte[totalBytes];
            BitConverter.GetBytes(20).CopyTo(payload, 0); // pFiles
            BitConverter.GetBytes(1).CopyTo(payload, 16); // fWide = TRUE
            Buffer.BlockCopy(pathBytes, 0, payload, 20, pathBytes.Length);

            lock (ClipboardLock)
            {
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    if (!OpenClipboard(nint.Zero))
                    {
                        Thread.Sleep(25);
                        continue;
                    }

                    nint hGlobal = nint.Zero;
                    try
                    {
                        if (!EmptyClipboard()) return false;
                        hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (nuint)totalBytes);
                        if (hGlobal == nint.Zero) return false;

                        nint ptr = GlobalLock(hGlobal);
                        if (ptr == nint.Zero) return false;
                        try
                        {
                            Marshal.Copy(payload, 0, ptr, payload.Length);
                        }
                        finally
                        {
                            _ = GlobalUnlock(hGlobal);
                        }

                        if (SetClipboardData(CF_HDROP, hGlobal) == nint.Zero)
                        {
                            return false;
                        }
                        hGlobal = nint.Zero;
                        return true;
                    }
                    finally
                    {
                        if (hGlobal != nint.Zero) _ = GlobalFree(hGlobal);
                        _ = CloseClipboard();
                    }
                }
            }
            return false;
        }

        internal static string? TryGetClipboardUnicodeText()
        {
            lock (ClipboardLock)
            {
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    if (!OpenClipboard(nint.Zero))
                    {
                        Thread.Sleep(20);
                        continue;
                    }
                    try
                    {
                        if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return null;
                        nint hData = GetClipboardData(CF_UNICODETEXT);
                        if (hData == nint.Zero) return null;
                        nint ptr = GlobalLock(hData);
                        if (ptr == nint.Zero) return null;
                        try
                        {
                            return Marshal.PtrToStringUni(ptr);
                        }
                        finally
                        {
                            _ = GlobalUnlock(hData);
                        }
                    }
                    finally
                    {
                        _ = CloseClipboard();
                    }
                }
            }
            return null;
        }

        internal static SoftwareBitmap? CaptureScreenRectToSoftwareBitmap(int left, int top, int width, int height)
        {
            if (width <= 0 || height <= 0)
            {
                return null;
            }

            // Guarantee our own desktop OCR / click overlays are synchronously hidden & DWM-flushed before BitBlt
            OcrVisualOverlay.HideAllOverlaysForCapture();

            return CaptureDibToSoftwareBitmap(left, top, width, height);
        }

        /// <summary>
        /// Fast top-down BGRA8 screen-rect capture for lightweight visual state checks
        /// (e.g., verifying WeChat 4.x voice-record green send button without full OCR overhead).
        /// </summary>
        internal static byte[]? CaptureScreenRectBgra(int left, int top, int width, int height)
        {
            if (width <= 0 || height <= 0) return null;
            OcrVisualOverlay.HideAllOverlaysForCapture();
            nint screenDc = GetDC(nint.Zero);
            if (screenDc == nint.Zero) return null;

            nint memDc = nint.Zero;
            nint dib = nint.Zero;
            nint oldObj = nint.Zero;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                if (memDc == nint.Zero) return null;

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

                dib = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out nint bitsPtr, nint.Zero, 0);
                if (dib == nint.Zero || bitsPtr == nint.Zero) return null;

                oldObj = SelectObject(memDc, dib);
                bool bltOk = BitBlt(memDc, 0, 0, width, height, screenDc, left, top, SRCCOPY | CAPTUREBLT);
                if (!bltOk)
                {
                    int err = Marshal.GetLastWin32Error();
                    LogBitBltFailureTelemetry(left, top, width, height, err);
                    return null;
                }

                byte[] pixels = new byte[checked(width * height * 4)];
                Marshal.Copy(bitsPtr, pixels, 0, pixels.Length);
                return pixels;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (oldObj != nint.Zero && memDc != nint.Zero) _ = SelectObject(memDc, oldObj);
                if (dib != nint.Zero) _ = DeleteObject(dib);
                if (memDc != nint.Zero) _ = DeleteDC(memDc);
                _ = ReleaseDC(nint.Zero, screenDc);
            }
        }

        private static SoftwareBitmap? CaptureDibToSoftwareBitmap(int left, int top, int width, int height)
        {
            nint screenDc = GetDC(nint.Zero);
            if (screenDc == nint.Zero)
            {
                return null;
            }

            nint memDc = nint.Zero;
            nint dib = nint.Zero;
            nint oldObj = nint.Zero;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                if (memDc == nint.Zero) return null;

                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = width,
                        biHeight = -height, // Top-down DIB
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = BI_RGB
                    }
                };

                dib = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out nint bitsPtr, nint.Zero, 0);
                if (dib == nint.Zero || bitsPtr == nint.Zero) return null;

                oldObj = SelectObject(memDc, dib);

                bool bltOk = BitBlt(memDc, 0, 0, width, height, screenDc, left, top, SRCCOPY | CAPTUREBLT);
                if (!bltOk)
                {
                    int err = Marshal.GetLastWin32Error();
                    LogBitBltFailureTelemetry(left, top, width, height, err);
                    return null;
                }

                byte[] pixels = new byte[checked(width * height * 4)];
                Marshal.Copy(bitsPtr, pixels, 0, pixels.Length);

                // Ensure opaque alpha so WinUI preview and OCR receive clean BGRA8 pixels.
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    pixels[i] = 255;
                }

                return SoftwareBitmap.CreateCopyFromBuffer(
                    pixels.AsBuffer(),
                    BitmapPixelFormat.Bgra8,
                    width,
                    height,
                    BitmapAlphaMode.Premultiplied);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (oldObj != nint.Zero && memDc != nint.Zero) _ = SelectObject(memDc, oldObj);
                if (dib != nint.Zero) _ = DeleteObject(dib);
                if (memDc != nint.Zero) _ = DeleteDC(memDc);
                _ = ReleaseDC(nint.Zero, screenDc);
            }
        }

        private static string FormatDesktopIsolationSuffix(int err)
        {
            try
            {
                var (threadDesk, inputDesk, isMismatch) = WindowsSessionGuard.GetDesktopIsolationDiagnostic();
                if (!isMismatch && err != ERROR_ACCESS_DENIED)
                {
                    return string.Empty;
                }
                string threadLabel = string.IsNullOrEmpty(threadDesk) ? "<unknown>" : threadDesk;
                string inputLabel = string.IsNullOrEmpty(inputDesk) ? "<unknown>" : inputDesk;
                return $" | 桌面遥测: err={err}, threadDesk={threadLabel}, inputDesk={inputLabel}, desktopMismatch={isMismatch}";
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void LogBitBltFailureTelemetry(int left, int top, int width, int height, int err)
        {
            try
            {
                var (threadDesk, inputDesk, isMismatch) = WindowsSessionGuard.GetDesktopIsolationDiagnostic();
                string threadLabel = string.IsNullOrEmpty(threadDesk) ? "<unknown>" : threadDesk;
                string inputLabel = string.IsNullOrEmpty(inputDesk) ? "<unknown>" : inputDesk;
                AppServices.Logs.Warn(
                    "WIN32",
                    $"BitBlt 截屏失败: rect=({left},{top},{width}x{height}), err={err}, threadDesk={threadLabel}, inputDesk={inputLabel}, desktopMismatch={isMismatch}");
            }
            catch
            {
                // Non-breaking diagnostic helper
            }
        }

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

        private const uint PW_RENDERFULLCONTENT = 0x00000002;

        /// <summary>
        /// Non-intrusively checks whether WeChat's left-rail「通讯录」(Contacts) icon currently shows
        /// a red notification badge, using PrintWindow without activating or stealing focus from any window.
        /// Strictly inspects only the top-right badge zone of the 2nd rail icon (Contacts) so neither the
        /// Chat unread badge (1st icon) nor Moments red dot (4th icon) can cause false positives.
        /// </summary>
        internal static bool HasWeChatContactsRedBadgeNonIntrusive(nint hwnd)
        {
            if (hwnd == nint.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            {
                return false;
            }
            if (!GetWindowRect(hwnd, out var rect) || rect.Width < 360 || rect.Height < 300)
            {
                return false;
            }

            uint dpi = GetDpiForWindow(hwnd);
            double scale = dpi >= 96 ? dpi / 96.0 : 1.0;
            int width = rect.Width;
            int height = rect.Height;

            nint screenDc = GetDC(nint.Zero);
            if (screenDc == nint.Zero) return false;

            nint memDc = nint.Zero;
            nint dib = nint.Zero;
            nint oldObj = nint.Zero;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                if (memDc == nint.Zero) return false;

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

                dib = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out nint bitsPtr, nint.Zero, 0);
                if (dib == nint.Zero || bitsPtr == nint.Zero) return false;

                oldObj = SelectObject(memDc, dib);
                if (!PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT))
                {
                    return false;
                }

                // Copy only the top-left rail strip needed for icon detection & Contacts badge inspection
                int railW = Math.Clamp((int)Math.Ceiling(140 * scale), 120, Math.Min(240, width));
                int railH = Math.Min(height, Math.Max(260, (int)Math.Ceiling(420 * scale)));
                byte[] strip = new byte[railW * railH * 4];
                int fullStride = width * 4;
                int stripStride = railW * 4;
                for (int y = 0; y < railH; y++)
                {
                    Marshal.Copy(bitsPtr + y * fullStride, strip, y * stripStride, stripStride);
                }

                // Verify PrintWindow produced real content (not an all-black surface)
                int nonBlack = 0;
                for (int i = 0; i < strip.Length; i += 64)
                {
                    if (strip[i] + strip[i + 1] + strip[i + 2] > 18) nonBlack++;
                }
                if (nonBlack < 20) return false;

                // Ensure alpha=255 for SoftwareBitmap rail icon detection
                for (int i = 3; i < strip.Length; i += 4) strip[i] = 255;

                int contactsX = (int)Math.Round(28 * scale);
                int contactsY = (int)Math.Round(154 * scale);
                using (var bmp = SoftwareBitmap.CreateCopyFromBuffer(
                    strip.AsBuffer(),
                    BitmapPixelFormat.Bgra8,
                    railW,
                    railH,
                    BitmapAlphaMode.Premultiplied))
                {
                    var icons = DetectWeChatLeftRailIcons(bmp, scale);
                    if (icons.Count >= 3)
                    {
                        var contacts = icons[2];
                        int minY = (int)Math.Round(124 * scale);
                        int maxY = (int)Math.Round(192 * scale);
                        if (contacts.CenterY >= minY && contacts.CenterY <= maxY)
                        {
                            contactsX = contacts.CenterX;
                            contactsY = contacts.CenterY;
                        }
                    }
                }

                // Inspect strictly the top-right badge quadrant of the Contacts icon (never overlaps Chat above or Moments below)
                int x0 = Math.Clamp(contactsX, 0, railW - 1);
                int x1 = Math.Clamp(contactsX + (int)Math.Ceiling(24 * scale), x0 + 1, Math.Min(railW, (int)Math.Ceiling(64 * scale)));
                int y0 = Math.Clamp(contactsY - (int)Math.Ceiling(20 * scale), 0, railH - 1);
                int y1 = Math.Clamp(contactsY + (int)Math.Ceiling(5 * scale), y0 + 1, railH);

                int redPixels = 0;
                for (int y = y0; y < y1; y++)
                {
                    int rowOff = y * stripStride;
                    for (int x = x0; x < x1; x++)
                    {
                        int idx = rowOff + x * 4;
                        byte b = strip[idx];
                        byte g = strip[idx + 1];
                        byte r = strip[idx + 2];
                        if (r >= 210 && g <= 95 && b <= 95 && (r - Math.Max(g, b)) >= 115)
                        {
                            redPixels++;
                        }
                    }
                }

                int minRedPixels = Math.Max(14, (int)Math.Round(16 * scale * scale));
                return redPixels >= minRedPixels;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (oldObj != nint.Zero && memDc != nint.Zero) _ = SelectObject(memDc, oldObj);
                if (dib != nint.Zero) _ = DeleteObject(dib);
                if (memDc != nint.Zero) _ = DeleteDC(memDc);
                _ = ReleaseDC(nint.Zero, screenDc);
            }
        }

        internal static bool DetectWeChatMessagesUnreadBadgeInBitmap(
            SoftwareBitmap bmp,
            double scale,
            out int iconCenterX,
            out int iconCenterY,
            out int railRight)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int w = bmp.PixelWidth;
            int h = bmp.PixelHeight;
            iconCenterX = Math.Clamp((int)Math.Round(28 * s), 8, Math.Max(12, w - 8));
            iconCenterY = Math.Clamp((int)Math.Round(86 * s), 12, Math.Max(16, h - 12));
            railRight = Math.Clamp((int)Math.Round(56 * s), 36, Math.Max(40, w / 4));
            if (w < 48 || h < 120)
            {
                return false;
            }

            var icons = DetectWeChatLeftRailIcons(bmp, s);
            int minY = (int)Math.Round(52 * s);
            int maxY = (int)Math.Round(132 * s);
            RailIconBounds? msgIcon = icons.Count >= 2 && icons[1].CenterY >= minY && icons[1].CenterY <= maxY
                ? icons[1]
                : icons.FirstOrDefault(ic => ic.CenterY >= minY && ic.CenterY <= maxY);

            if (msgIcon is not null)
            {
                iconCenterX = msgIcon.CenterX;
                iconCenterY = msgIcon.CenterY;
            }

            byte[] pixels = CoreMediaImagingService.CopyBgraPixels(bmp);
            int stride = w * 4;
            int x0 = Math.Clamp(iconCenterX - (int)Math.Round(4 * s), 0, w - 1);
            int x1 = Math.Clamp(iconCenterX + (int)Math.Ceiling(26 * s), x0 + 1, Math.Min(w, (int)Math.Ceiling(68 * s)));
            int y0 = Math.Clamp(iconCenterY - (int)Math.Ceiling(22 * s), 0, h - 1);
            int y1 = Math.Clamp(iconCenterY + (int)Math.Ceiling(10 * s), y0 + 1, h);

            int redPixels = 0;
            for (int y = y0; y < y1; y++)
            {
                int rowOff = y * stride;
                for (int x = x0; x < x1; x++)
                {
                    int idx = rowOff + x * 4;
                    byte b = pixels[idx];
                    byte g = pixels[idx + 1];
                    byte r = pixels[idx + 2];
                    if (r >= 195 && g <= 110 && b <= 110 && (r - Math.Max(g, b)) >= 95)
                    {
                        redPixels++;
                    }
                }
            }

            int minRedPixels = Math.Max(8, (int)Math.Round(10 * s * s));
            return redPixels >= minRedPixels;
        }

        internal static (int ShadowL, int ShadowT, int RailW, int RailH) ComputePrintWindowRailStripBounds(
            RECT winRect,
            RECT visRect,
            double scale)
        {
            double s = double.IsFinite(scale) && scale > 0.4 ? scale : 1.0;
            int winW = Math.Max(1, winRect.Width);
            int winH = Math.Max(1, winRect.Height);
            int shadowL = Math.Clamp(visRect.Left - winRect.Left, 0, Math.Max(0, winW - 120));
            int shadowT = Math.Clamp(visRect.Top - winRect.Top, 0, Math.Max(0, winH - 200));
            int availW = Math.Max(1, winW - shadowL);
            int availH = Math.Max(1, winH - shadowT);
            int minRailW = Math.Min(120, availW);
            int maxRailW = Math.Max(minRailW, Math.Min(240, availW));
            int railW = Math.Clamp((int)Math.Ceiling(140 * s), minRailW, maxRailW);
            int railH = Math.Min(availH, Math.Max(260, (int)Math.Ceiling(420 * s)));
            return (shadowL, shadowT, railW, railH);
        }

        internal static byte[] ExtractRailStripFromFullWindowBgra(
            byte[] fullBgra,
            int winW,
            int shadowL,
            int shadowT,
            int railW,
            int railH)
        {
            var strip = new byte[railW * railH * 4];
            int fullStride = winW * 4;
            int stripStride = railW * 4;
            int byteOffX = shadowL * 4;
            for (int y = 0; y < railH; y++)
            {
                Buffer.BlockCopy(fullBgra, (shadowT + y) * fullStride + byteOffX, strip, y * stripStride, stripStride);
            }
            return strip;
        }

        internal static bool TryGetWeChatMessagesUnreadAnchor(
            nint hwnd,
            out int screenX,
            out int screenY,
            out bool hasRedBadge)
        {
            screenX = 0;
            screenY = 0;
            hasRedBadge = false;

            if (hwnd == nint.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            {
                return false;
            }
            if (!GetWindowRect(hwnd, out var winRect) || winRect.Width < 240 || winRect.Height < 200)
            {
                return false;
            }
            if (!GetVisibleWindowRect(hwnd, out var visRect) || visRect.Width < 240 || visRect.Height < 200)
            {
                visRect = winRect;
            }

            uint dpi = GetDpiForWindow(hwnd);
            double scale = dpi >= 96 ? dpi / 96.0 : 1.0;
            var (shadowL, shadowT, railW, railH) = ComputePrintWindowRailStripBounds(winRect, visRect, scale);

            nint screenDc = GetDC(nint.Zero);
            if (screenDc == nint.Zero)
            {
                return false;
            }

            nint memDc = nint.Zero;
            nint dib = nint.Zero;
            nint oldObj = nint.Zero;
            try
            {
                bool capturedFromPrintWindow = false;
                byte[]? strip = null;

                memDc = CreateCompatibleDC(screenDc);
                if (memDc != nint.Zero)
                {
                    var bmi = new BITMAPINFO
                    {
                        bmiHeader = new BITMAPINFOHEADER
                        {
                            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                            biWidth = winRect.Width,
                            biHeight = -winRect.Height,
                            biPlanes = 1,
                            biBitCount = 32,
                            biCompression = BI_RGB
                        }
                    };
                    dib = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out nint bitsPtr, nint.Zero, 0);
                    if (dib != nint.Zero && bitsPtr != nint.Zero)
                    {
                        oldObj = SelectObject(memDc, dib);
                        if (PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT))
                        {
                            strip = new byte[railW * railH * 4];
                            int fullStride = winRect.Width * 4;
                            int stripStride = railW * 4;
                            int byteOffX = shadowL * 4;
                            for (int y = 0; y < railH; y++)
                            {
                                Marshal.Copy(bitsPtr + (shadowT + y) * fullStride + byteOffX, strip, y * stripStride, stripStride);
                            }

                            int nonBlack = 0;
                            for (int i = 0; i < strip.Length; i += 64)
                            {
                                if (strip[i] + strip[i + 1] + strip[i + 2] > 18) nonBlack++;
                            }
                            if (nonBlack >= 20)
                            {
                                capturedFromPrintWindow = true;
                            }
                            else
                            {
                                strip = null;
                            }
                        }
                    }
                }

                int originX = winRect.Left + shadowL;
                int originY = winRect.Top + shadowT;
                if (!capturedFromPrintWindow)
                {
                    int capW = Math.Min(railW, visRect.Width);
                    int capH = Math.Min(railH, visRect.Height);
                    strip = CaptureScreenRectBgra(visRect.Left, visRect.Top, capW, capH);
                    if (strip is null || strip.Length < capW * capH * 4)
                    {
                        screenX = visRect.Left + (int)Math.Round(28 * scale);
                        screenY = visRect.Top + (int)Math.Round(86 * scale);
                        return true;
                    }
                    railW = capW;
                    railH = capH;
                    originX = visRect.Left;
                    originY = visRect.Top;
                }

                for (int i = 3; i < strip!.Length; i += 4)
                {
                    strip[i] = 255;
                }

                using var bmp = SoftwareBitmap.CreateCopyFromBuffer(
                    strip.AsBuffer(),
                    BitmapPixelFormat.Bgra8,
                    railW,
                    railH,
                    BitmapAlphaMode.Premultiplied);
                hasRedBadge = DetectWeChatMessagesUnreadBadgeInBitmap(bmp, scale, out int localX, out int localY, out _);
                screenX = originX + localX;
                screenY = originY + localY;
                return true;
            }
            catch
            {
                screenX = visRect.Left + (int)Math.Round(28 * scale);
                screenY = visRect.Top + (int)Math.Round(86 * scale);
                return true;
            }
            finally
            {
                if (oldObj != nint.Zero && memDc != nint.Zero) _ = SelectObject(memDc, oldObj);
                if (dib != nint.Zero) _ = DeleteObject(dib);
                if (memDc != nint.Zero) _ = DeleteDC(memDc);
                _ = ReleaseDC(nint.Zero, screenDc);
            }
        }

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
        private static extern nint CreateDIBSection(
            nint hdc,
            ref BITMAPINFO pbmi,
            uint usage,
            out nint ppvBits,
            nint hSection,
            uint offset);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool BitBlt(
            nint hdc,
            int x,
            int y,
            int cx,
            int cy,
            nint hdcSrc,
            int x1,
            int y1,
            int rop);

        internal static RECT GetVirtualDesktopRect()
        {
            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            return new RECT { Left = vx, Top = vy, Right = vx + Math.Max(1, vw), Bottom = vy + Math.Max(1, vh) };
        }

        internal sealed record TopLevelWindowRect(nint Hwnd, RECT Rect, string Title, string ClassName, bool IsForeground);

        internal static List<TopLevelWindowRect> EnumVisibleTopLevelWindowsForPid(int pid, nint excludeHwnd = 0)
        {
            var list = new List<TopLevelWindowRect>();
            if (pid <= 0) return list;
            nint fg = GetForegroundWindow();
            EnumWindows((hWnd, lParam) =>
            {
                if (hWnd == excludeHwnd || !IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;
                _ = GetWindowThreadProcessId(hWnd, out uint rawPid);
                if (unchecked((int)rawPid) != pid) return true;
                if (!GetWindowRect(hWnd, out var rect) || rect.Width < 120 || rect.Height < 120) return true;
                list.Add(new TopLevelWindowRect(
                    hWnd,
                    rect,
                    GetWindowTitleText(hWnd),
                    GetWindowClassName(hWnd),
                    hWnd == fg));
                return true;
            }, nint.Zero);
            return list
                .OrderByDescending(w => w.IsForeground)
                .ThenByDescending(w => w.Rect.Width * w.Rect.Height)
                .ToList();
        }

        internal static string GetWindowTitleText(nint hWnd)
        {
            int length = GetWindowTextLength(hWnd);
            if (length <= 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder(length + 1);
            _ = GetWindowText(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        internal static string GetWindowClassName(nint hWnd)
        {
            var sb = new StringBuilder(256);
            int len = GetClassName(hWnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString(0, len) : string.Empty;
        }
    }
}
