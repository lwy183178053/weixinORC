using Client.Pages;
using Client.Services;
using Client.Services.ZhimeiConnector;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using Windows.UI;

namespace Client
{
    public sealed partial class MainWindow : Window
    {
        private const int AuthLogicalWidth = 660;
        private const int AuthLogicalHeight = 340;
        private const int DefaultLogicalWidth = 1440;
        private const int DefaultLogicalHeight = 900;
        private const int MinLogicalWidth = 1120;
        private const int MinLogicalHeight = 680;

        private uint _lastAppliedDpi;
        private int _appliedMinOuterW;
        private int _appliedMinOuterH;
        private bool _isClosed;
        private bool _forceExit;
        private bool _isOrgAuthenticated;
        private bool _trayInitialized;
        private int _transitionVersion;
        private Storyboard? _revealStoryboard;
        private DispatcherQueueTimer? _orgPatrolTimer;

        public static MainWindow? Instance { get; private set; }

        public MainWindow()
        {
            InitializeComponent();
            Instance = this;

            AppServices.MainWindowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);

            AppWindow.Closing += (_, args) =>
            {
                // On the org-auth gate, closing the window ALWAYS exits cleanly (never hides to tray).
                if (!_forceExit && _isOrgAuthenticated && AppServices.ZhimeiConnector.Config.Local.MinimizeToTrayOnClose)
                {
                    args.Cancel = true;
                    MinimizeToTray();
                }
            };

            Closed += (_, _) =>
            {
                _isClosed = true;
                _orgPatrolTimer?.Stop();
                AppServices.ZhimeiConnector.OrgRevoked -= OnOrgRevokedRuntime;
                AppServices.ZhimeiConnector.StateChanged -= OnConnectorStateChangedForTray;
                try { AppServices.ZhimeiConnector.Dispose(); } catch { }
                try { AppServices.WeChatOcrRead.Dispose(); } catch { }
                try { AppServices.Tray.Dispose(); } catch { }
                try { AppServices.FriendAutoAccept.Dispose(); } catch { }
                try { AppServices.WeComSync.Dispose(); } catch { }
                try { VoicePlaybackService.Shared.Dispose(); } catch { }
                try { AppServices.WeChat4Sync.Dispose(); } catch { }
                try { AppServices.Backend.Dispose(); } catch { }
                AppServices.Logs.Info("SYS", "客户端窗口关闭，已释放本地存储、智美连接器、托盘与后台监听资源。");
                AppServices.Logs.Flush();
            };
            RootFrame.ContentTransitions = [];

            ConfigureTitleBar();
            AppServices.Settings.ApplyTheme(AppServices.Settings.IsDarkMode, save: false);
            AppWindow.Changed += AppWindow_Changed;
            AppServices.ZhimeiConnector.OrgRevoked += OnOrgRevokedRuntime;

            if (AppServices.ZhimeiConnector.Config.RequiresOrgLicense)
            {
                // Mandatory compact startup org-auth gate when compile-time OrgLicense is enabled.
                EnterOrgAuthGate();
            }
            else
            {
                // Direct standard IM mode (OrgLicense omitted): skip OrgAuthPage & org patrol and enter workbench directly.
                _isOrgAuthenticated = true;
                InitializeSystemTray();
                EnterWorkbench();
            }
        }

        private void InitializeSystemTray()
        {
            if (_trayInitialized) return;
            _trayInitialized = true;

            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            AppServices.Tray.IsConnectorRunningProvider = () => AppServices.ZhimeiConnector.IsRunning;
            AppServices.Tray.ShowWindowRequested += RestoreFromTray;
            AppServices.Tray.OpenConnectorPageRequested += () =>
            {
                if (!_isOrgAuthenticated) return;
                RestoreFromTray();
                DispatcherQueue.TryEnqueue(() => WorkbenchPage.Current?.OpenConnectorPanel());
            };
            AppServices.Tray.ToggleConnectorRequested += () =>
            {
                if (!_isOrgAuthenticated) return;
                if (AppServices.ZhimeiConnector.IsRunning)
                {
                    AppServices.ZhimeiConnector.StopAll("tray_menu_stop");
                }
                else
                {
                    AppServices.ZhimeiConnector.StartAllConfigured();
                }
            };
            AppServices.Tray.ExitRequested += () =>
            {
                DispatcherQueue.TryEnqueue(ForceExit);
            };
            AppServices.Tray.Initialize(iconPath, "智美 AI 微信连接器（待机）");
            AppServices.ZhimeiConnector.StateChanged += OnConnectorStateChangedForTray;
        }

        public void ForceExit()
        {
            _forceExit = true;
            Close();
        }

        private void OnOrgRevokedRuntime(string reason)
        {
            if (!AppServices.ZhimeiConnector.Config.RequiresOrgLicense) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || !_isOrgAuthenticated) return;
                RevokeOrgAndReturnToAuthGate(reason);
            });
        }

        private void StartOrgRevocationPatrol()
        {
            if (_orgPatrolTimer is null)
            {
                _orgPatrolTimer = DispatcherQueue.CreateTimer();
                _orgPatrolTimer.Interval = TimeSpan.FromMinutes(3);
                _orgPatrolTimer.Tick += async (_, _) =>
                {
                    if (_isClosed || !_isOrgAuthenticated) return;
                    try
                    {
                        var cfg = AppServices.ZhimeiConnector.Config;
                        var res = await ZhimeiLicenseClient.VerifyOrgAsync(
                            cfg.ImHttpBaseUrl,
                            cfg.OrgLicense,
                            cfg.ConnectorVersion);
                        if (!_isClosed && _isOrgAuthenticated && res.IsOrgRevoked)
                        {
                            AppServices.Logs.Error("IM", $"运行期巡检发现机构授权已被删除或停用：{res.Message}");
                            RevokeOrgAndReturnToAuthGate(res.Message);
                        }
                    }
                    catch { }
                };
            }
            _orgPatrolTimer.Start();
        }

        private void RevokeOrgAndReturnToAuthGate(string reason)
        {
            _isOrgAuthenticated = false;
            _orgPatrolTimer?.Stop();

            try { AppServices.ZhimeiConnector.StopAll("org_revoked"); } catch { }
            try { AppServices.WeChatOcrRead.CancelPending(); } catch { }
            try { AppServices.FriendAutoAccept.StopWatching(); } catch { }

            try
            {
                AppWindow.Show();
                if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized)
                {
                    p.Restore();
                }
                Activate();
            }
            catch { }

            EnterOrgAuthGate(string.IsNullOrWhiteSpace(reason) ? "所属机构授权已被服务端删除或停用，无法继续使用。" : reason);
        }

        private void EnterOrgAuthGate(string? revokedReason = null)
        {
            _isOrgAuthenticated = false;
            int version = ++_transitionVersion;

            bool cloaked = BeginCloakedTransition();
            ApplyCompactAuthConstraints();
            ResizeClientAndCenter(AuthLogicalWidth, AuthLogicalHeight);
            RootFrame.Navigate(typeof(OrgAuthPage), revokedReason, new SuppressNavigationTransitionInfo());
            RootFrame.BackStack.Clear();
            _ = FinishCloakedTransitionAsync(version, AuthLogicalWidth, AuthLogicalHeight, cloaked, logEnterWorkbench: false);
        }

        public void OnOrgAuthenticatedAndEnterWorkbench()
        {
            if (_isClosed || _isOrgAuthenticated) return;
            _isOrgAuthenticated = true;
            InitializeSystemTray();
            if (AppServices.ZhimeiConnector.Config.RequiresOrgLicense)
            {
                StartOrgRevocationPatrol();
            }
            EnterWorkbench();
        }

        private void ApplyCompactAuthConstraints()
        {
            if (AppWindow.Presenter is not OverlappedPresenter presenter)
            {
                return;
            }

            if (presenter.State == OverlappedPresenterState.Maximized)
            {
                presenter.Restore();
            }

            _lastAppliedDpi = Win32WindowHelper.GetDpiForWindow(AppServices.MainWindowHandle);
            _appliedMinOuterW = 0;
            _appliedMinOuterH = 0;
            presenter.PreferredMinimumWidth = null;
            presenter.PreferredMinimumHeight = null;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = true;
        }

        private void OnConnectorStateChangedForTray()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;
                AppServices.Tray.UpdateTooltip($"智美连接器 - {AppServices.ZhimeiConnector.SummaryStateText}");
            });
        }

        public void MinimizeToTray()
        {
            try
            {
                AppWindow.Hide();
                AppServices.Logs.Info("TRAY", "窗口已隐藏到系统托盘，连接器继续在后台运行。");
            }
            catch { }
        }

        public void RestoreFromTray()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;
                try
                {
                    AppWindow.Show();
                    if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized)
                    {
                        p.Restore();
                    }
                    Activate();
                    if (_isOrgAuthenticated) ApplyWindowConstraints();
                    Win32WindowHelper.EnsureWindowTrulyActive(AppServices.MainWindowHandle);
                }
                catch { }
            });
        }

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (_isClosed) return;
            if (args.DidPositionChange || args.DidSizeChange)
            {
                uint dpi = Win32WindowHelper.GetDpiForWindow(AppServices.MainWindowHandle);
                if (dpi > 0 && dpi != _lastAppliedDpi)
                {
                    if (_isOrgAuthenticated)
                    {
                        ApplyWindowConstraints();
                    }
                    else
                    {
                        ApplyCompactAuthConstraints();
                        ResizeClientAndCenter(AuthLogicalWidth, AuthLogicalHeight);
                    }
                }

                if (_isOrgAuthenticated &&
                    args.DidSizeChange &&
                    AppWindow.Presenter is OverlappedPresenter p &&
                    p.State == OverlappedPresenterState.Restored &&
                    _appliedMinOuterW > 0 && _appliedMinOuterH > 0)
                {
                    var cur = AppWindow.Size;
                    if (cur.Width > 0 && cur.Height > 0 &&
                        (cur.Width < _appliedMinOuterW - 2 || cur.Height < _appliedMinOuterH - 2))
                    {
                        AppWindow.Resize(new SizeInt32(
                            Math.Max(cur.Width, _appliedMinOuterW),
                            Math.Max(cur.Height, _appliedMinOuterH)));
                    }
                }
            }
        }

        private void ApplyWindowConstraints()
        {
            if (AppWindow.Presenter is not OverlappedPresenter presenter)
            {
                return;
            }

            uint dpi = Win32WindowHelper.GetDpiForWindow(AppServices.MainWindowHandle);
            _lastAppliedDpi = dpi;

            presenter.IsResizable = true;
            presenter.IsMaximizable = true;

            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            var curClient = AppWindow.ClientSize;
            var curOuter = AppWindow.Size;
            int borderW = curClient.Width > 0 && curOuter.Width >= curClient.Width
                ? Math.Clamp(curOuter.Width - curClient.Width, 0, 48)
                : (int)Math.Round(16 * scale);
            int borderH = curClient.Height > 0 && curOuter.Height >= curClient.Height
                ? Math.Clamp(curOuter.Height - curClient.Height, 0, 64)
                : (int)Math.Round(8 * scale);

            int minW = (int)Math.Round(MinLogicalWidth * scale) + borderW;
            int minH = (int)Math.Round(MinLogicalHeight * scale) + borderH;

            var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            if (displayArea is not null)
            {
                var work = displayArea.WorkArea;
                minW = Math.Min(minW, Math.Max(860, work.Width - 24));
                minH = Math.Min(minH, Math.Max(580, work.Height - 24));
            }

            _appliedMinOuterW = minW;
            _appliedMinOuterH = minH;
            presenter.PreferredMinimumWidth = minW;
            presenter.PreferredMinimumHeight = minH;
        }

        private void ConfigureTitleBar()
        {
            ExtendsContentIntoTitleBar = true;

            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(iconPath))
            {
                AppWindow.SetIcon(iconPath);
            }

            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                var titleBar = AppWindow.TitleBar;
                titleBar.ButtonBackgroundColor = Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
                UpdateTitleBarTheme(AppServices.Settings.IsDarkMode);
            }
        }

        public void ApplyWindowTheme(bool isDark)
        {
            RootGrid.RequestedTheme = isDark ? ElementTheme.Dark : ElementTheme.Light;
            UpdateTitleBarTheme(isDark);
        }

        private void UpdateTitleBarTheme(bool isDark)
        {
            if (!AppWindowTitleBar.IsCustomizationSupported())
            {
                return;
            }

            var titleBar = AppWindow.TitleBar;
            if (isDark)
            {
                titleBar.ButtonForegroundColor = Color.FromArgb(255, 224, 228, 238);
                titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 130, 138, 156);
                titleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 255, 255, 255);
                titleBar.ButtonHoverBackgroundColor = Color.FromArgb(255, 36, 41, 56);
                titleBar.ButtonPressedBackgroundColor = Color.FromArgb(255, 48, 55, 74);
            }
            else
            {
                titleBar.ButtonForegroundColor = Color.FromArgb(255, 31, 35, 41);
                titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 130, 136, 148);
                titleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 31, 35, 41);
                titleBar.ButtonHoverBackgroundColor = Color.FromArgb(255, 232, 234, 242);
                titleBar.ButtonPressedBackgroundColor = Color.FromArgb(255, 220, 223, 235);
            }
        }

        public void SetDragRegion(UIElement element)
        {
            SetTitleBar(element);
        }

        public void EnterWorkbench()
        {
            if (!_isOrgAuthenticated)
            {
                EnterOrgAuthGate();
                return;
            }
            int version = ++_transitionVersion;

            bool cloaked = BeginCloakedTransition();
            ApplyWindowConstraints();
            ResizeClientAndCenter(DefaultLogicalWidth, DefaultLogicalHeight);
            RootFrame.Navigate(typeof(WorkbenchPage), null, new SuppressNavigationTransitionInfo());
            RootFrame.BackStack.Clear();
            _ = FinishCloakedTransitionAsync(version, DefaultLogicalWidth, DefaultLogicalHeight, cloaked, logEnterWorkbench: true);
        }

        private bool BeginCloakedTransition()
        {
            _revealStoryboard?.Stop();
            // Cloak the DWM surface BEFORE resizing so cold startup never flashes an oversized frame.
            bool cloaked = Win32WindowHelper.SetWindowCloaked(AppServices.MainWindowHandle, true);
            if (!cloaked)
            {
                // Fallback when DWM cloaking is unavailable: hide content during resize.
                RootFrame.Opacity = 0;
            }
            return cloaked;
        }

        private async Task FinishCloakedTransitionAsync(int version, int targetLogicalWidth, int targetLogicalHeight, bool cloaked, bool logEnterWorkbench)
        {
            try
            {
                if (RootFrame.Content is FrameworkElement page && !page.IsLoaded)
                {
                    var loadedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnPageLoaded(object sender, RoutedEventArgs e)
                    {
                        page.Loaded -= OnPageLoaded;
                        loadedTcs.TrySetResult(true);
                    }

                    page.Loaded += OnPageLoaded;
                    await Task.WhenAny(loadedTcs.Task, Task.Delay(350));
                    page.Loaded -= OnPageLoaded;
                }

                if (_isClosed || version != _transitionVersion)
                {
                    return;
                }

                // Let Page.Loaded handlers (SetDragRegion, initial tab navigation, layout pass) complete first.
                await WaitForLowPriorityUiTurnAsync();
                if (_isClosed || version != _transitionVersion)
                {
                    return;
                }

                // Verify final client size while STILL cloaked so the window never visibly jumps twice.
                var (targetW, targetH) = ComputeTargetClientPixels(targetLogicalWidth, targetLogicalHeight);
                var currentClient = AppWindow.ClientSize;
                if (Math.Abs(currentClient.Width - targetW) > 3 || Math.Abs(currentClient.Height - targetH) > 3)
                {
                    ResizeClientAndCenter(targetLogicalWidth, targetLogicalHeight);
                    await WaitForLowPriorityUiTurnAsync();
                }

                if (_isClosed || version != _transitionVersion)
                {
                    return;
                }

                // Give DWM ~2 frames to commit the fully painted page surface before uncloaking.
                await Task.Delay(32);
                if (_isClosed || version != _transitionVersion)
                {
                    return;
                }

                if (logEnterWorkbench)
                {
                    uint dpi = Win32WindowHelper.GetDpiForWindow(AppServices.MainWindowHandle);
                    var clientSize = AppWindow.ClientSize;
                    var outerSize = AppWindow.Size;
                    AppServices.Logs.Info(
                        "SYS",
                        $"进入工作台：目标 {DefaultLogicalWidth}x{DefaultLogicalHeight} (DPI {dpi})，实际客户区 {clientSize.Width}x{clientSize.Height}，窗口外框 {outerSize.Width}x{outerSize.Height}。");

                    // Pre-warm RapidOCR ONNX models & overlay STA threads quietly in background after UI settles
                    // so the very first WeChat/WeCom OCR task runs at full warm speed with zero cold-start jitter.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(800);
                            OcrVisualOverlay.WarmUp();
                            ClickVisualOverlay.WarmUp();
                            await AppServices.Ocr.RapidEngine.WarmUpAsync();
                        }
                        catch { }
                    });
                }

                if (cloaked)
                {
                    Win32WindowHelper.SetWindowCloaked(AppServices.MainWindowHandle, false);
                }

                PlayRevealFadeIn(cloaked ? 0.90 : 0.0);
            }
            catch
            {
                if (!_isClosed && version == _transitionVersion)
                {
                    Win32WindowHelper.SetWindowCloaked(AppServices.MainWindowHandle, false);
                    RootFrame.Opacity = 1;
                }
            }
        }

        private Task WaitForLowPriorityUiTurnAsync()
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => tcs.TrySetResult(true)))
            {
                tcs.TrySetResult(true);
            }
            return tcs.Task;
        }

        private void PlayRevealFadeIn(double fromOpacity)
        {
            _revealStoryboard?.Stop();
            RootFrame.Opacity = fromOpacity;
            var anim = new DoubleAnimation
            {
                From = fromOpacity,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(95)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(anim, RootFrame);
            Storyboard.SetTargetProperty(anim, "Opacity");

            var sb = new Storyboard();
            sb.Children.Add(anim);
            sb.Completed += (_, _) => RootFrame.Opacity = 1;
            _revealStoryboard = sb;
            sb.Begin();
        }

        private (int width, int height) ComputeTargetClientPixels(int logicalWidth, int logicalHeight)
        {
            uint dpi = Win32WindowHelper.GetDpiForWindow(AppServices.MainWindowHandle);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;

            int width = (int)Math.Round(logicalWidth * scale);
            int height = (int)Math.Round(logicalHeight * scale);

            var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            if (displayArea is not null)
            {
                var work = displayArea.WorkArea;
                width = Math.Min(width, Math.Max(540, work.Width - 40));
                height = Math.Min(height, Math.Max(380, work.Height - 40));
            }

            return (width, height);
        }

        private void ResizeClientAndCenter(int logicalWidth, int logicalHeight)
        {
            var (targetClientW, targetClientH) = ComputeTargetClientPixels(logicalWidth, logicalHeight);
            AppWindow.ResizeClient(new SizeInt32(targetClientW, targetClientH));

            var currentClient = AppWindow.ClientSize;
            var currentOuter = AppWindow.Size;
            int borderW = currentClient.Width > 0 ? Math.Clamp(currentOuter.Width - currentClient.Width, 0, 48) : 0;
            int borderH = currentClient.Height > 0 ? Math.Clamp(currentOuter.Height - currentClient.Height, 0, 64) : 0;

            int desiredOuterW = targetClientW + borderW;
            int desiredOuterH = targetClientH + borderH;
            bool needsOuterFix = currentClient.Width <= 0
                || Math.Abs(currentClient.Width - targetClientW) > 2
                || Math.Abs(currentClient.Height - targetClientH) > 2;

            var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            if (displayArea is not null)
            {
                var work = displayArea.WorkArea;
                int finalOuterW = Math.Min(needsOuterFix ? desiredOuterW : currentOuter.Width, work.Width);
                int finalOuterH = Math.Min(needsOuterFix ? desiredOuterH : currentOuter.Height, work.Height);
                int x = work.X + Math.Max(0, (work.Width - finalOuterW) / 2);
                int y = work.Y + Math.Max(0, (work.Height - finalOuterH) / 2);

                if (needsOuterFix)
                {
                    AppWindow.MoveAndResize(new RectInt32(x, y, finalOuterW, finalOuterH));
                }
                else
                {
                    AppWindow.Move(new PointInt32(x, y));
                }
            }
            else if (needsOuterFix)
            {
                AppWindow.Resize(new SizeInt32(desiredOuterW, desiredOuterH));
            }
        }
    }
}
