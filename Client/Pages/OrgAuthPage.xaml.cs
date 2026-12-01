using System.Net.NetworkInformation;
using Client.Services;
using Client.Services.ZhimeiConnector;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI;

namespace Client.Pages
{
    public sealed partial class OrgAuthPage : Page
    {
        private const int NetworkAutoRetrySeconds = 10;

        private static readonly SolidColorBrush DotVerifyingBrush = new(Color.FromArgb(255, 165, 180, 252)); // Soft Indigo
        private static readonly SolidColorBrush DotSuccessBrush = new(Color.FromArgb(255, 52, 211, 153));   // Emerald
        private static readonly SolidColorBrush DotWarningBrush = new(Color.FromArgb(255, 251, 191, 36));   // Amber
        private static readonly SolidColorBrush DotDangerBrush = new(Color.FromArgb(255, 252, 165, 165));   // Soft Rose

        private CancellationTokenSource? _verifyCts;
        private DispatcherQueueTimer? _retryCountdownTimer;
        private int _countdownSec;
        private bool _isVerifying;
        private bool _isAuthenticated;
        private bool _lastFailedByNetwork;
        private string? _initialRevokedReason;

        public OrgAuthPage()
        {
            InitializeComponent();
            Loaded += OrgAuthPage_Loaded;
            Unloaded += OrgAuthPage_Unloaded;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _initialRevokedReason = e.Parameter as string;
        }

        private void OrgAuthPage_Loaded(object sender, RoutedEventArgs e)
        {
            MainWindow.Instance?.SetDragRegion(OrgAuthDragRegion);
            RefreshOrgMetadata();

            NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;

            if (!string.IsNullOrWhiteSpace(_initialRevokedReason))
            {
                string reason = _initialRevokedReason!;
                _initialRevokedReason = null;
                ShowFailedState(
                    isNetworkError: false,
                    title: "机构授权已失效",
                    detail: SimplifyDetail(reason, isNetworkError: false));
                return;
            }

            _ = RunVerifyAsync(isAutoRetry: false);
        }

        private void OrgAuthPage_Unloaded(object sender, RoutedEventArgs e)
        {
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            StopCountdown();
            CancelCurrentVerify();
        }

        private void RefreshOrgMetadata()
        {
            var cfg = AppServices.ZhimeiConnector.Config;
            OrgNameText.Text = string.IsNullOrWhiteSpace(cfg.OrgName) ? "未配置机构" : cfg.OrgName;

            string maskedKey = cfg.HasValidOrgLicense
                ? ConnectorConfigService.MaskSecret(cfg.OrgLicense)
                : "未配置";
            string server = string.IsNullOrWhiteSpace(cfg.ImHttpBaseUrl) ? "未配置" : cfg.ImHttpBaseUrl;
            ToolTipService.SetToolTip(OrgBadgeBorder, $"机构授权：{maskedKey}\n认证服务：{server}");
        }

        private void OnNetworkChanged(object? sender, EventArgs e)
        {
            if (_isAuthenticated || _isVerifying || !_lastFailedByNetwork) return;
            bool available = false;
            try { available = NetworkInterface.GetIsNetworkAvailable(); } catch { }
            if (!available) return;

            DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    if (_isAuthenticated || _isVerifying || !_lastFailedByNetwork) return;
                    await Task.Delay(1200);
                    if (_isAuthenticated || _isVerifying || !_lastFailedByNetwork) return;
                    AppServices.Logs.Info("IM", "检测到网络恢复，自动重新发起机构认证...");
                    _ = RunVerifyAsync(isAutoRetry: true);
                }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("IM", $"网络恢复自动重试异常：{ex.Message}");
                }
            });
        }

        private async Task RunVerifyAsync(bool isAutoRetry)
        {
            if (_isVerifying || _isAuthenticated) return;
            _isVerifying = true;
            StopCountdown();
            CancelCurrentVerify();

            var cts = new CancellationTokenSource();
            _verifyCts = cts;
            CancellationToken token = cts.Token;

            ShowVerifyingState(isAutoRetry);

            try
            {
                var cfg = AppServices.ZhimeiConnector.Config;
                var result = await ZhimeiLicenseClient.VerifyOrgAsync(
                    cfg.ImHttpBaseUrl,
                    cfg.OrgLicense,
                    cfg.ConnectorVersion,
                    token);

                if (token.IsCancellationRequested) return;

                if (result.Success)
                {
                    _isAuthenticated = true;
                    _lastFailedByNetwork = false;
                    cfg.SetVerifiedOrgName(result.OrgName);
                    RefreshOrgMetadata();
                    AppServices.Logs.Success("IM", $"启动机构认证通过：{cfg.OrgName}（{ConnectorConfigService.MaskSecret(cfg.OrgLicense)}）。");
                    ShowSuccessState();

                    await Task.Delay(320, token);
                    if (!token.IsCancellationRequested)
                    {
                        MainWindow.Instance?.OnOrgAuthenticatedAndEnterWorkbench();
                    }
                    return;
                }

                _lastFailedByNetwork = result.IsNetworkError;
                if (result.IsNetworkError)
                {
                    AppServices.Logs.Warn("IM", $"启动机构认证暂无法连接服务端：{result.Message}");
                    ShowFailedState(
                        isNetworkError: true,
                        title: "无法连接服务器",
                        detail: SimplifyDetail(result.Message, isNetworkError: true));
                    StartNetworkRetryCountdown();
                }
                else
                {
                    AppServices.Logs.Error("IM", $"启动机构认证被拒绝（code={result.ErrorCode}）：{result.Message}");
                    ShowFailedState(
                        isNetworkError: false,
                        title: "机构授权未通过",
                        detail: SimplifyDetail(result.Message, isNetworkError: false));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _lastFailedByNetwork = true;
                AppServices.Logs.Error("IM", $"启动机构认证异常：{ex.Message}");
                ShowFailedState(
                    isNetworkError: true,
                    title: "无法连接服务器",
                    detail: "请检查网络连接或服务端运行状态");
                StartNetworkRetryCountdown();
            }
            finally
            {
                _isVerifying = false;
            }
        }

        private static string SimplifyDetail(string? raw, bool isNetworkError)
        {
            string s = (raw ?? string.Empty).Trim();
            if (isNetworkError)
            {
                return "服务未响应，联网后将自动重试";
            }
            if (string.IsNullOrWhiteSpace(s))
            {
                return "当前机构授权无效或已被停用，请联系管理员";
            }
            if (s.Length > 52)
            {
                s = s[..52].TrimEnd('，', '。', '；', ',', '.', ' ') + "…";
            }
            return s;
        }

        private void ShowVerifyingState(bool isAutoRetry)
        {
            VerifyingPanel.Visibility = Visibility.Visible;
            VerifyProgressRing.IsActive = true;
            SuccessPanel.Visibility = Visibility.Collapsed;
            FailedPanel.Visibility = Visibility.Collapsed;
            OrgStatusDot.Fill = DotVerifyingBrush;

            VerifyingTitleText.Text = isAutoRetry ? "正在重新验证" : "正在验证机构授权";
            VerifyingSubText.Text = "验证通过后将自动进入";
        }

        private void ShowSuccessState()
        {
            VerifyingPanel.Visibility = Visibility.Collapsed;
            VerifyProgressRing.IsActive = false;
            FailedPanel.Visibility = Visibility.Collapsed;
            SuccessPanel.Visibility = Visibility.Visible;
            OrgStatusDot.Fill = DotSuccessBrush;
            SuccessSubText.Text = "正在打开工作台...";
        }

        private void ShowFailedState(bool isNetworkError, string title, string detail)
        {
            VerifyingPanel.Visibility = Visibility.Collapsed;
            VerifyProgressRing.IsActive = false;
            SuccessPanel.Visibility = Visibility.Collapsed;
            FailedPanel.Visibility = Visibility.Visible;

            ErrorTitleText.Text = title;
            ErrorDetailText.Text = detail;

            if (isNetworkError)
            {
                OrgStatusDot.Fill = DotWarningBrush;
                ErrorIcon.Glyph = "\uE839";
                ErrorIcon.Foreground = (Brush)Application.Current.Resources["WarningTextBrush"];
                ErrorIconBg.Background = (Brush)Application.Current.Resources["WarningBgBrush"];
                AutoRetryBadge.Visibility = Visibility.Visible;
                AutoRetryHintText.Text = $"{NetworkAutoRetrySeconds} 秒后自动重试";
            }
            else
            {
                OrgStatusDot.Fill = DotDangerBrush;
                ErrorIcon.Glyph = "\uE72E";
                ErrorIcon.Foreground = (Brush)Application.Current.Resources["DangerTextBrush"];
                ErrorIconBg.Background = (Brush)Application.Current.Resources["DangerBgBrush"];
                AutoRetryBadge.Visibility = Visibility.Collapsed;
            }
        }

        private void StartNetworkRetryCountdown()
        {
            StopCountdown();
            _countdownSec = NetworkAutoRetrySeconds;

            _retryCountdownTimer ??= DispatcherQueue.CreateTimer();
            _retryCountdownTimer.Interval = TimeSpan.FromSeconds(1);
            _retryCountdownTimer.Tick -= RetryCountdownTimer_Tick;
            _retryCountdownTimer.Tick += RetryCountdownTimer_Tick;
            _retryCountdownTimer.Start();
        }

        private void RetryCountdownTimer_Tick(DispatcherQueueTimer sender, object args)
        {
            if (_isAuthenticated || _isVerifying || !_lastFailedByNetwork)
            {
                StopCountdown();
                return;
            }

            _countdownSec--;
            if (_countdownSec <= 0)
            {
                StopCountdown();
                _ = RunVerifyAsync(isAutoRetry: true);
            }
            else
            {
                AutoRetryHintText.Text = $"{_countdownSec} 秒后自动重试";
            }
        }

        private void StopCountdown()
        {
            if (_retryCountdownTimer is not null)
            {
                _retryCountdownTimer.Stop();
                _retryCountdownTimer.Tick -= RetryCountdownTimer_Tick;
            }
        }

        private void CancelCurrentVerify()
        {
            var prev = _verifyCts;
            _verifyCts = null;
            if (prev is not null)
            {
                try { prev.Cancel(); } catch { }
                try { prev.Dispose(); } catch { }
            }
        }

        private void RetryButton_Click(object sender, RoutedEventArgs e)
        {
            _ = RunVerifyAsync(isAutoRetry: false);
        }

        private void ExitButton_Click(object sender, RoutedEventArgs e)
        {
            MainWindow.Instance?.ForceExit();
        }
    }
}
