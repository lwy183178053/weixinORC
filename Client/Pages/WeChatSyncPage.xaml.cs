using System.Collections.ObjectModel;
using System.Diagnostics;
using Client.Models;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client.Pages
{
    public sealed partial class WeChatSyncPage : Page
    {
        private readonly ObservableCollection<string> _activityLogs = [];
        private readonly ObservableCollection<string> _autoAcceptLogs = [];
        private CancellationTokenSource? _accountAvatarCts;
        private string _hydratedCurrentAvatarUrl = string.Empty;
        private ImageSource? _hydratedCurrentAvatarImage;
        private bool _isInitializingUi = true;

        public WeChatSyncPage()
        {
            InitializeComponent();
            NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
            ActivityLogListView.ItemsSource = _activityLogs;
            AutoAcceptLogListView.ItemsSource = _autoAcceptLogs;
            Loaded += WeChatSyncPage_Loaded;
            Unloaded += WeChatSyncPage_Unloaded;
        }

        private async void WeChatSyncPage_Loaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.WeChat4Sync.AutoSyncStatusChanged -= OnAutoSyncStatusChanged;
            AppServices.WeChat4Sync.ActivityLogged -= OnActivityLogged;
            AppServices.WeChat4Sync.SyncCompleted -= OnSyncCompleted;
            AppServices.WeChat4Sync.AccountsUpdated -= OnAccountsUpdated;
            AppServices.WeComSync.StatusChanged -= OnWeComUpdated;
            AppServices.WeComSync.AccountsUpdated -= OnWeComAccountsUpdated;
            AppServices.WeComSync.ImportedSelectionChanged -= OnWeComAccountsUpdated;
            AppServices.FriendAutoAccept.StateChanged -= OnFriendAutoAcceptStateChanged;
            AppServices.FriendAutoAccept.RecordAdded -= OnFriendAutoAcceptRecordAdded;

            AppServices.Settings.ThemeChanged += OnThemeChanged;
            AppServices.WeChat4Sync.AutoSyncStatusChanged += OnAutoSyncStatusChanged;
            AppServices.WeChat4Sync.ActivityLogged += OnActivityLogged;
            AppServices.WeChat4Sync.SyncCompleted += OnSyncCompleted;
            AppServices.WeChat4Sync.AccountsUpdated += OnAccountsUpdated;
            AppServices.WeComSync.StatusChanged += OnWeComUpdated;
            AppServices.WeComSync.AccountsUpdated += OnWeComAccountsUpdated;
            AppServices.WeComSync.ImportedSelectionChanged += OnWeComAccountsUpdated;
            AppServices.FriendAutoAccept.StateChanged += OnFriendAutoAcceptStateChanged;
            AppServices.FriendAutoAccept.RecordAdded += OnFriendAutoAcceptRecordAdded;

            _isInitializingUi = true;
            var cfg = AppServices.Settings.Current;
            OptImagesCheck.IsChecked = cfg.WeChatSyncIncludeImages;
            OptAvatarsCheck.IsChecked = cfg.WeChatSyncIncludeAvatars;

            AutoAcceptFriendToggle.IsOn = cfg.AutoAcceptFriendEnabled;
            AutoAcceptModeCombo.SelectedIndex = cfg.AutoAcceptTriggerMode switch
            {
                "interval_30" => 1,
                "interval_60" => 2,
                "interval_120" => 3,
                _ => 0
            };
            AutoAcceptPermissionCombo.SelectedIndex = cfg.AutoAcceptChatOnlyPermission ? 1 : 0;
            AutoAcceptRemarkBox.Text = cfg.AutoAcceptRemarkPrefix;
            AutoAcceptTagBox.Text = cfg.AutoAcceptAutoTag;
            AutoAcceptKeywordBox.Text = cfg.AutoAcceptKeywordFilter;
            AutoAcceptIdleCheck.IsChecked = cfg.AutoAcceptOnlyWhenIdle;
            AutoAcceptReturnChatCheck.IsChecked = cfg.AutoAcceptReturnToChatTab;
            AutoAcceptOverlayCheck.IsChecked = cfg.AutoAcceptShowClickOverlay;
            AutoAcceptIncludeExpiredCheck.IsChecked = cfg.AutoAcceptIncludeExpired;
            _isInitializingUi = false;

            AppServices.WeChat4Sync.StartAutoSyncIfConfigured();
            AppServices.WeComSync.StartWatching();

            LoadExistingLogs();
            LoadAutoAcceptLogs();
            RefreshAutoAcceptCard();
            await RefreshAllUiAsync();

            if (AppServices.WeComSync.LoadedAccounts.Count == 0)
            {
                await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: false);
                RefreshWeComCard();
                UpdateOverallHeader();
            }
        }

        private void WeChatSyncPage_Unloaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.WeChat4Sync.AutoSyncStatusChanged -= OnAutoSyncStatusChanged;
            AppServices.WeChat4Sync.ActivityLogged -= OnActivityLogged;
            AppServices.WeChat4Sync.SyncCompleted -= OnSyncCompleted;
            AppServices.WeChat4Sync.AccountsUpdated -= OnAccountsUpdated;
            AppServices.WeComSync.StatusChanged -= OnWeComUpdated;
            AppServices.WeComSync.AccountsUpdated -= OnWeComAccountsUpdated;
            AppServices.WeComSync.ImportedSelectionChanged -= OnWeComAccountsUpdated;
            AppServices.FriendAutoAccept.StateChanged -= OnFriendAutoAcceptStateChanged;
            AppServices.FriendAutoAccept.RecordAdded -= OnFriendAutoAcceptRecordAdded;
            _accountAvatarCts?.Cancel();
            _accountAvatarCts?.Dispose();
            _accountAvatarCts = null;
        }

        private void OnThemeChanged(bool _)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                RefreshWeChatCard();
                RefreshWeComCard();
                RefreshAutoAcceptCard();
                UpdateOverallHeader();
            });
        }

        private void OnAccountsUpdated()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                RefreshWeChatCard();
                UpdateOverallHeader();
            });
        }

        private void OnWeComUpdated(string _) => DispatcherQueue.TryEnqueue(() =>
        {
            RefreshWeComCard();
            UpdateOverallHeader();
        });

        private void OnWeComAccountsUpdated() => DispatcherQueue.TryEnqueue(() =>
        {
            RefreshWeComCard();
            UpdateOverallHeader();
        });

        private void LoadExistingLogs()
        {
            _activityLogs.Clear();
            foreach (var line in AppServices.WeChat4Sync.GetRecentActivityLogs())
            {
                _activityLogs.Add(line);
            }
            if (_activityLogs.Count == 0)
            {
                _activityLogs.Add("等待个人微信与企业微信消息变化中...");
            }
        }

        private void OnAutoSyncStatusChanged(string status)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                WatchStatusSummaryText.Text = status;
                RefreshWeChatCard();
                UpdateOverallHeader();
            });
        }

        private void OnActivityLogged(string stampedLine)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_activityLogs.Count == 1 && _activityLogs[0].StartsWith("等待个人微信", StringComparison.Ordinal))
                {
                    _activityLogs.Clear();
                }
                _activityLogs.Insert(0, stampedLine);
                while (_activityLogs.Count > 80) _activityLogs.RemoveAt(_activityLogs.Count - 1);
            });
        }

        private void OnSyncCompleted(WeChat4SyncReport _)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                RefreshWeChatCard();
                UpdateOverallHeader();
            });
        }

        private async Task RefreshAllUiAsync()
        {
            await AppServices.WeChat4Sync.RefreshMonitoredCountsAsync();
            RefreshWeChatCard();
            RefreshWeComCard();
            UpdateOverallHeader();
        }

        private void UpdateOverallHeader()
        {
            bool wxRunning = WeChat4Paths.FindWeixinProcesses().Count > 0;
            bool wcRunning = WeComPaths.FindWXWorkProcesses().Count > 0 || AppServices.WeComSync.LoadedAccounts.Count > 0;

            if (wxRunning && wcRunning)
            {
                StatusDot.Fill = (Brush)Application.Current.Resources["SuccessTextBrush"];
                StatusBadgeText.Text = "双端在线监听中";
            }
            else if (wxRunning || wcRunning)
            {
                StatusDot.Fill = (Brush)Application.Current.Resources["BrandPrimaryBrush"];
                StatusBadgeText.Text = wxRunning ? "个微在线 · 企微待机" : "企微在线 · 个微待机";
            }
            else
            {
                StatusDot.Fill = (Brush)Application.Current.Resources["TextMutedBrush"];
                StatusBadgeText.Text = "等待微信 / 企微登录";
            }

            RelaunchAdminButton.Visibility = AppServices.WeChat4Sync.LastSyncNeedsAdmin ? Visibility.Visible : Visibility.Collapsed;
        }

        private void EnsureCurrentAccountAvatarHydrated(WeChatAccountDto current)
        {
            string url = current.AvatarUrl?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(url)) return;
            if (string.Equals(_hydratedCurrentAvatarUrl, url, StringComparison.Ordinal) && _hydratedCurrentAvatarImage is not null)
            {
                ApplyCurrentAccountAvatar(_hydratedCurrentAvatarImage, current.AvatarInitial);
                return;
            }

            _hydratedCurrentAvatarUrl = url;
            _accountAvatarCts?.Cancel();
            _accountAvatarCts?.Dispose();
            var cts = new CancellationTokenSource();
            _accountAvatarCts = cts;

            _ = Task.Run(async () =>
            {
                try
                {
                    byte[]? bytes = await AppServices.Backend.DownloadAvatarBytesAsync(url, cts.Token);
                    if (bytes is null || bytes.Length == 0 || cts.IsCancellationRequested) return;
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        if (cts.IsCancellationRequested || !string.Equals(_hydratedCurrentAvatarUrl, url, StringComparison.Ordinal)) return;
                        var img = await ChatImageHelper.BytesToBitmapImageAsync(bytes);
                        if (img is not null && !cts.IsCancellationRequested)
                        {
                            _hydratedCurrentAvatarImage = img;
                            ApplyCurrentAccountAvatar(img, current.AvatarInitial);
                        }
                    });
                }
                catch { }
            }, cts.Token);
        }

        private void ApplyCurrentAccountAvatar(ImageSource? img, string initial)
        {
            string label = string.IsNullOrWhiteSpace(initial) ? "微" : initial;
            if (!string.Equals(CurrentAccountAvatarText.Text, label, StringComparison.Ordinal))
            {
                CurrentAccountAvatarText.Text = label;
            }
            if (img is not null)
            {
                if (!ReferenceEquals(CurrentAccountAvatarImage.Source, img))
                {
                    CurrentAccountAvatarImage.Source = img;
                }
                CurrentAccountAvatarImage.Visibility = Visibility.Visible;
                CurrentAccountAvatarText.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (CurrentAccountAvatarImage.Source is not null)
                {
                    CurrentAccountAvatarImage.Source = null;
                }
                CurrentAccountAvatarImage.Visibility = Visibility.Collapsed;
                CurrentAccountAvatarText.Visibility = Visibility.Visible;
            }
        }

        private void RefreshWeChatCard()
        {
            var sync = AppServices.WeChat4Sync;
            bool wechatRunning = WeChat4Paths.FindWeixinProcesses().Count > 0;
            var current = sync.CurrentOnlineAccount;
            var selfLocal = sync.ActiveReader?.SelfContact;

            KpiMonitoredText.Text = $"{sync.MonitoredCustomersCount} 客户 · {sync.MonitoredGroupsCount} 群";
            WatchStatusSummaryText.Text = sync.WatchStatusText;
            KpiLastSyncText.Text = sync.LastSyncAt.HasValue ? sync.LastSyncAt.Value.ToString("HH:mm:ss") : "等待新消息";

            if (current is not null)
            {
                CurrentAccountNameText.Text = current.DisplayName;
                ImageSource? avatar = current.AvatarImage
                    ?? (string.Equals(_hydratedCurrentAvatarUrl, current.AvatarUrl, StringComparison.Ordinal) ? _hydratedCurrentAvatarImage : null);
                ApplyCurrentAccountAvatar(avatar, current.AvatarInitial);
                if (avatar is null && !string.IsNullOrWhiteSpace(current.AvatarUrl))
                {
                    EnsureCurrentAccountAvatarHydrated(current);
                }

                CurrentAccountIdText.Text = !string.IsNullOrWhiteSpace(current.Alias)
                    ? $"微信号：{current.Alias}"
                    : "当前已登录个人微信";
                CurrentAccountBioText.Text = !string.IsNullOrWhiteSpace(current.Signature) ? current.Signature : string.Empty;
                CurrentAccountBioText.Visibility = string.IsNullOrWhiteSpace(current.Signature) ? Visibility.Collapsed : Visibility.Visible;

                bool showOnline = wechatRunning && current.IsOnline;
                CurrentAccountStatusDot.Fill = (Brush)Application.Current.Resources[showOnline ? "SuccessTextBrush" : "TextMutedBrush"];
                CurrentAccountStatusBadge.Background = (Brush)Application.Current.Resources[showOnline ? "SuccessBgBrush" : "AppInputBgBrush"];
                CurrentAccountStatusText.Foreground = (Brush)Application.Current.Resources[showOnline ? "SuccessTextBrush" : "TextSecondaryBrush"];
                CurrentAccountStatusText.Text = showOnline ? "在线" : (wechatRunning ? "运行中" : "未运行");
                return;
            }

            if (selfLocal is not null)
            {
                CurrentAccountNameText.Text = selfLocal.DisplayName;
                ApplyCurrentAccountAvatar(null, selfLocal.DisplayName.Length > 0 ? selfLocal.DisplayName[..1].ToUpperInvariant() : "微");
                CurrentAccountIdText.Text = !string.IsNullOrWhiteSpace(selfLocal.Alias) ? $"微信号：{selfLocal.Alias}" : "当前已登录个人微信";
                CurrentAccountBioText.Visibility = Visibility.Collapsed;
            }
            else
            {
                CurrentAccountNameText.Text = "等待识别个人微信";
                ApplyCurrentAccountAvatar(null, "微");
                CurrentAccountIdText.Text = wechatRunning ? "已检测到电脑微信，正在自动识别账号资料..." : "请先在电脑上登录个人微信";
                CurrentAccountBioText.Visibility = Visibility.Collapsed;
            }

            CurrentAccountStatusDot.Fill = (Brush)Application.Current.Resources[wechatRunning ? "SuccessTextBrush" : "TextMutedBrush"];
            CurrentAccountStatusBadge.Background = (Brush)Application.Current.Resources[wechatRunning ? "SuccessBgBrush" : "AppInputBgBrush"];
            CurrentAccountStatusText.Foreground = (Brush)Application.Current.Resources[wechatRunning ? "SuccessTextBrush" : "TextSecondaryBrush"];
            CurrentAccountStatusText.Text = wechatRunning ? "运行中" : "未运行";
        }

        private void RefreshWeComCard()
        {
            var wecom = AppServices.WeComSync;
            bool running = WeComPaths.FindWXWorkProcesses().Count > 0;
            var accounts = wecom.LoadedAccounts;

            WeComStatusDot.Fill = (Brush)Application.Current.Resources[running ? "SuccessTextBrush" : (accounts.Count > 0 ? "BrandPrimaryBrush" : "TextMutedBrush")];
            WeComStatusBadge.Background = (Brush)Application.Current.Resources[running ? "SuccessBgBrush" : (accounts.Count > 0 ? "BrandSoftBgBrush" : "AppInputBgBrush")];
            WeComStatusBadgeText.Foreground = (Brush)Application.Current.Resources[running ? "SuccessTextBrush" : (accounts.Count > 0 ? "BrandPrimaryBrush" : "TextSecondaryBrush")];
            WeComStatusBadgeText.Text = running ? "在线" : (accounts.Count > 0 ? "离线缓存" : "未运行");

            int importedContacts = wecom.GetImportedContactKeys().Count;
            int importedGroups = wecom.GetImportedGroupKeys().Count;
            WeComKpiCorpsText.Text = $"{accounts.Count} 家企业";
            WeComKpiTotalsText.Text = $"{importedContacts} 联系人 · {importedGroups} 群";
            WeComWatchSummaryText.Text = wecom.StatusText;

            if (accounts.Count > 0)
            {
                var primary = accounts[0];
                WeComPrimaryNameText.Text = primary.CorpName;
                WeComAvatarInitialText.Text = primary.CorpName.Length > 0 ? primary.CorpName[..1].ToUpperInvariant() : "企";
                WeComPrimarySubText.Text = primary.SelfUser.DisplayName;
            }
            else
            {
                WeComPrimaryNameText.Text = "等待识别企业微信";
                WeComAvatarInitialText.Text = "企";
                WeComPrimarySubText.Text = running ? "已检测到企业微信，正在自动加载企业空间..." : "请先在电脑上登录企业微信";
            }
        }

        private void OptCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi) return;
            AppServices.Settings.Current.WeChatSyncIncludeImages = OptImagesCheck.IsChecked == true;
            AppServices.Settings.Current.WeChatSyncIncludeAvatars = OptAvatarsCheck.IsChecked == true;
            AppServices.Settings.Save();
        }

        // ---- Auto-Accept WeChat Friend Requests Handlers ----

        private void OnFriendAutoAcceptStateChanged() => DispatcherQueue.TryEnqueue(RefreshAutoAcceptCard);

        private void OnFriendAutoAcceptRecordAdded(FriendAutoAcceptRecord rec)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_autoAcceptLogs.Count == 1 && _autoAcceptLogs[0].StartsWith("暂无自动同意记录", StringComparison.Ordinal))
                {
                    _autoAcceptLogs.Clear();
                }
                _autoAcceptLogs.Insert(0, rec.FormattedLine);
                while (_autoAcceptLogs.Count > 60) _autoAcceptLogs.RemoveAt(_autoAcceptLogs.Count - 1);
                RefreshAutoAcceptCard();
            });
        }

        private void LoadAutoAcceptLogs()
        {
            _autoAcceptLogs.Clear();
            foreach (var r in AppServices.FriendAutoAccept.GetRecentRecords())
            {
                _autoAcceptLogs.Add(r.FormattedLine);
            }
            if (_autoAcceptLogs.Count == 0)
            {
                _autoAcceptLogs.Add("暂无自动同意记录。开启上方开关后将自动检测并显示每次 OCR 识别与同意结果。");
            }
        }

        private void RefreshAutoAcceptCard()
        {
            var svc = AppServices.FriendAutoAccept;
            var cfg = AppServices.Settings.Current;
            bool enabled = cfg.AutoAcceptFriendEnabled;
            bool runningNow = svc.IsExecuting;

            AutoAcceptStatusDot.Fill = (Brush)Application.Current.Resources[
                runningNow ? "BrandPrimaryBrush" : (enabled ? "SuccessTextBrush" : "TextMutedBrush")];
            AutoAcceptStatusBadge.Background = (Brush)Application.Current.Resources[
                runningNow ? "BrandSoftBgBrush" : (enabled ? "SuccessBgBrush" : "AppInputBgBrush")];
            AutoAcceptStatusText.Foreground = (Brush)Application.Current.Resources[
                runningNow ? "BrandPrimaryBrush" : (enabled ? "SuccessTextBrush" : "TextSecondaryBrush")];
            AutoAcceptStatusText.Text = runningNow ? "OCR 执行中..." : (enabled ? "自动监听中" : "未开启");

            string lastCheck = svc.LastCheckedAt.HasValue ? svc.LastCheckedAt.Value.ToString("HH:mm:ss") : "尚未执行";
            AutoAcceptStatsText.Text = $"累计已自动同意 {cfg.AutoAcceptTotalAcceptedCount} 位好友 · 上次检测：{lastCheck} · {svc.StatusText}";
        }

        private void AutoAcceptFriendToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi) return;
            AppServices.FriendAutoAccept.ConfigureEnabled(AutoAcceptFriendToggle.IsOn);
            RefreshAutoAcceptCard();
            ShowBanner(AutoAcceptFriendToggle.IsOn ? "✓ 已开启自动同意微信好友申请" : "已关闭自动同意微信好友申请", isError: false);
        }

        private void AutoAcceptConfig_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi) return;
            SaveAutoAcceptSettingsFromUi();
        }

        private void AutoAcceptText_Changed(object sender, TextChangedEventArgs e)
        {
            if (_isInitializingUi) return;
            SaveAutoAcceptSettingsFromUi();
        }

        private void SaveAutoAcceptSettingsFromUi()
        {
            var cfg = AppServices.Settings.Current;
            if (AutoAcceptModeCombo.SelectedItem is ComboBoxItem modeItem && modeItem.Tag is string modeTag)
            {
                cfg.AutoAcceptTriggerMode = modeTag;
            }
            if (AutoAcceptPermissionCombo.SelectedItem is ComboBoxItem permItem && permItem.Tag is string permTag)
            {
                cfg.AutoAcceptChatOnlyPermission = string.Equals(permTag, "chat_only", StringComparison.OrdinalIgnoreCase);
            }
            cfg.AutoAcceptRemarkPrefix = AutoAcceptRemarkBox.Text?.Trim() ?? string.Empty;
            cfg.AutoAcceptAutoTag = AutoAcceptTagBox.Text?.Trim() ?? string.Empty;
            cfg.AutoAcceptKeywordFilter = AutoAcceptKeywordBox.Text?.Trim() ?? string.Empty;
            cfg.AutoAcceptOnlyWhenIdle = AutoAcceptIdleCheck.IsChecked == true;
            cfg.AutoAcceptReturnToChatTab = AutoAcceptReturnChatCheck.IsChecked == true;
            cfg.AutoAcceptShowClickOverlay = AutoAcceptOverlayCheck.IsChecked == true;
            cfg.AutoAcceptIncludeExpired = AutoAcceptIncludeExpiredCheck.IsChecked == true;
            AppServices.Settings.Save();
            AppServices.FriendAutoAccept.NotifyConfigUpdated();
            RefreshAutoAcceptCard();
        }

        private void ClearAutoAcceptLogs_Click(object sender, RoutedEventArgs e)
        {
            AppServices.FriendAutoAccept.ClearRecords();
            LoadAutoAcceptLogs();
        }

        private void RelaunchAdminButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath)) return;
                Process.Start(new ProcessStartInfo { FileName = exePath, UseShellExecute = true, Verb = "runas" });
                Application.Current.Exit();
            }
            catch (Exception ex)
            {
                ShowBanner($"管理员重启失败：{ex.Message}", isError: true);
            }
        }

        private static void ShowBanner(string message, bool isError) =>
            WorkbenchPage.Current?.ShowToast(message, isError);
    }
}
