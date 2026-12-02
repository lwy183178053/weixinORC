using System.Runtime.InteropServices;
using System.Text;

namespace Client.Services
{
    public readonly record struct DesktopInteractiveStatus(
        bool IsInteractive,
        string ReasonCode,
        string Message);

    /// <summary>
    /// Detects Windows interactive desktop availability (lock screen, screensaver, UAC secure desktop,
    /// RDP disconnect, minimized target window, or UIPI privilege mismatch) before running OCR/Win32 RPA
    /// or reporting ready=true to Zhimei IM.
    /// Pure Win32 P/Invoke (zero extra NuGet dependencies, 100% PublishTrimmed-safe).
    /// </summary>
    public static class WindowsSessionGuard
    {
        private static readonly nint WTS_CURRENT_SERVER_HANDLE = 0;
        private const int WTS_CURRENT_SESSION = -1;
        private const int WTSConnectState = 8;
        private const uint DESKTOP_READOBJECTS = 0x0001;
        private const int UOI_NAME = 2;

        private enum WTS_CONNECTSTATE_CLASS
        {
            WTSActive = 0,
            WTSConnected = 1,
            WTSConnectQuery = 2,
            WTSShadow = 3,
            WTSDisconnected = 4,
            WTSIdle = 5,
            WTSListen = 6,
            WTSReset = 7,
            WTSDown = 8,
            WTSInit = 9
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSQuerySessionInformationW(
            nint hServer,
            int sessionId,
            int wtsInfoClass,
            out nint ppBuffer,
            out int pBytesReturned);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(nint pMemory);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint GetThreadDesktop(uint dwThreadId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(nint hDesktop);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetUserObjectInformationW(
            nint hObj,
            int nIndex,
            [Out] byte[]? pvInfo,
            uint nLength,
            out uint lpnLengthNeeded);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(nint hWnd);

        public static DesktopInteractiveStatus CheckInteractiveStatus()
        {
            // 1. Check RDP / Terminal Services session connect state
            if (TryGetWtsConnectState(out var connectState))
            {
                if (connectState == WTS_CONNECTSTATE_CLASS.WTSDisconnected)
                {
                    return new DesktopInteractiveStatus(
                        false,
                        "rdp_disconnected",
                        "检测到远程桌面（RDP）会话已断开，桌面不可交互，已自动暂停键鼠发送任务。");
                }
                if (connectState is WTS_CONNECTSTATE_CLASS.WTSDown or WTS_CONNECTSTATE_CLASS.WTSInit or WTS_CONNECTSTATE_CLASS.WTSReset)
                {
                    return new DesktopInteractiveStatus(
                        false,
                        "session_inactive",
                        $"Windows 会话当前处于非活动状态（{connectState}），已暂停界面操作。");
                }
            }

            // 2. Check active input desktop ("Default" vs "Winlogon" / "Screen-saver" / UAC)
            nint hDesk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
            if (hDesk == 0)
            {
                return new DesktopInteractiveStatus(
                    false,
                    "session_locked",
                    "检测到 Windows 已锁屏、进入屏保或处于 UAC 安全桌面，无法执行图文识别与键鼠发送。");
            }

            try
            {
                string deskName = GetDesktopName(hDesk);
                if (!string.IsNullOrWhiteSpace(deskName) &&
                    !string.Equals(deskName, "Default", StringComparison.OrdinalIgnoreCase))
                {
                    return new DesktopInteractiveStatus(
                        false,
                        "desktop_non_default",
                        $"当前输入桌面为「{deskName}」（非交互桌面，可能处于锁屏/屏保状态），已自动暂停键鼠操作。");
                }
            }
            finally
            {
                _ = CloseDesktop(hDesk);
            }

            return new DesktopInteractiveStatus(true, "ok", "Windows 交互桌面正常");
        }

        public static (string ThreadDesktopName, string InputDesktopName, bool IsDesktopMismatch) GetDesktopIsolationDiagnostic()
        {
            string threadDesk = string.Empty;
            try
            {
                nint hThreadDesk = GetThreadDesktop(GetCurrentThreadId());
                if (hThreadDesk != 0)
                {
                    threadDesk = GetDesktopName(hThreadDesk);
                }
            }
            catch
            {
                threadDesk = string.Empty;
            }

            string inputDesk = string.Empty;
            nint hInputDesk = 0;
            try
            {
                hInputDesk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
                if (hInputDesk != 0)
                {
                    inputDesk = GetDesktopName(hInputDesk);
                }
            }
            catch
            {
                inputDesk = string.Empty;
            }
            finally
            {
                if (hInputDesk != 0) _ = CloseDesktop(hInputDesk);
            }

            bool isDesktopMismatch =
                !string.IsNullOrWhiteSpace(threadDesk) &&
                !string.IsNullOrWhiteSpace(inputDesk) &&
                !string.Equals(threadDesk, inputDesk, StringComparison.OrdinalIgnoreCase);

            return (threadDesk, inputDesk, isDesktopMismatch);
        }

        public static DesktopInteractiveStatus CheckTargetWindowForHealth(nint hwnd, string appDisplayName)
        {
            var desk = CheckInteractiveStatus();
            if (!desk.IsInteractive) return desk;

            if (hwnd == 0 || !Win32WindowHelper.IsWindow(hwnd))
            {
                return new DesktopInteractiveStatus(false, "window_missing", $"未找到可识别的{appDisplayName}主窗口。");
            }

            string? uipi = Win32WindowHelper.GetPrivilegeMismatchDetail(hwnd);
            if (!string.IsNullOrWhiteSpace(uipi))
            {
                return new DesktopInteractiveStatus(false, "uipi_mismatch", uipi.Replace("微信", appDisplayName));
            }

            if (IsIconic(hwnd))
            {
                return new DesktopInteractiveStatus(false, "window_minimized", $"{appDisplayName}主窗口当前处于最小化状态。");
            }

            return new DesktopInteractiveStatus(true, "ok", $"{appDisplayName}主窗口可见且可交互");
        }

        private static bool TryGetWtsConnectState(out WTS_CONNECTSTATE_CLASS state)
        {
            state = WTS_CONNECTSTATE_CLASS.WTSActive;
            nint buffer = 0;
            try
            {
                if (!WTSQuerySessionInformationW(WTS_CURRENT_SERVER_HANDLE, WTS_CURRENT_SESSION, WTSConnectState, out buffer, out int bytes) ||
                    buffer == 0 || bytes < 4)
                {
                    return false;
                }
                state = (WTS_CONNECTSTATE_CLASS)Marshal.ReadInt32(buffer);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (buffer != 0) WTSFreeMemory(buffer);
            }
        }

        private static string GetDesktopName(nint hDesk)
        {
            try
            {
                _ = GetUserObjectInformationW(hDesk, UOI_NAME, null, 0, out uint needed);
                if (needed == 0 || needed > 1024) return string.Empty;
                byte[] buf = new byte[needed];
                if (!GetUserObjectInformationW(hDesk, UOI_NAME, buf, needed, out _))
                {
                    return string.Empty;
                }
                return Encoding.Unicode.GetString(buf).TrimEnd('\0');
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
