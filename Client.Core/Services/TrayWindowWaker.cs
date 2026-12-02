using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Client.Services
{
    /// <summary>
    /// Wakes tray-hidden WeChat 4.x (Qt 6 <c>mmui::MainWindow</c>) and WeCom (<c>WeWorkWindow</c>) windows
    /// natively through Windows Explorer's system tray icon (UI Automation on Win10/Win11 visible &amp; overflow tray)
    /// and optional <c>Ctrl+Alt+W</c> hotkey fallback — NEVER calling raw Win32 <c>ShowWindow(SW_SHOW)</c> on a hidden
    /// Qt 6 window.
    ///
    /// Why this is critical for WeChat 4.x (Qt 6):
    /// When the user clicks the top-right red X to close WeChat to the tray, Qt calls <c>QWidget::hide()</c>
    /// (setting <c>QWindow::isVisible() = false</c> and <c>Qt::WA_Mapped = false</c>) while the last DWM frame still
    /// shows the red hovered X button. Calling external Win32 <c>ShowWindow(hwnd, SW_SHOW)</c> flips <c>WS_VISIBLE</c>
    /// behind Qt's back without updating Qt's internal state, leaving a frozen zombie window with the red X stuck
    /// that drops all mouse/keyboard input until the user clicks the WeChat tray icon.
    /// Invoking/clicking the real system tray icon triggers WeChat's own <c>QSystemTrayIcon::activated</c> -&gt;
    /// <c>mainWindow-&gt;show()</c>, keeping Qt 6's event loop, backing store, and visibility 100% synchronized.
    /// </summary>
    internal static class TrayWindowWaker
    {
        private const int TreeScope_Descendants = 0x4;
        private const int UIA_InvokePatternId = 10000;
        private const int UIA_ButtonControlTypeId = 50000;
        private static readonly Guid ClsidCUIAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");

        internal static bool IsQtWindow(nint hWnd)
        {
            if (hWnd == nint.Zero || !Win32WindowHelper.IsWindow(hWnd)) return false;
            string cls = Win32WindowHelper.GetWindowClassName(hWnd);
            return cls.Equals("mmui::MainWindow", StringComparison.OrdinalIgnoreCase) ||
                   cls.StartsWith("mmui::", StringComparison.OrdinalIgnoreCase) ||
                   cls.Contains("QWindow", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Attempts to wake a tray-hidden window (<c>!IsWindowVisible(targetHwnd)</c>) through the app's own native
        /// tray/hotkey handler so Qt 6's internal visibility state stays synchronized.
        /// Runs UIA on a dedicated timeout-guarded MTA thread so it never stalls a WinUI 3 STA UI thread.
        /// </summary>
        internal static bool TryWakeHiddenWindowNatively(nint targetHwnd, bool isEnterprise)
        {
            if (targetHwnd == nint.Zero || !Win32WindowHelper.IsWindow(targetHwnd)) return false;
            if (Win32WindowHelper.IsWindowVisible(targetHwnd)) return true;

            string appLabel = isEnterprise ? "企业微信" : "微信";
            bool woke = false;
            string methodUsed = string.Empty;

            // Run COM UI Automation strictly on a dedicated MTA worker thread with a hard timeout guard
            var worker = new Thread(() =>
            {
                try
                {
                    (woke, methodUsed) = WakeHiddenWindowOnMtaThread(targetHwnd, isEnterprise);
                }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("WIN", $"原生托盘唤醒{appLabel}异常：{ex.Message}");
                }
            })
            {
                IsBackground = true,
                Name = "TrayWindowWakerMta"
            };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            if (!worker.Join(4200))
            {
                AppServices.Logs.Warn("WIN", $"原生托盘唤醒{appLabel}等待超时（4.2s），检查窗口可见状态...");
            }

            bool visibleNow = Win32WindowHelper.IsWindowVisible(targetHwnd);
            if (visibleNow)
            {
                // Give Qt 6 / WXWork ~240ms to complete showEvent(), remap backing store, and repaint cleanly
                // (clears any previous hovered red X frame before any layout check or RPA click occurs).
                Thread.Sleep(240);
                AppServices.Logs.Info("WIN",
                    $"已通过原生方式（{(string.IsNullOrWhiteSpace(methodUsed) ? "系统托盘" : methodUsed)}）安全唤起隐藏的{appLabel}主窗口。");
                return true;
            }

            // Tier 3 fallback for personal WeChat ONLY: global hotkey Ctrl+Alt+W (strictly guarded by !IsWindowVisible
            // so it can NEVER accidentally hide an already-visible WeChat window).
            if (!isEnterprise && !Win32WindowHelper.IsWindowVisible(targetHwnd))
            {
                AppServices.Logs.Info("WIN", "托盘区域未直接命中微信图标，尝试通过微信全局快捷键 Ctrl+Alt+W 原生唤醒...");
                Win32WindowHelper.SendKeyCombo3(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_MENU, Win32WindowHelper.VK_W);
                if (WaitUntilWindowVisible(targetHwnd, timeoutMs: 650))
                {
                    Thread.Sleep(240);
                    AppServices.Logs.Info("WIN", "已通过微信全局快捷键 Ctrl+Alt+W 原生唤起托盘窗口。");
                    return true;
                }
            }

            return Win32WindowHelper.IsWindowVisible(targetHwnd);
        }

        private static (bool Woke, string Method) WakeHiddenWindowOnMtaThread(nint targetHwnd, bool isEnterprise)
        {
            IUIAutomation? uia = null;
            IUIAutomationCondition? trueCond = null;
            try
            {
                Type? uiaType = Type.GetTypeFromCLSID(ClsidCUIAutomation, throwOnError: false);
                if (uiaType is null) return (false, string.Empty);

                uia = Activator.CreateInstance(uiaType) as IUIAutomation;
                if (uia is null) return (false, string.Empty);
                if (uia.CreateTrueCondition(out trueCond) != 0 || trueCond is null) return (false, string.Empty);

                nint shellTray = Win32WindowHelper.FindWindow("Shell_TrayWnd", null);
                if (shellTray == nint.Zero) return (false, string.Empty);
                _ = Win32WindowHelper.GetWindowRect(shellTray, out var taskbarRect);

                // Tier 1A: Visible notification area inside TrayNotifyWnd (Windows 10 & Windows 11)
                nint trayNotify = Win32WindowHelper.FindWindowEx(shellTray, nint.Zero, "TrayNotifyWnd", null);
                if (trayNotify != nint.Zero)
                {
                    if (TryActivateTrayIconInContainer(uia, trueCond, trayNotify, targetHwnd, isEnterprise,
                            requireRightSideOrTrayClass: false, taskbarRect, out string matchedName))
                    {
                        return (true, $"任务栏托盘「{matchedName}」");
                    }
                }

                // Tier 1B: Windows 11 22H2–25H2 unified XAML taskbar where NotifyItemIcon sits directly under Shell_TrayWnd
                if (TryActivateTrayIconInContainer(uia, trueCond, shellTray, targetHwnd, isEnterprise,
                        requireRightSideOrTrayClass: true, taskbarRect, out string matchedWin11Name))
                {
                    return (true, $"任务栏托盘「{matchedWin11Name}」");
                }

                // Tier 2: Icon is tucked inside the hidden overflow tray ("^" 显示隐藏的图标)
                if (TryWakeFromOverflowTray(uia, trueCond, shellTray, trayNotify, taskbarRect, targetHwnd, isEnterprise, out string overflowName))
                {
                    return (true, $"托盘折叠区「{overflowName}」");
                }

                return (false, string.Empty);
            }
            finally
            {
                ReleaseComQuietly(trueCond);
                ReleaseComQuietly(uia);
            }
        }

        private static bool TryWakeFromOverflowTray(
            IUIAutomation uia,
            IUIAutomationCondition trueCond,
            nint shellTray,
            nint trayNotify,
            Win32WindowHelper.RECT taskbarRect,
            nint targetHwnd,
            bool isEnterprise,
            out string matchedName)
        {
            matchedName = string.Empty;

            // First check if an overflow flyout window is ALREADY open
            nint existingOverflow = FindVisibleOverflowWindow();
            if (existingOverflow != nint.Zero &&
                TryActivateTrayIconInContainer(uia, trueCond, existingOverflow, targetHwnd, isEnterprise,
                    requireRightSideOrTrayClass: false, taskbarRect, out matchedName))
            {
                return true;
            }

            // Locate the "^" ("显示隐藏的图标" / "Show hidden icons") overflow chevron button
            bool openedOverflow = false;
            nint[] searchContainers = trayNotify != nint.Zero ? [trayNotify, shellTray] : [shellTray];
            foreach (nint container in searchContainers)
            {
                if (TryOpenOverflowChevron(uia, trueCond, container))
                {
                    openedOverflow = true;
                    break;
                }
            }

            if (!openedOverflow) return false;

            // Wait briefly for Windows 11 TopLevelWindowForOverflowXamlIsland / Windows 10 NotifyIconOverflowWindow to populate
            nint overflowHwnd = nint.Zero;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 500)
            {
                overflowHwnd = FindVisibleOverflowWindow();
                if (overflowHwnd != nint.Zero) break;
                Thread.Sleep(35);
            }
            if (overflowHwnd == nint.Zero) return false;
            Thread.Sleep(160);

            try
            {
                // On Windows 11, scan both the inner DesktopWindowContentBridge (if present) and the outer overflow island
                nint innerBridge = Win32WindowHelper.FindWindowEx(
                    overflowHwnd, nint.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
                if (innerBridge != nint.Zero &&
                    TryActivateTrayIconInContainer(uia, trueCond, innerBridge, targetHwnd, isEnterprise,
                        requireRightSideOrTrayClass: false, taskbarRect, out matchedName))
                {
                    return true;
                }

                if (TryActivateTrayIconInContainer(uia, trueCond, overflowHwnd, targetHwnd, isEnterprise,
                        requireRightSideOrTrayClass: false, taskbarRect, out matchedName))
                {
                    return true;
                }

                return false;
            }
            finally
            {
                // Never leave the overflow flyout dangling open if the icon wasn't found or didn't auto-dismiss it
                nint stillOpen = FindVisibleOverflowWindow();
                if (stillOpen != nint.Zero)
                {
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    Thread.Sleep(60);
                }
            }
        }

        private static nint FindVisibleOverflowWindow()
        {
            nint win11 = Win32WindowHelper.FindWindow("TopLevelWindowForOverflowXamlIsland", null);
            if (win11 != nint.Zero && Win32WindowHelper.IsWindowVisible(win11)) return win11;

            nint win10 = Win32WindowHelper.FindWindow("NotifyIconOverflowWindow", null);
            if (win10 != nint.Zero && Win32WindowHelper.IsWindowVisible(win10)) return win10;

            return nint.Zero;
        }

        private static bool TryOpenOverflowChevron(
            IUIAutomation uia,
            IUIAutomationCondition trueCond,
            nint containerHwnd)
        {
            IUIAutomationElement? root = null;
            IUIAutomationElementArray? arr = null;
            try
            {
                if (uia.ElementFromHandle(containerHwnd, out root) != 0 || root is null) return false;
                if (root.FindAll(TreeScope_Descendants, trueCond, out arr) != 0 || arr is null) return false;
                if (arr.get_Length(out int count) != 0 || count <= 0) return false;

                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement? el = null;
                    try
                    {
                        if (arr.GetElement(i, out el) != 0 || el is null) continue;
                        if (el.get_CurrentControlType(out int ctrlType) != 0 || ctrlType != UIA_ButtonControlTypeId) continue;

                        _ = el.get_CurrentName(out string? name);
                        _ = el.get_CurrentAutomationId(out string? autoId);
                        _ = el.get_CurrentClassName(out string? clsName);

                        if (!MatchesOverflowChevron(name, autoId, clsName)) continue;

                        if (TryInvokeElement(el) && WaitForOverflowVisible(300))
                        {
                            return true;
                        }

                        if (el.get_CurrentBoundingRectangle(out var rect) == 0 &&
                            rect.Width >= 6 && rect.Height >= 6)
                        {
                            int cx = rect.Left + rect.Width / 2;
                            int cy = rect.Top + rect.Height / 2;
                            Win32WindowHelper.SendHardwareLeftClickAt(cx, cy, holdMs: 45);
                            if (WaitForOverflowVisible(380))
                            {
                                return true;
                            }
                        }
                    }
                    finally
                    {
                        ReleaseComQuietly(el);
                    }
                }
                return false;
            }
            finally
            {
                ReleaseComQuietly(arr);
                ReleaseComQuietly(root);
            }
        }

        private static bool TryActivateTrayIconInContainer(
            IUIAutomation uia,
            IUIAutomationCondition trueCond,
            nint containerHwnd,
            nint targetHwnd,
            bool isEnterprise,
            bool requireRightSideOrTrayClass,
            Win32WindowHelper.RECT taskbarRect,
            out string matchedName)
        {
            matchedName = string.Empty;
            IUIAutomationElement? root = null;
            IUIAutomationElementArray? arr = null;
            try
            {
                if (uia.ElementFromHandle(containerHwnd, out root) != 0 || root is null) return false;
                if (root.FindAll(TreeScope_Descendants, trueCond, out arr) != 0 || arr is null) return false;
                if (arr.get_Length(out int count) != 0 || count <= 0) return false;

                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement? el = null;
                    try
                    {
                        if (arr.GetElement(i, out el) != 0 || el is null) continue;
                        if (el.get_CurrentControlType(out int ctrlType) != 0 || ctrlType != UIA_ButtonControlTypeId) continue;

                        _ = el.get_CurrentName(out string? name);
                        _ = el.get_CurrentAutomationId(out string? autoId);
                        _ = el.get_CurrentClassName(out string? clsName);

                        if (IsTaskbarAppListButton(autoId, clsName, name)) continue;
                        if (!MatchesTargetTrayIcon(name, isEnterprise)) continue;

                        bool hasRect = el.get_CurrentBoundingRectangle(out var rect) == 0 && rect.Width >= 4 && rect.Height >= 4;
                        if (requireRightSideOrTrayClass)
                        {
                            bool isTraySpecific = IsExplicitTrayElement(autoId, clsName);
                            bool isRightHalf = hasRect && taskbarRect.Width > 300 &&
                                               (rect.Left + rect.Width / 2) >= taskbarRect.Left + taskbarRect.Width * 0.55;
                            if (!isTraySpecific && !isRightHalf) continue;
                        }

                        matchedName = (name ?? string.Empty).Trim();

                        // 1. Prefer UIA InvokePattern (triggers Explorer's exact Shell_NotifyIcon click WITHOUT moving mouse!)
                        if (TryInvokeElement(el) && WaitUntilWindowVisible(targetHwnd, timeoutMs: 420))
                        {
                            return true;
                        }

                        // 2. Fallback: only if Invoke didn't unhide the window, perform one real left-click on the icon center
                        if (!Win32WindowHelper.IsWindowVisible(targetHwnd) && hasRect)
                        {
                            int offscreen = 0;
                            _ = el.get_CurrentIsOffscreen(out offscreen);
                            if (offscreen == 0)
                            {
                                int cx = rect.Left + rect.Width / 2;
                                int cy = rect.Top + rect.Height / 2;
                                Win32WindowHelper.SendHardwareLeftClickAt(cx, cy, holdMs: 45);
                                if (WaitUntilWindowVisible(targetHwnd, timeoutMs: 600))
                                {
                                    return true;
                                }
                            }
                        }
                    }
                    finally
                    {
                        ReleaseComQuietly(el);
                    }
                }
                return false;
            }
            finally
            {
                ReleaseComQuietly(arr);
                ReleaseComQuietly(root);
            }
        }

        private static bool TryInvokeElement(IUIAutomationElement el)
        {
            object? patObj = null;
            try
            {
                if (el.GetCurrentPattern(UIA_InvokePatternId, out patObj) == 0 &&
                    patObj is IUIAutomationInvokePattern invokePat)
                {
                    return invokePat.Invoke() == 0;
                }
                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                ReleaseComQuietly(patObj);
            }
        }

        private static bool WaitUntilWindowVisible(nint targetHwnd, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (Win32WindowHelper.IsWindowVisible(targetHwnd)) return true;
                Thread.Sleep(35);
            }
            return Win32WindowHelper.IsWindowVisible(targetHwnd);
        }

        private static bool WaitForOverflowVisible(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (FindVisibleOverflowWindow() != nint.Zero) return true;
                Thread.Sleep(30);
            }
            return FindVisibleOverflowWindow() != nint.Zero;
        }

        internal static bool IsTaskbarAppListButton(string? automationId, string? className, string? name)
        {
            string aid = (automationId ?? string.Empty).Trim();
            string cls = (className ?? string.Empty).Trim();
            string nm = (name ?? string.Empty).Trim();

            if (aid.StartsWith("Appid:", StringComparison.OrdinalIgnoreCase)) return true;
            if (cls.Contains("TaskListButton", StringComparison.OrdinalIgnoreCase)) return true;
            if (nm.Contains("运行窗口", StringComparison.Ordinal) ||
                nm.Contains("running window", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        internal static bool IsExplicitTrayElement(string? automationId, string? className)
        {
            string aid = (automationId ?? string.Empty).Trim();
            string cls = (className ?? string.Empty).Trim();
            return aid.Equals("NotifyItemIcon", StringComparison.OrdinalIgnoreCase) ||
                   aid.Contains("Notify", StringComparison.OrdinalIgnoreCase) ||
                   cls.Contains("NotifyIcon", StringComparison.OrdinalIgnoreCase) ||
                   cls.Contains("SystemTray.", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Strictly distinguishes Personal WeChat ("微信"/"WeChat"/"Weixin") from Enterprise WeCom ("企业微信"/"WeCom"/"WXWork")
        /// and excludes our own app ("智美") so we never click the wrong tray icon.
        /// </summary>
        internal static bool MatchesTargetTrayIcon(string? rawName, bool isEnterprise)
        {
            string name = (rawName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (name.Contains("智美", StringComparison.Ordinal)) return false;

            bool looksLikeEnterprise =
                name.Contains("企业微信", StringComparison.Ordinal) ||
                name.Contains("WeCom", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("WXWork", StringComparison.OrdinalIgnoreCase);

            if (isEnterprise)
            {
                return looksLikeEnterprise;
            }

            if (looksLikeEnterprise) return false;

            return name.Equals("微信", StringComparison.Ordinal) ||
                   name.Equals("WeChat", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("Weixin", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("微信", StringComparison.Ordinal) ||
                   name.StartsWith("WeChat", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("Weixin", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool MatchesOverflowChevron(string? rawName, string? automationId, string? className)
        {
            string name = (rawName ?? string.Empty).Trim();
            string aid = (automationId ?? string.Empty).Trim();
            string cls = (className ?? string.Empty).Trim();

            if (aid == "1502") return true; // Classic Windows 10 Notification Chevron
            if (cls.Contains("ChevronIcon", StringComparison.OrdinalIgnoreCase)) return true;

            if (string.IsNullOrWhiteSpace(name)) return false;
            return name.Contains("显示隐藏的图标", StringComparison.Ordinal) ||
                   name.Contains("通知 V 形", StringComparison.Ordinal) ||
                   name.Contains("通知溢出", StringComparison.Ordinal) ||
                   name.Contains("Show hidden icons", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Notification Chevron", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Taskbar Corner Overflow", StringComparison.OrdinalIgnoreCase);
        }

        private static void ReleaseComQuietly(object? comObj)
        {
            if (comObj is null) return;
            try
            {
                if (Marshal.IsComObject(comObj))
                {
                    Marshal.FinalReleaseComObject(comObj);
                }
            }
            catch { }
        }

        // =========================================================================
        // Minimal Verified Windows SDK UIAutomation COM Interop (zero external DLLs)
        // Vtable slots verified 1-to-1 against Windows SDK 10.0.26100.0 UIAutomationClient.h
        // =========================================================================

        [ComImport]
        [Guid("352ffba8-0973-437c-a61f-f64cafd81df9")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationCondition
        {
        }

        [ComImport]
        [Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationInvokePattern
        {
            [PreserveSig] int Invoke();
        }

        [ComImport]
        [Guid("14314595-b4bc-4055-95f2-58f2e42c9855")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElementArray
        {
            [PreserveSig] int get_Length(out int length);
            [PreserveSig] int GetElement(int index, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
        }

        [ComImport]
        [Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            [PreserveSig] int SetFocus();
            [PreserveSig] int GetRuntimeId(out nint runtimeId);
            [PreserveSig] int FindFirst(int scope, IUIAutomationCondition condition, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? found);
            [PreserveSig] int FindAll(int scope, IUIAutomationCondition condition, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElementArray? found);
            [PreserveSig] int FindFirstBuildCache(int scope, IUIAutomationCondition condition, nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? found);
            [PreserveSig] int FindAllBuildCache(int scope, IUIAutomationCondition condition, nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElementArray? found);
            [PreserveSig] int BuildUpdatedCache(nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? updatedElement);
            [PreserveSig] int GetCurrentPropertyValue(int propertyId, out object? retVal);
            [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue, out object? retVal);
            [PreserveSig] int GetCachedPropertyValue(int propertyId, out object? retVal);
            [PreserveSig] int GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue, out object? retVal);
            [PreserveSig] int GetCurrentPatternAs(int patternId, ref Guid riid, out nint patternObject);
            [PreserveSig] int GetCachedPatternAs(int patternId, ref Guid riid, out nint patternObject);
            [PreserveSig] int GetCurrentPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object? patternObject);
            [PreserveSig] int GetCachedPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object? patternObject);
            [PreserveSig] int GetCachedParent([MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? parent);
            [PreserveSig] int GetCachedChildren([MarshalAs(UnmanagedType.Interface)] out IUIAutomationElementArray? children);
            [PreserveSig] int get_CurrentProcessId(out int retVal);
            [PreserveSig] int get_CurrentControlType(out int retVal);
            [PreserveSig] int get_CurrentLocalizedControlType([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentName([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentAcceleratorKey([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentAccessKey([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentHasKeyboardFocus(out int retVal);
            [PreserveSig] int get_CurrentIsKeyboardFocusable(out int retVal);
            [PreserveSig] int get_CurrentIsEnabled(out int retVal);
            [PreserveSig] int get_CurrentAutomationId([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentClassName([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentHelpText([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentCulture(out int retVal);
            [PreserveSig] int get_CurrentIsControlElement(out int retVal);
            [PreserveSig] int get_CurrentIsContentElement(out int retVal);
            [PreserveSig] int get_CurrentIsPassword(out int retVal);
            [PreserveSig] int get_CurrentNativeWindowHandle(out nint retVal);
            [PreserveSig] int get_CurrentItemType([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentIsOffscreen(out int retVal);
            [PreserveSig] int get_CurrentOrientation(out int retVal);
            [PreserveSig] int get_CurrentFrameworkId([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentIsRequiredForForm(out int retVal);
            [PreserveSig] int get_CurrentItemStatus([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentBoundingRectangle(out Win32WindowHelper.RECT retVal);
        }

        [ComImport]
        [Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation
        {
            [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, out int areSame);
            [PreserveSig] int CompareRuntimeIds(nint id1, nint id2, out int areSame);
            [PreserveSig] int GetRootElement([MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? root);
            [PreserveSig] int ElementFromHandle(nint hwnd, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int ElementFromPoint(Win32WindowHelper.POINT pt, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int GetFocusedElement([MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int GetRootElementBuildCache(nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? root);
            [PreserveSig] int ElementFromHandleBuildCache(nint hwnd, nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int ElementFromPointBuildCache(Win32WindowHelper.POINT pt, nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int GetFocusedElementBuildCache(nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int CreateTreeWalker(IUIAutomationCondition pCondition, out nint walker);
            [PreserveSig] int get_ControlViewWalker(out nint walker);
            [PreserveSig] int get_ContentViewWalker(out nint walker);
            [PreserveSig] int get_RawViewWalker(out nint walker);
            [PreserveSig] int get_RawViewCondition([MarshalAs(UnmanagedType.Interface)] out IUIAutomationCondition? condition);
            [PreserveSig] int get_ControlViewCondition([MarshalAs(UnmanagedType.Interface)] out IUIAutomationCondition? condition);
            [PreserveSig] int get_ContentViewCondition([MarshalAs(UnmanagedType.Interface)] out IUIAutomationCondition? condition);
            [PreserveSig] int CreateCacheRequest(out nint cacheRequest);
            [PreserveSig] int CreateTrueCondition([MarshalAs(UnmanagedType.Interface)] out IUIAutomationCondition? newCondition);
        }
    }
}
