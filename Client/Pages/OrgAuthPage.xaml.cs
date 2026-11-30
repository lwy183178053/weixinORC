using System.Net.NetworkInformation;
using Client.Services;
using Client.Services.ZhimeiConnector;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace Client.Pages
{
    public sealed partial class OrgAuthPage : Page
    {
        private const int NetworkAutoRetrySeconds = 10;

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
                    detail: reason);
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
            OrgNameText.Text = string.IsNullOrWhiteSpace(cfg.OrgName) ? "未配置" : cfg.OrgName;
            OrgLicenseText.Text = cfg.HasValidOrgLicense
                ? ConnectorConfigService.MaskSecret(cfg.OrgLicense)
                : "未配置（build_config.ini 缺失）";
            ServerUrlText.Text = string.IsNullOrWhiteSpace(cfg.ImHttpBaseUrl) ? "未配置" : cfg.ImHttpBaseUrl;
            ToolTipService.SetToolTip(ServerUrlText, ServerUrlText.Text);
            VersionText.Text = $"连接器 v{cfg.ConnectorVersion}";
        }

        private void OnNetworkChanged(object? sender, EventArgs e)
        {
            if (_isAuthenticated || _isVerifying || !_lastFailedByNetwork) return;
            bool available = false;
            try { available = NetworkInterface.GetIsNetworkAvailable(); } catch { }
            if (!available) return;

            DispatcherQueue.TryEnqueue(async () =>
            {
                if (_isAuthenticated || _isVerifying || !_lastFailedByNetwork) return;
                await Task.Delay(1200);
                if (_isAuthenticated || _isVerifying || !_lastFailedByNetwork) return;
                AppServices.Logs.Info("IM", "检测到网络恢复，自动重新发起机构认证...");
                _ = RunVerifyAsync(isAutoRetry: true);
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

            ShowVerifyingState(isAutoRetry);

            try
            {
                var cfg = AppServices.ZhimeiConnector.Config;
                var result = await ZhimeiLicenseClient.VerifyOrgAsync(
                    cfg.ImHttpBaseUrl,
                    cfg.OrgLicense,
                    cfg.ConnectorVersion,
                    cts.Token);

                if (cts.IsCancellationRequested) return;

                if (result.Success)
                {
                    _isAuthenticated = true;
                    _lastFailedByNetwork = false;
                    cfg.SetVerifiedOrgName(result.OrgName);
                    RefreshOrgMetadata();
                    AppServices.Logs.Success("IM", $"启动机构认证通过：{cfg.OrgName}（{ConnectorConfigService.MaskSecret(cfg.OrgLicense)}）。");
                    ShowSuccessState(cfg.OrgName);

                    await Task.Delay(320, cts.Token);
                    if (!cts.IsCancellationRequested)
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
                        title: "无法连接认证服务器",
                        detail: result.Message);
                    StartNetworkRetryCountdown();
                }
                else
                {
                    AppServices.Logs.Error("IM", $"启动机构认证被拒绝（code={result.ErrorCode}）：{result.Message}");
                    ShowFailedState(
                        isNetworkError: false,
                        title: "机构认证未通过",
                        detail: result.Message);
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
                    title: "机构认证异常",
                    detail: ex.Message);
                StartNetworkRetryCountdown();
            }
            finally
            {
                _isVerifying = false;
            }
        }

        private void ShowVerifyingState(bool isAutoRetry)
        {
            VerifyingPanel.Visibility = Visibility.Visible;
            VerifyProgressRing.IsActive = true;
            SuccessPanel.Visibility = Visibility.Collapsed;
            FailedPanel.Visibility = Visibility.Collapsed;

            VerifyingTitleText.Text = isAutoRetry
                ? "网络已就绪，正在重新验证机构授权..."
                : "正在连接服务器进行机构认证...";
            VerifyingSubText.Text = "认证通过后将自动进入智美工作台";
        }

        private void ShowSuccessState(string orgName)
        {
            VerifyingPanel.Visibility = Visibility.Collapsed;
            VerifyProgressRing.IsActive = false;
            FailedPanel.Visibility = Visibility.Collapsed;
            SuccessPanel.Visibility = Visibility.Visible;
            SuccessSubText.Text = string.IsNullOrWhiteSpace(orgName)
                ? "正在为您打开智美工作台..."
                : $"已验证机构「{orgName}」，正在进入工作台...";
        }

        private void ShowFailedState(bool isNetworkError, string title, string detail)
        {
            VerifyingPanel.Visibility = Visibility.Collapsed;
            VerifyProgressRing.IsActive = false;
            SuccessPanel.Visibility = Visibility.Collapsed;
            FailedPanel.Visibility = Visibility.Visible;

            ErrorTitleText.Text = title;
            ErrorDetailText.Text = string.IsNullOrWhiteSpace(detail)
                ? "机构认证失败，暂时无法使用本客户端。"
                : detail;

            if (isNetworkError)
            {
                ErrorIcon.Glyph = "\uE839";
                ErrorIcon.Foreground = (Brush)Application.Current.Resources["WarningTextBrush"];
                ErrorTitleText.Foreground = (Brush)Application.Current.Resources["WarningTextBrush"];
                ErrorCardBorder.Background = (Brush)Application.Current.Resources["WarningBgBrush"];
                ErrorCardBorder.BorderBrush = (Brush)Application.Current.Resources["WarningTextBrush"];
                AutoRetryHintText.Text = $"网络恢复后将自动重新认证（{NetworkAutoRetrySeconds} 秒后自动重试）";
            }
            else
            {
                ErrorIcon.Glyph = "\uEA39";
                ErrorIcon.Foreground = (Brush)Application.Current.Resources["DangerTextBrush"];
                ErrorTitleText.Foreground = (Brush)Application.Current.Resources["DangerTextBrush"];
                ErrorCardBorder.Background = (Brush)Application.Current.Resources["DangerBgBrush"];
                ErrorCardBorder.BorderBrush = (Brush)Application.Current.Resources["DangerBorderBrush"];
                AutoRetryHintText.Text = "服务端机构授权不存在、已删除或已停用，无法进入应用。恢复授权后可点击「重试认证」。";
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
                AutoRetryHintText.Text = $"网络恢复后将自动重新认证（{_countdownSec} 秒后自动重试）";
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
