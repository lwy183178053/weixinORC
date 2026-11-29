using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.Http;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;
using Client.Services.ZhimeiConnector;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace Client.Pages
{
    public sealed partial class ConnectorBridgePage : Page
    {
        private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

        private readonly ObservableCollection<string> _imLogs = [];
        private readonly List<ConnectorLogEntry> _allImLogEntries = [];
        private List<WeComAccountSnapshot> _wecomAccounts = [];
        private List<WeChat4Group> _taskBGroups = [];
        private string _lastTaskAMarkdown = string.Empty;
        private string _quickDownMediaPath = string.Empty;
        private bool _quickDownMediaIsAudio;
        private int _activeTabIndex;
        private bool _isInitializingUi;
        private bool _hasLoadedConfigIntoFields;

        public ConnectorBridgePage()
        {
            InitializeComponent();
            NavigationCacheMode = NavigationCacheMode.Required;
            ImLogListView.ItemsSource = _imLogs;
            Loaded += ConnectorBridgePage_Loaded;
            Unloaded += ConnectorBridgePage_Unloaded;
        }

        private async void ConnectorBridgePage_Loaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.WeComSync.AccountsUpdated -= OnWeComUpdated;
            AppServices.ZhimeiConnector.StateChanged -= OnImStateChanged;
            AppServices.ZhimeiConnector.LogAdded -= OnImLogAdded;

            AppServices.Settings.ThemeChanged += OnThemeChanged;
            AppServices.WeComSync.AccountsUpdated += OnWeComUpdated;
            AppServices.ZhimeiConnector.StateChanged += OnImStateChanged;
            AppServices.ZhimeiConnector.LogAdded += OnImLogAdded;

            if (!_hasLoadedConfigIntoFields)
            {
                LoadConnectorConfigIntoUi();
                _hasLoadedConfigIntoFields = true;
            }

            LoadExistingImLogs();
            SwitchTab(_activeTabIndex);
            RefreshUiState();

            if (AppServices.WeComSync.LoadedAccounts.Count == 0)
            {
                await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: false);
                RefreshUiState();
            }
        }

        private void ConnectorBridgePage_Unloaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.WeComSync.AccountsUpdated -= OnWeComUpdated;
            AppServices.ZhimeiConnector.StateChanged -= OnImStateChanged;
            AppServices.ZhimeiConnector.LogAdded -= OnImLogAdded;
        }

        private void OnThemeChanged(bool _) => DispatcherQueue.TryEnqueue(() =>
        {
            UpdateTabVisuals();
            RefreshUiState();
        });

        private void OnWeComUpdated() => DispatcherQueue.TryEnqueue(RefreshUiState);
        private void OnImStateChanged() => DispatcherQueue.TryEnqueue(RefreshUiState);

        private void OnImLogAdded(ConnectorLogEntry entry)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _allImLogEntries.Insert(0, entry);
                while (_allImLogEntries.Count > 300) _allImLogEntries.RemoveAt(_allImLogEntries.Count - 1);
                ApplyImLogFilter();
            });
        }

        private void LoadExistingImLogs()
        {
            _allImLogEntries.Clear();
            foreach (var item in AppServices.ZhimeiConnector.GetRecentLogs())
            {
                _allImLogEntries.Add(item);
            }
            ApplyImLogFilter();
        }

        private void ApplyImLogFilter()
        {
            string filter = ((ImLogFilterCombo?.SelectedItem as ComboBoxItem)?.Tag as string) ?? "ALL";
            _imLogs.Clear();

            foreach (var entry in _allImLogEntries)
            {
                if (filter != "ALL" && !string.Equals(entry.Level, filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                _imLogs.Add(entry.FormattedLine);
                if (_imLogs.Count >= 240) break;
            }

            if (_imLogs.Count == 0)
            {
                _imLogs.Add(filter == "ALL"
                    ? "暂无连接器日志。填入账号 licence 保存并点击右上角「运行连接器」即可建立智美 IM WebSocket 直连。"
                    : $"当前筛选（{filter}）下暂无日志记录。");
            }
        }

        private void ImLogFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitializingUi) ApplyImLogFilter();
        }

        private void LoadConnectorConfigIntoUi()
        {
            _isInitializingUi = true;
            try
            {
                var cfgSvc = AppServices.ZhimeiConnector.Config;
                cfgSvc.Load();
                var local = cfgSvc.Local;
                var preset = cfgSvc.OrgPreset;

                ImPlatformCombo.SelectedIndex = cfgSvc.EffectivePlatform == "wechat_work" ? 1 : 0;
                ImPlatformCombo.IsEnabled = preset.PlatformMode is not ("wechat" or "wechat_work");

                ImConnectorKeyBox.Password = local.ConnectorKey;
                ImOrgLicenceBox.Password = local.OrgLicenceOverride;
                ImThirdAccountIdBox.Text = local.ThirdAccountId > 0 ? local.ThirdAccountId.ToString() : string.Empty;
                ImWsUrlBox.Text = !string.IsNullOrWhiteSpace(local.ImWsUrlOverride) ? local.ImWsUrlOverride : preset.ImWsUrl;
                ImHttpBaseUrlBox.Text = !string.IsNullOrWhiteSpace(local.ImHttpBaseUrlOverride) ? local.ImHttpBaseUrlOverride : preset.ImHttpBaseUrl;
                ImAutoStartCheck.IsChecked = local.AutoStartConnector;
                ImMinimizeToTrayCheck.IsChecked = local.MinimizeToTrayOnClose;

                OrgPresetStatusText.Text = preset.LoadedFromFile
                    ? $"已预置机构：{(string.IsNullOrWhiteSpace(preset.OrgName) ? "机构版" : preset.OrgName)} ({ConnectorConfigService.MaskSecret(preset.OrgLicence)})"
                    : "机构预置：未检测到 org_preset.json（支持手动填写）";
                ConfigPathHintText.Text = cfgSvc.ConfigFilePath;
            }
            finally
            {
                _isInitializingUi = false;
            }
        }

        private void RefreshUiState()
        {
            _isInitializingUi = true;
            try
            {
                var im = AppServices.ZhimeiConnector;
                var res = Application.Current.Resources;

                // Header status & badges
                string dotBrushKey = im.State switch
                {
                    ImConnectorState.Running => "SuccessTextBrush",
                    ImConnectorState.AuthBlocked => "DangerTextBrush",
                    ImConnectorState.PausedByEnvironment or ImConnectorState.Reconnecting => "WarningTextBrush",
                    ImConnectorState.CheckingAccount or ImConnectorState.Connecting or ImConnectorState.Authenticating => "BrandPrimaryBrush",
                    _ => "TextMutedBrush"
                };
                string badgeBgKey = im.State switch
                {
                    ImConnectorState.Running => "SuccessBgBrush",
                    ImConnectorState.AuthBlocked => "DangerBgBrush",
                    ImConnectorState.PausedByEnvironment or ImConnectorState.Reconnecting => "WarningBgBrush",
                    ImConnectorState.CheckingAccount or ImConnectorState.Connecting or ImConnectorState.Authenticating => "BrandSoftBgBrush",
                    _ => "AppInputBgBrush"
                };
                ImStatusDot.Fill = (Brush)res[dotBrushKey];
                ImStatusBadge.Background = (Brush)res[badgeBgKey];
                ImStatusBadgeText.Foreground = (Brush)res[dotBrushKey];
                ImStatusBadgeText.Text = im.StateText;

                ImLatencyBadgeText.Text = im.LastPingRttMs >= 0 ? $"RTT {im.LastPingRttMs}ms" : "RTT --";
                LastPongTimeText.Text = im.LastPongUtc.HasValue
                    ? $"心跳：{im.LastPongUtc.Value.ToLocalTime():HH:mm:ss}"
                    : "心跳：--";

                ImRunStopButton.Content = im.IsRunning ? "■ 停止连接器" : "▶ 运行连接器";
                ImRunStopButton.Style = (Style)res[im.IsRunning ? "DangerOutlineButtonStyle" : "PrimaryVioletButtonStyle"];

                // Alert banner
                if (!string.IsNullOrWhiteSpace(im.LastError) &&
                    im.State is ImConnectorState.AuthBlocked or ImConnectorState.PausedByEnvironment or ImConnectorState.Reconnecting)
                {
                    ImAlertBanner.Visibility = Visibility.Visible;
                    ImAlertBannerText.Text = im.LastError;
                }
                else
                {
                    ImAlertBanner.Visibility = Visibility.Collapsed;
                }

                // Bound account & metrics
                string platLabel = im.BoundPlatform == "wechat_work" ? "企业微信" : "个人微信";
                string dispName = !string.IsNullOrWhiteSpace(im.BoundAccountName)
                    ? im.BoundAccountName
                    : (!string.IsNullOrWhiteSpace(im.Config.Local.LastBoundDisplayName)
                        ? $"{im.Config.Local.LastBoundDisplayName}（上次绑定）"
                        : "尚未绑定（点击右上角「运行连接器」自动采集校验）");
                BoundAccountNameText.Text = dispName;

                string boundId = !string.IsNullOrWhiteSpace(im.BoundAccountId)
                    ? im.BoundAccountId
                    : im.Config.Local.LastBoundThirdPartyUserId;
                BoundAccountIdText.Text = string.IsNullOrWhiteSpace(boundId)
                    ? $"平台：{platLabel} · 账号 ID：--"
                    : $"平台：{platLabel} · 账号 ID：{boundId} · PID={(im.TargetProcessPid > 0 ? im.TargetProcessPid.ToString() : "--")}";

                BoundConnectorIdText.Text =
                    $"connector_id：{(string.IsNullOrWhiteSpace(im.ConnectorId) ? "--" : im.ConnectorId)} · third_account_id：{(im.ActiveThirdAccountId > 0 ? im.ActiveThirdAccountId.ToString() : "--")}";

                string avatarUrl = !string.IsNullOrWhiteSpace(im.BoundAccountAvatarUrl)
                    ? im.BoundAccountAvatarUrl
                    : im.Config.Local.LastBoundAvatarUrl;
                BoundAvatarStatusText.Text = string.IsNullOrWhiteSpace(avatarUrl)
                    ? "当前账号头像：待运行校验时采集（本地缓存 / CDN）"
                    : $"当前账号头像：已就绪（{(avatarUrl.Length > 48 ? avatarUrl[..48] + "..." : avatarUrl)}）";

                ImReadyPillText.Text = im.LastWeChatReady ? "客户端已就绪" : "客户端未就绪";
                ImReadyPill.Background = (Brush)res[im.LastWeChatReady ? "SuccessBgBrush" : "AppInputBgBrush"];
                ImReadyPillText.Foreground = (Brush)res[im.LastWeChatReady ? "SuccessTextBrush" : "TextSecondaryBrush"];

                MetricUpCountText.Text = im.UpstreamSentCount.ToString();
                MetricDownOkText.Text = im.DownlinkExecutedCount.ToString();
                MetricDownFailText.Text = im.DownlinkFailedCount.ToString();

                // Local desktop clients summary
                var wxProcs = WeChat4Paths.FindWeixinProcesses();
                var wxReader = AppServices.WeChat4Sync.ActiveReader;
                string wxId = AppServices.WeChat4Sync.ActiveOwnerWxid;
                string wxNick = wxReader?.SelfContact?.NickName ?? string.Empty;
                int wecomExtGroups = wxReader?.Groups.Count(g => g.IsWeComGroup) ?? 0;
                LocalWeChatSummaryText.Text = wxProcs.Count > 0
                    ? $"个人微信：Weixin.exe (PID {wxProcs[0].Pid}) · {(string.IsNullOrWhiteSpace(wxNick) ? (string.IsNullOrWhiteSpace(wxId) ? "待加载" : wxId) : wxNick)} · 好友 {wxReader?.Friends.Count ?? 0} / 群 {wxReader?.Groups.Count ?? 0}（企微外部群 {wecomExtGroups}）"
                    : "个人微信：未检测到运行进程（登录电脑微信后自动识别）";

                int wcPid = WeComPaths.GetPrimaryWXWorkPid();
                var wcReader = AppServices.WeComSync.ActiveReader;
                LocalWeComSummaryText.Text = wcReader is not null
                    ? $"企业微信：{(wcPid > 0 ? $"PID {wcPid}" : "离线缓存")} · {wcReader.SelfCorpName} ({wcReader.SelfUser?.DisplayName ?? wcReader.AccountId}) · 联系人 {wcReader.Users.Count} / 群 {wcReader.Groups.Count}"
                    : (wcPid > 0 ? $"企业微信：PID {wcPid}（点击「刷新状态」加载数据）" : "企业微信：未检测到运行进程");

                _wecomAccounts = AppServices.WeComSync.LoadedAccounts.ToList();
                WeComPrimaryCorpCombo.Items.Clear();
                int selectedIndex = -1;
                for (int i = 0; i < _wecomAccounts.Count; i++)
                {
                    var a = _wecomAccounts[i];
                    WeComPrimaryCorpCombo.Items.Add($"{a.CorpName} · {a.SelfUser.DisplayName} ({a.AccountId})");
                    if (a.IsPrimary) selectedIndex = i;
                }
                if (selectedIndex >= 0) WeComPrimaryCorpCombo.SelectedIndex = selectedIndex;

                var desk = WindowsSessionGuard.CheckInteractiveStatus();
                DesktopGuardSummaryText.Text = im.IsRunning
                    ? $"运行环境：{im.EnvironmentStatusText}"
                    : $"桌面环境自检：{(desk.IsInteractive ? "正常（桌面可交互，支持 OCR 下行）" : desk.Message)}";
            }
            finally
            {
                _isInitializingUi = false;
            }
        }

        // ==================== Sub-Tab Switching ====================

        private void SwitchTab(int index)
        {
            _activeTabIndex = index;
            DirectImPanel.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
            VerifyPanel.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
            PolicyPanel.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;

            UpdateTabVisuals();
            if (index == 1 && _taskBGroups.Count == 0)
            {
                PopulateTaskBGroupsFromActiveReader();
            }
        }

        private void UpdateTabVisuals()
        {
            var activeFg = (Brush)Application.Current.Resources["BrandPrimaryBrush"];
            var inactiveFg = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            var transparent = new SolidColorBrush(Colors.Transparent);

            SetTabStyle(TabDirectImIcon, TabDirectImText, TabDirectImLine, _activeTabIndex == 0, activeFg, inactiveFg, transparent);
            SetTabStyle(TabVerifyIcon, TabVerifyText, TabVerifyLine, _activeTabIndex == 1, activeFg, inactiveFg, transparent);
            SetTabStyle(TabPolicyIcon, TabPolicyText, TabPolicyLine, _activeTabIndex == 2, activeFg, inactiveFg, transparent);
        }

        private static void SetTabStyle(FontIcon icon, TextBlock text, Border line, bool active, Brush activeFg, Brush inactiveFg, Brush transparent)
        {
            icon.Foreground = active ? activeFg : inactiveFg;
            text.Foreground = active ? activeFg : inactiveFg;
            text.FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            line.Background = active ? activeFg : transparent;
        }

        private void SwitchTabDirectIm_Click(object sender, RoutedEventArgs e) => SwitchTab(0);
        private void SwitchTabVerify_Click(object sender, RoutedEventArgs e) => SwitchTab(1);
        private void SwitchTabPolicy_Click(object sender, RoutedEventArgs e) => SwitchTab(2);
        private void OpenApiDocsButton_Click(object sender, RoutedEventArgs e) => WorkbenchPage.Current?.SwitchSection("apidocs");

        // ==================== Tab 1: Zhimei IM Connector Actions ====================

        private void SaveConnectorConfig_Click(object sender, RoutedEventArgs e)
        {
            var cfgSvc = AppServices.ZhimeiConnector.Config;
            var local = cfgSvc.Local;
            var preset = cfgSvc.OrgPreset;

            if (ImPlatformCombo.SelectedItem is ComboBoxItem cbi && cbi.Tag is string tag)
            {
                local.Platform = ConnectorConfigService.NormalizePlatform(tag);
            }
            local.ConnectorKey = ImConnectorKeyBox.Password.Trim();
            local.OrgLicenceOverride = ImOrgLicenceBox.Password.Trim();
            local.ThirdAccountId = int.TryParse(ImThirdAccountIdBox.Text.Trim(), out int tid) && tid > 0 ? tid : 0;

            string wsUrl = ImWsUrlBox.Text.Trim();
            local.ImWsUrlOverride = string.Equals(wsUrl, preset.ImWsUrl, StringComparison.OrdinalIgnoreCase) ? string.Empty : wsUrl;

            string httpUrl = ImHttpBaseUrlBox.Text.Trim().TrimEnd('/');
            local.ImHttpBaseUrlOverride = string.Equals(httpUrl, preset.ImHttpBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ? string.Empty : httpUrl;

            local.AutoStartConnector = ImAutoStartCheck.IsChecked == true;
            local.MinimizeToTrayOnClose = ImMinimizeToTrayCheck.IsChecked == true;

            cfgSvc.Save();
            RefreshUiState();
            WorkbenchPage.Current?.ShowToast($"✓ 已保存连接器配置至 config.json（licence={ConnectorConfigService.MaskSecret(local.ConnectorKey)}）");
        }

        private void RestoreDefaultEndpoints_Click(object sender, RoutedEventArgs e)
        {
            var preset = AppServices.ZhimeiConnector.Config.OrgPreset;
            ImWsUrlBox.Text = preset.ImWsUrl;
            ImHttpBaseUrlBox.Text = preset.ImHttpBaseUrl;
            WorkbenchPage.Current?.ShowToast("已恢复默认服务端点地址，点击「保存配置」生效");
        }

        private void CopyWsUrlButton_Click(object sender, RoutedEventArgs e)
        {
            string url = ImWsUrlBox.Text.Trim();
            if (!string.IsNullOrEmpty(url) && Win32WindowHelper.SetClipboardUnicodeText(url))
            {
                WorkbenchPage.Current?.ShowToast($"已复制：{url}");
            }
        }

        private void OpenConfigFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string? dir = Path.GetDirectoryName(AppServices.ZhimeiConnector.Config.ConfigFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                WorkbenchPage.Current?.ShowToast($"打开目录失败：{ex.Message}", isError: true);
            }
        }

        private async void ProbeEndpointButton_Click(object sender, RoutedEventArgs e)
        {
            string baseUrl = ImHttpBaseUrlBox.Text.Trim().TrimEnd('/');
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                WorkbenchPage.Current?.ShowToast("请先填写文件上传基准地址", isError: true);
                return;
            }

            ProbeEndpointButton.IsEnabled = false;
            EndpointProbeResultText.Visibility = Visibility.Visible;
            EndpointProbeResultText.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            EndpointProbeResultText.Text = $"正在检测 {baseUrl} 连通性...";

            var sw = Stopwatch.StartNew();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, baseUrl);
                using var resp = await ProbeHttp.SendAsync(req);
                sw.Stop();
                EndpointProbeResultText.Foreground = (Brush)Application.Current.Resources["SuccessTextBrush"];
                EndpointProbeResultText.Text = $"✓ 服务端点网络可达：HTTP {(int)resp.StatusCode}，耗时 {sw.ElapsedMilliseconds} ms";
                WorkbenchPage.Current?.ShowToast($"✓ 服务端点可达（{sw.ElapsedMilliseconds} ms）");
            }
            catch (Exception ex)
            {
                sw.Stop();
                EndpointProbeResultText.Foreground = (Brush)Application.Current.Resources["DangerTextBrush"];
                EndpointProbeResultText.Text = $"✕ 连通性检测失败（{sw.ElapsedMilliseconds} ms）：{ex.Message}";
                WorkbenchPage.Current?.ShowToast($"连通性检测失败：{ex.Message}", isError: true);
            }
            finally
            {
                ProbeEndpointButton.IsEnabled = true;
            }
        }

        private void ImRunStopButton_Click(object sender, RoutedEventArgs e)
        {
            if (AppServices.ZhimeiConnector.IsRunning)
            {
                AppServices.ZhimeiConnector.Stop("user_clicked_stop");
            }
            else
            {
                SaveConnectorConfig_Click(sender, e);
                AppServices.ZhimeiConnector.Start();
            }
            RefreshUiState();
        }

        private async void ManualImSyncButton_Click(object sender, RoutedEventArgs e)
        {
            var (ok, msg) = await AppServices.ZhimeiConnector.ManualTriggerFullSyncAsync();
            WorkbenchPage.Current?.ShowToast(msg, isError: !ok);
        }

        private void ExportImLogsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = AppServices.ZhimeiConnector.ExportLogsToFile();
                WorkbenchPage.Current?.ShowToast($"✓ 日志已导出：{path}");
            }
            catch (Exception ex)
            {
                WorkbenchPage.Current?.ShowToast($"导出日志失败：{ex.Message}", isError: true);
            }
        }

        private void CopyImLogsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_imLogs.Count == 0) return;
            string joined = string.Join(Environment.NewLine, _imLogs);
            if (Win32WindowHelper.SetClipboardUnicodeText(joined))
            {
                WorkbenchPage.Current?.ShowToast($"✓ 已复制 {_imLogs.Count} 条连接器日志");
            }
        }

        private void ClearImLogsButton_Click(object sender, RoutedEventArgs e)
        {
            AppServices.ZhimeiConnector.ClearLogs();
            LoadExistingImLogs();
        }

        private async void WeComPrimaryCorpCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializingUi) return;
            int idx = WeComPrimaryCorpCombo.SelectedIndex;
            if (idx < 0 || idx >= _wecomAccounts.Count) return;
            var target = _wecomAccounts[idx];
            if (target.IsPrimary) return;

            var (ok, msg) = await AppServices.WeComSync.SwitchPrimaryAccountAsync(target.AccountId);
            RefreshUiState();
            WorkbenchPage.Current?.ShowToast(ok ? $"✓ 已将企微主企业切换为「{target.CorpName}」" : msg, isError: !ok);
        }

        private async void RefreshAllStatusButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshAllStatusButton.IsEnabled = false;
            try
            {
                WorkbenchPage.Current?.ShowToast("正在刷新个人微信与企业微信双端只读快照...");
                await Task.WhenAll(
                    AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: true),
                    AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: true));
                PopulateTaskBGroupsFromActiveReader();
                RefreshUiState();
                WorkbenchPage.Current?.ShowToast("✓ 双端只读快照已刷新");
            }
            finally
            {
                RefreshAllStatusButton.IsEnabled = true;
            }
        }

        // ==================== Tab 2: Quick Downlink & Task A/B Verification ====================

        private void PickQuickDownImage_Click(object sender, RoutedEventArgs e)
        {
            string? path = Win32WindowHelper.PickImageFilePath(AppServices.MainWindowHandle);
            if (string.IsNullOrWhiteSpace(path)) return;
            _quickDownMediaPath = path;
            _quickDownMediaIsAudio = false;
            QuickDownMediaPathBox.Text = $"[图片] {path}";
        }

        private void PickQuickDownAudio_Click(object sender, RoutedEventArgs e)
        {
            string? path = Win32WindowHelper.PickAudioFilePath(AppServices.MainWindowHandle);
            if (string.IsNullOrWhiteSpace(path)) return;
            _quickDownMediaPath = path;
            _quickDownMediaIsAudio = true;
            QuickDownMediaPathBox.Text = $"[语音] {path}";
        }

        private void ClearQuickDownMedia_Click(object sender, RoutedEventArgs e)
        {
            _quickDownMediaPath = string.Empty;
            _quickDownMediaIsAudio = false;
            QuickDownMediaPathBox.Text = string.Empty;
        }

        private async void RunQuickDownButton_Click(object sender, RoutedEventArgs e)
        {
            string target = QuickDownTargetBox.Text.Trim();
            string text = QuickDownTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(target))
            {
                WorkbenchPage.Current?.ShowToast("请先输入目标联系人或群聊名称 / ID", isError: true);
                return;
            }
            if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(_quickDownMediaPath))
            {
                WorkbenchPage.Current?.ShowToast("请填写消息文案或选择一张图片/一段语音", isError: true);
                return;
            }

            bool isWeCom = ((QuickDownPlatformCombo.SelectedItem as ComboBoxItem)?.Tag as string) == "wecom";
            bool isGroup = ((QuickDownTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) == "group";

            RunQuickDownButton.IsEnabled = false;
            QuickDownStatusText.Text = "正在通过统一 OCR 管线模拟下行发送（按 ESC 中止）...";
            try
            {
                var res = await AppServices.ImOutbound.SendAsync(new ImOutboundRequest
                {
                    Platform = isWeCom ? ImPlatform.WeCom : ImPlatform.WeChat,
                    IsGroup = isGroup,
                    TargetId = target,
                    SearchKey = target,
                    DisplayName = target,
                    CorpName = isWeCom ? (AppServices.WeComSync.ActiveReader?.SelfCorpName ?? string.Empty) : string.Empty,
                    Text = text,
                    FilePaths = !_quickDownMediaIsAudio && !string.IsNullOrWhiteSpace(_quickDownMediaPath) ? [_quickDownMediaPath] : [],
                    VoiceAudioPath = _quickDownMediaIsAudio && !string.IsNullOrWhiteSpace(_quickDownMediaPath) ? _quickDownMediaPath : null,
                    AutoSend = true,
                    VerifyWal = true,
                    CallerTag = "TEST-DOWNLINK"
                });

                QuickDownStatusText.Text = res.Success
                    ? $"✓ 发送成功（{res.ElapsedMs} ms）：{res.Message}"
                    : $"✕ 发送失败：{res.Message}";
                WorkbenchPage.Current?.ShowToast(res.Success ? $"✓ {res.Message}" : res.Message, isError: !res.Success);
            }
            catch (Exception ex)
            {
                QuickDownStatusText.Text = $"✕ 异常：{ex.Message}";
                WorkbenchPage.Current?.ShowToast($"模拟下行异常：{ex.Message}", isError: true);
            }
            finally
            {
                RunQuickDownButton.IsEnabled = true;
            }
        }

        private async void RunTaskAButton_Click(object sender, RoutedEventArgs e)
        {
            RunTaskAButton.IsEnabled = false;
            TaskAReportText.Text = "正在解密并核查个人微信 4.x 与企业微信双端群成员原生 ID、分类及好友关联...";
            try
            {
                var report = await ConnectorVerificationService.RunTaskAGroupMemberAuditAsync(forceRefresh: true);
                _lastTaskAMarkdown = report.MarkdownSummary;
                TaskAReportText.Text = report.MarkdownSummary;
                PopulateTaskBGroupsFromActiveReader();
                RefreshUiState();
                WorkbenchPage.Current?.ShowToast("✓ 任务 A 双端群成员核查完成");
            }
            catch (Exception ex)
            {
                TaskAReportText.Text = $"任务 A 执行失败：{ex.Message}";
                WorkbenchPage.Current?.ShowToast($"任务 A 失败：{ex.Message}", isError: true);
            }
            finally
            {
                RunTaskAButton.IsEnabled = true;
            }
        }

        private void CopyTaskAReportButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_lastTaskAMarkdown))
            {
                WorkbenchPage.Current?.ShowToast("请先点击「运行核查」生成报告", isError: true);
                return;
            }
            if (Win32WindowHelper.SetClipboardUnicodeText(_lastTaskAMarkdown))
            {
                WorkbenchPage.Current?.ShowToast("✓ 已复制脱敏任务 A 实测报告（Markdown）");
            }
        }

        private async void ReloadTaskBGroupsButton_Click(object sender, RoutedEventArgs e)
        {
            await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: true);
            PopulateTaskBGroupsFromActiveReader();
            WorkbenchPage.Current?.ShowToast($"✓ 已刷新个人微信群列表（共 {_taskBGroups.Count} 个，其中企微外部群 {_taskBGroups.Count(g => g.IsWeComGroup)} 个）");
        }

        private void PopulateTaskBGroupsFromActiveReader()
        {
            var reader = AppServices.WeChat4Sync.ActiveReader;
            _taskBGroups = reader is null
                ? []
                : reader.Groups
                    .OrderByDescending(g => g.IsWeComGroup)
                    .ThenByDescending(g => g.HasWeComMembers)
                    .ThenByDescending(g => g.LastMessageTime)
                    .ToList();

            TaskBGroupCombo.Items.Clear();
            foreach (var g in _taskBGroups)
            {
                string tag = g.IsWeComGroup ? "[企微外部群 @im.chatroom] " : g.HasWeComMembers ? "[含企微成员] " : "[普通群] ";
                TaskBGroupCombo.Items.Add($"{tag}{g.GroupName} ({g.MemberCount}人) — {g.Username}");
            }
        }

        private void TaskBGroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int idx = TaskBGroupCombo.SelectedIndex;
            if (idx >= 0 && idx < _taskBGroups.Count)
            {
                TaskBTargetInputBox.Text = _taskBGroups[idx].Username;
            }
        }

        private async void RunTaskBProbeButton_Click(object sender, RoutedEventArgs e)
        {
            string target = TaskBTargetInputBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(target))
            {
                WorkbenchPage.Current?.ShowToast("请先选择或填写要测试的个人微信群名 / 群 ID", isError: true);
                return;
            }

            RunTaskBProbeButton.IsEnabled = false;
            TaskBResultText.Text = $"正在对「{target}」执行任务 B 模拟下行定位与发送（随时按 ESC 中止）...";
            try
            {
                var res = await ConnectorVerificationService.RunTaskBWeComGroupSendProbeAsync(
                    groupUsernameOrName: target,
                    testText: TaskBMessageBox.Text,
                    optionalAtMemberName: TaskBAtMemberBox.Text);

                TaskBResultText.Text =
                    $"判定结果：{res.StageDiagnosis}\n" +
                    $"数据库命中：{(res.FoundInDb ? "是" : "否")} | 群 ID：{(string.IsNullOrWhiteSpace(res.GroupUsername) ? "--" : res.GroupUsername)} | 群类型：{(res.IsWeComGroup ? "企微外部群(@im.chatroom)" : res.HasWeComMembers ? "含企微成员群" : "普通微信群")}\n" +
                    $"成员数：{res.MemberCount} | 成员快照完整：{(res.IsFullSnapshot ? "是" : "否")} | WAL 落库确权：{(res.VerifiedWal ? "已确认" : "待人工核对")} | 耗时：{res.ElapsedMs} ms\n" +
                    $"执行明细：{res.DetailMessage}";
                WorkbenchPage.Current?.ShowToast(res.SendSuccess ? "✓ 任务 B 模拟下行已发出" : "任务 B 未能发出，请查看诊断结论", isError: !res.SendSuccess);
            }
            catch (Exception ex)
            {
                TaskBResultText.Text = $"任务 B 执行异常：{ex.Message}";
            }
            finally
            {
                RunTaskBProbeButton.IsEnabled = true;
            }
        }
    }
}
