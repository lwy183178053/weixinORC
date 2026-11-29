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
        private sealed record SimTargetOption(string ExternalId, string DisplayLabel, bool IsGroup);

        private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

        private readonly ObservableCollection<string> _imLogs = [];
        private readonly List<ConnectorLogEntry> _allImLogEntries = [];
        private readonly ObservableCollection<MockImTrafficItem> _simTraffic = [];
        private readonly List<MockImTrafficItem> _allSimTraffic = [];

        private List<WeComAccountSnapshot> _wecomAccounts = [];
        private List<SimTargetOption> _simUpTargetOptions = [];
        private List<SimTargetOption> _simDownTargetOptions = [];

        private string _simUpMediaPath = string.Empty;
        private string _simDownMediaPath = string.Empty;
        private string _lastPendingDownlinkId = string.Empty;
        private readonly HashSet<string> _simTempMediaFiles = new(StringComparer.OrdinalIgnoreCase);
        private DispatcherTimer? _simRecTimer;
        private string _simRecTarget = string.Empty; // "up" | "down" | ""
        private int _activeTabIndex;
        private bool _isComponentReady;
        private bool _isInitializingUi = true;
        private bool _hasLoadedConfigIntoFields;

        public ConnectorBridgePage()
        {
            InitializeComponent();
            _isComponentReady = true;
            NavigationCacheMode = NavigationCacheMode.Required;
            ImLogListView.ItemsSource = _imLogs;
            SimTrafficListView.ItemsSource = _simTraffic;
            Loaded += ConnectorBridgePage_Loaded;
            Unloaded += ConnectorBridgePage_Unloaded;
        }

        private async void ConnectorBridgePage_Loaded(object sender, RoutedEventArgs e)
        {
            UnsubscribeEvents();
            SubscribeEvents();

            if (!_hasLoadedConfigIntoFields)
            {
                LoadConnectorConfigIntoUi();
                _hasLoadedConfigIntoFields = true;
            }

            LoadExistingImLogs();
            LoadExistingSimTraffic();
            SwitchTab(_activeTabIndex);
            RefreshUiState();
            RefreshSimUiState();
            PopulateSimTargets();

            if (AppServices.WeComSync.LoadedAccounts.Count == 0 || AppServices.WeChat4Sync.ActiveReader is null)
            {
                await Task.WhenAll(
                    AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: false),
                    AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: false));
                RefreshUiState();
                PopulateSimTargets();
            }
        }

        private void ConnectorBridgePage_Unloaded(object sender, RoutedEventArgs e)
        {
            UnsubscribeEvents();
            CancelSimMicRecordingIfActive();
        }

        private void SubscribeEvents()
        {
            AppServices.Settings.ThemeChanged += OnThemeChanged;
            AppServices.WeComSync.AccountsUpdated += OnWeComUpdated;
            AppServices.ZhimeiConnector.StateChanged += OnImStateChanged;
            AppServices.ZhimeiConnector.LogAdded += OnImLogAdded;
            AppServices.MockImServer.StateChanged += OnSimServerStateChanged;
            AppServices.MockImServer.TrafficAdded += OnSimTrafficAdded;
            AppServices.MockImServer.DownlinkReceiptReceived += OnSimDownlinkReceipt;
        }

        private void UnsubscribeEvents()
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.WeComSync.AccountsUpdated -= OnWeComUpdated;
            AppServices.ZhimeiConnector.StateChanged -= OnImStateChanged;
            AppServices.ZhimeiConnector.LogAdded -= OnImLogAdded;
            AppServices.MockImServer.StateChanged -= OnSimServerStateChanged;
            AppServices.MockImServer.TrafficAdded -= OnSimTrafficAdded;
            AppServices.MockImServer.DownlinkReceiptReceived -= OnSimDownlinkReceipt;
        }

        private void OnThemeChanged(bool _) => DispatcherQueue.TryEnqueue(() =>
        {
            UpdateTabVisuals();
            RefreshUiState();
            RefreshSimUiState();
        });

        private void OnWeComUpdated() => DispatcherQueue.TryEnqueue(() =>
        {
            RefreshUiState();
            PopulateSimTargets();
        });

        private void OnImStateChanged() => DispatcherQueue.TryEnqueue(() =>
        {
            RefreshUiState();
            RefreshSimUiState();
        });

        private void OnSimServerStateChanged() => DispatcherQueue.TryEnqueue(() =>
        {
            RefreshUiState();
            RefreshSimUiState();
        });

        private void OnImLogAdded(ConnectorLogEntry entry)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _allImLogEntries.Insert(0, entry);
                while (_allImLogEntries.Count > 300) _allImLogEntries.RemoveAt(_allImLogEntries.Count - 1);
                ApplyImLogFilter();
            });
        }

        private void OnSimTrafficAdded(MockImTrafficItem item)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _allSimTraffic.Insert(0, item);
                while (_allSimTraffic.Count > 240) _allSimTraffic.RemoveAt(_allSimTraffic.Count - 1);
                ApplySimTrafficFilter(autoSelectLatest: true);
            });
        }

        private void OnSimDownlinkReceipt(MockDownlinkReceiptEvent ev)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!string.IsNullOrEmpty(_lastPendingDownlinkId) &&
                    string.Equals(_lastPendingDownlinkId, ev.OriginalMessageId, StringComparison.OrdinalIgnoreCase))
                {
                    SimDownResultText.Text = ev.Success
                        ? $"✓ 收到回执 message_connector_sent（耗时 {ev.ElapsedMs} ms）"
                        : $"✕ 收到失败回执：{ev.ErrorMessage}";
                    SimDownResultText.Foreground = (Brush)Application.Current.Resources[ev.Success ? "SuccessTextBrush" : "DangerTextBrush"];
                    WorkbenchPage.Current?.ShowToast(
                        ev.Success ? $"✓ 模拟下行送达确认（{ev.ElapsedMs} ms）" : $"模拟下行失败：{ev.ErrorMessage}",
                        isError: !ev.Success);
                }
            });
        }

        // =========================================================================
        // Logs & Traffic Filtering
        // =========================================================================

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
                    ? "暂无接口运行日志。填入账号 licence 保存并点击右上角「启动接口」，或切换至「模拟测试系统」进行本地联调。"
                    : $"当前筛选（{filter}）下暂无日志记录。");
            }
        }

        private void ImLogFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isComponentReady && !_isInitializingUi) ApplyImLogFilter();
        }

        private void LoadExistingSimTraffic()
        {
            _allSimTraffic.Clear();
            foreach (var item in AppServices.MockImServer.GetTrafficSnapshot())
            {
                _allSimTraffic.Add(item);
            }
            ApplySimTrafficFilter(autoSelectLatest: true);
        }

        private void ApplySimTrafficFilter(bool autoSelectLatest = false)
        {
            if (!_isComponentReady || SimTrafficListView is null || EmptySimTrafficHint is null ||
                SelectedPacketHeaderText is null || SelectedPacketJsonText is null)
            {
                return;
            }

            string filter = ((SimTrafficFilterCombo?.SelectedItem as ComboBoxItem)?.Tag as string) ?? "ALL";
            bool showHb = SimShowHeartbeatCheck?.IsChecked == true;
            string? prevSelectedId = (SimTrafficListView.SelectedItem as MockImTrafficItem)?.Id;

            _simTraffic.Clear();
            foreach (var item in _allSimTraffic)
            {
                if (!showHb && item.IsHeartbeat) continue;
                if (filter != "ALL" && !string.Equals(item.Direction, filter, StringComparison.OrdinalIgnoreCase)) continue;
                _simTraffic.Add(item);
                if (_simTraffic.Count >= 180) break;
            }

            bool hasAny = _simTraffic.Count > 0;
            EmptySimTrafficHint.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
            SimTrafficListView.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;

            if (!hasAny)
            {
                SelectedPacketHeaderText.Text = "协议 JSON 报文详情（点击左侧任意记录查看）";
                SelectedPacketJsonText.Text = "{}";
                return;
            }

            MockImTrafficItem? target = null;
            if (!autoSelectLatest && !string.IsNullOrEmpty(prevSelectedId))
            {
                target = _simTraffic.FirstOrDefault(x => x.Id == prevSelectedId);
            }
            target ??= _simTraffic[0];
            SimTrafficListView.SelectedItem = target;
            ShowPacketInspector(target);
        }

        private void SimTrafficFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (_isComponentReady && !_isInitializingUi) ApplySimTrafficFilter(autoSelectLatest: false);
        }

        private void SimTrafficListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isComponentReady) return;
            if (SimTrafficListView?.SelectedItem is MockImTrafficItem item)
            {
                ShowPacketInspector(item);
            }
        }

        private void ShowPacketInspector(MockImTrafficItem item)
        {
            SelectedPacketHeaderText.Text = $"[{item.TimeLabel}] {item.DirectionBadge} · {item.FrameType}";
            SelectedPacketJsonText.Text = string.IsNullOrWhiteSpace(item.PrettyJson) ? "{}" : item.PrettyJson;
        }

        // =========================================================================
        // Config <-> UI State Refresh
        // =========================================================================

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
                SimPlatformCombo.SelectedIndex = cfgSvc.EffectivePlatform == "wechat_work" ? 1 : 0;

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

                string dotBrushKey = im.State switch
                {
                    ImConnectorState.Running => im.IsSimulationMode ? "InfoTextBrush" : "SuccessTextBrush",
                    ImConnectorState.AuthBlocked => "DangerTextBrush",
                    ImConnectorState.PausedByEnvironment or ImConnectorState.Reconnecting => "WarningTextBrush",
                    ImConnectorState.CheckingAccount or ImConnectorState.Connecting or ImConnectorState.Authenticating => "BrandPrimaryBrush",
                    _ => "TextMutedBrush"
                };
                string badgeBgKey = im.State switch
                {
                    ImConnectorState.Running => im.IsSimulationMode ? "InfoBgBrush" : "SuccessBgBrush",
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

                if (im.IsRunning)
                {
                    ImRunStopButton.Content = im.IsSimulationMode ? "■ 停止模拟" : "■ 停止接口";
                    ImRunStopButton.Style = (Style)res["DangerOutlineButtonStyle"];
                }
                else
                {
                    ImRunStopButton.Content = "▶ 启动接口";
                    ImRunStopButton.Style = (Style)res["PrimaryVioletButtonStyle"];
                }

                SimActiveNoticeBanner.Visibility = im.IsSimulationMode && im.IsRunning ? Visibility.Visible : Visibility.Collapsed;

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

                string platLabel = im.BoundPlatform == "wechat_work" ? "企业微信" : "个人微信";
                string dispName = !string.IsNullOrWhiteSpace(im.BoundAccountName)
                    ? im.BoundAccountName
                    : (!string.IsNullOrWhiteSpace(im.Config.Local.LastBoundDisplayName)
                        ? $"{im.Config.Local.LastBoundDisplayName}（上次绑定）"
                        : "尚未绑定（点击右上角「启动接口」自动采集校验）");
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

        private void RefreshSimUiState()
        {
            var sim = AppServices.MockImServer;
            var im = AppServices.ZhimeiConnector;
            var res = Application.Current.Resources;

            bool simActive = sim.IsRunning && im.IsSimulationMode && im.IsRunning;
            bool simConnected = simActive && sim.IsClientConnected;

            if (simConnected)
            {
                SimServerDot.Fill = (Brush)res["SuccessTextBrush"];
                SimServerBadge.Background = (Brush)res["SuccessBgBrush"];
                SimServerBadgeText.Foreground = (Brush)res["SuccessTextBrush"];
                SimServerBadgeText.Text = $"已模拟接入 (127.0.0.1:{sim.Port})";
                SimServerEndpointText.Text =
                    $"WS: {sim.WsUrl} · 账号: {(string.IsNullOrWhiteSpace(sim.SyncedProfileName) ? sim.ConnectedAccountId : sim.SyncedProfileName)} · 心跳 {sim.HeartbeatCount} 次 · 文件上传 {sim.UploadedFilesCount} 次";
            }
            else if (sim.IsRunning)
            {
                SimServerDot.Fill = (Brush)res["BrandPrimaryBrush"];
                SimServerBadge.Background = (Brush)res["BrandSoftBgBrush"];
                SimServerBadgeText.Foreground = (Brush)res["BrandPrimaryBrush"];
                SimServerBadgeText.Text = $"建连中 (127.0.0.1:{sim.Port})";
                SimServerEndpointText.Text = $"本地模拟服务端已监听 127.0.0.1:{sim.Port}，正在等待连接器完成握手认证...";
            }
            else
            {
                SimServerDot.Fill = (Brush)res["TextMutedBrush"];
                SimServerBadge.Background = (Brush)res["AppInputBgBrush"];
                SimServerBadgeText.Foreground = (Brush)res["TextSecondaryBrush"];
                SimServerBadgeText.Text = "未启动";
                SimServerEndpointText.Text = "内置本地环回 WebSocket + /files/upload 模拟服务端，无需改动正式 config.json 即可完整验证认证、同步、上行与下行回执。";
            }

            SimStartStopButton.Content = sim.IsRunning ? "■ 停止模拟接入" : "▶ 启动模拟接入";
            SimStartStopButton.Style = (Style)res[sim.IsRunning ? "DangerOutlineButtonStyle" : "PrimaryVioletButtonStyle"];
            SimPlatformCombo.IsEnabled = !sim.IsRunning;

            SimStatContactsText.Text = sim.SyncedContactsCount.ToString();
            SimStatGroupsText.Text = sim.SyncedGroupsCount.ToString();
            SimStatUpMsgText.Text = sim.UpstreamMessageCount.ToString();
            SimStatDownOkText.Text = sim.DownlinkAckOkCount.ToString();
            SimStatDownFailText.Text = sim.DownlinkAckFailCount.ToString();

            SimCmdProfileBtn.IsEnabled = simConnected;
            SimCmdGroupsBtn.IsEnabled = simConnected;
            SimCmdContactsBtn.IsEnabled = simConnected;
            SimCmdGroupInfoBtn.IsEnabled = simConnected;
            SimCmdMembersBtn.IsEnabled = simConnected;
            SendSimUpButton.IsEnabled = simConnected;
            SendSimDownButton.IsEnabled = simConnected;

            UpdateSimPlatformCapabilityHints();
        }

        private void UpdateSimPlatformCapabilityHints()
        {
            if (!_isComponentReady || SimCapabilityHintText is null) return;
            bool isWeCom = SelectedSimPlatform == "wechat_work";
            if (isWeCom)
            {
                SimCapabilityHintText.Text =
                    "企微能力对齐：支持 文字 / 图片 / 文件 / 群@ / 多企业自动切换与 WAL 确权（企微 PC 无原生语音条，音频自动按文件附件发送）；真实收发消息自动上行并过滤下行回流。";
                if (SimDownAudioItem is not null) SimDownAudioItem.Content = "语音 (audio · 企微按文件发)";
            }
            else
            {
                bool vCableReady = AppServices.VirtualAudio.HasVirtualCableInstalled(AppServices.AutoReplyAgent.Config.VirtualAudioDeviceName);
                string vcLabel = vCableReady ? "虚拟声卡已就绪→原生绿色语音条" : "未装虚拟声卡→自动降级音频文件";
                SimCapabilityHintText.Text =
                    $"个微能力对齐：支持 文字 / 图片 / 原生绿色语音条（{vcLabel}）/ 文件 / 群@ 与 WAL 确权；真实收发消息自动上行并过滤下行回流。";
                if (SimDownAudioItem is not null) SimDownAudioItem.Content = vCableReady ? "语音 (audio · 原生语音条)" : "语音 (audio · 文件降级)";
            }
        }

        // =========================================================================
        // 2-Tab Navigation
        // =========================================================================

        private void SwitchTab(int index)
        {
            _activeTabIndex = index == 1 ? 1 : 0;
            StartupPanel.Visibility = _activeTabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            TestSystemPanel.Visibility = _activeTabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            UpdateTabVisuals();
            if (_activeTabIndex == 1)
            {
                PopulateSimTargets();
                RefreshSimUiState();
            }
        }

        private void UpdateTabVisuals()
        {
            var activeFg = (Brush)Application.Current.Resources["BrandPrimaryBrush"];
            var inactiveFg = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            var transparent = new SolidColorBrush(Colors.Transparent);

            SetTabStyle(TabStartupIcon, TabStartupText, TabStartupLine, _activeTabIndex == 0, activeFg, inactiveFg, transparent);
            SetTabStyle(TabTestSystemIcon, TabTestSystemText, TabTestSystemLine, _activeTabIndex == 1, activeFg, inactiveFg, transparent);
        }

        private static void SetTabStyle(FontIcon icon, TextBlock text, Border line, bool active, Brush activeFg, Brush inactiveFg, Brush transparent)
        {
            icon.Foreground = active ? activeFg : inactiveFg;
            text.Foreground = active ? activeFg : inactiveFg;
            text.FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            line.Background = active ? activeFg : transparent;
        }

        private void SwitchTabStartup_Click(object sender, RoutedEventArgs e) => SwitchTab(0);
        private void SwitchTabTestSystem_Click(object sender, RoutedEventArgs e) => SwitchTab(1);
        private void OpenApiDocsButton_Click(object sender, RoutedEventArgs e) => WorkbenchPage.Current?.SwitchSection("apidocs");

        // =========================================================================
        // Tab 1: Production Interface Startup & Config Actions
        // =========================================================================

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
            WorkbenchPage.Current?.ShowToast($"✓ 已保存接口配置至 config.json（licence={ConnectorConfigService.MaskSecret(local.ConnectorKey)}）");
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
                AppServices.MockImServer.Stop();
            }
            else
            {
                SaveConnectorConfig_Click(sender, e);
                AppServices.ZhimeiConnector.Start();
            }
            RefreshUiState();
            RefreshSimUiState();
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
                WorkbenchPage.Current?.ShowToast($"✓ 已复制 {_imLogs.Count} 条接口日志");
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
            PopulateSimTargets();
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
                RefreshUiState();
                PopulateSimTargets();
                WorkbenchPage.Current?.ShowToast("✓ 双端只读快照已刷新");
            }
            finally
            {
                RefreshAllStatusButton.IsEnabled = true;
            }
        }

        // =========================================================================
        // Tab 2: Simulation Test System (Start/Stop, Commands, Upstream, Downlink)
        // =========================================================================

        private string SelectedSimPlatform =>
            ((SimPlatformCombo?.SelectedItem as ComboBoxItem)?.Tag as string) == "wechat_work" ? "wechat_work" : "wechat";

        private void SimPlatformCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitializingUi)
            {
                PopulateSimTargets();
                UpdateSimPlatformCapabilityHints();
            }
        }

        private void SimStartStopButton_Click(object sender, RoutedEventArgs e)
        {
            if (AppServices.MockImServer.IsRunning)
            {
                AppServices.ZhimeiConnector.Stop("user_stopped_simulation");
                AppServices.MockImServer.Stop();
                WorkbenchPage.Current?.ShowToast("已停止本地模拟测试系统");
            }
            else
            {
                if (!AppServices.MockImServer.Start(out string err))
                {
                    WorkbenchPage.Current?.ShowToast(err, isError: true);
                    return;
                }
                string plat = SelectedSimPlatform;
                AppServices.ZhimeiConnector.StartSimulated(
                    AppServices.MockImServer.WsUrl,
                    AppServices.MockImServer.HttpBaseUrl,
                    plat);
                WorkbenchPage.Current?.ShowToast($"✓ 已启动本地模拟接入（{(plat == "wechat_work" ? "企业微信" : "个人微信")}），等待自动握手与初始同步...");
            }
            RefreshUiState();
            RefreshSimUiState();
        }

        private async void SimCmdProfile_Click(object sender, RoutedEventArgs e)
        {
            var (ok, msg) = await AppServices.MockImServer.PushSystemCommandAsync("sync_account_profile");
            WorkbenchPage.Current?.ShowToast(msg, isError: !ok);
        }

        private async void SimCmdGroups_Click(object sender, RoutedEventArgs e)
        {
            var (ok, msg) = await AppServices.MockImServer.PushSystemCommandAsync("sync_group_list");
            WorkbenchPage.Current?.ShowToast(msg, isError: !ok);
        }

        private async void SimCmdContacts_Click(object sender, RoutedEventArgs e)
        {
            var (ok, msg) = await AppServices.MockImServer.PushSystemCommandAsync("sync_contacts");
            WorkbenchPage.Current?.ShowToast(msg, isError: !ok);
        }

        private string ResolveSelectedSimGroupId()
        {
            if (((SimDownTargetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) == "group" &&
                !string.IsNullOrWhiteSpace(SimDownTargetIdBox.Text))
            {
                return SimDownTargetIdBox.Text.Trim();
            }
            if (((SimUpTargetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) == "group" &&
                !string.IsNullOrWhiteSpace(SimUpTargetIdBox.Text))
            {
                return SimUpTargetIdBox.Text.Trim();
            }
            return BuildTargetOptions(SelectedSimPlatform, isGroup: true).FirstOrDefault()?.ExternalId ?? string.Empty;
        }

        private async void SimCmdGroupInfo_Click(object sender, RoutedEventArgs e)
        {
            string groupId = ResolveSelectedSimGroupId();
            if (string.IsNullOrWhiteSpace(groupId))
            {
                WorkbenchPage.Current?.ShowToast("请先在下方选择一个群聊或输入群 ID（如 xxx@chatroom / R:xxx）", isError: true);
                return;
            }
            var (ok, msg) = await AppServices.MockImServer.PushSystemCommandAsync("get_group_info", groupId);
            WorkbenchPage.Current?.ShowToast(msg, isError: !ok);
        }

        private async void SimCmdMembers_Click(object sender, RoutedEventArgs e)
        {
            string groupId = ResolveSelectedSimGroupId();
            if (string.IsNullOrWhiteSpace(groupId))
            {
                WorkbenchPage.Current?.ShowToast("请先在下方选择一个群聊或输入群 ID（如 xxx@chatroom / R:xxx）", isError: true);
                return;
            }

            var (ok, msg) = await AppServices.MockImServer.PushSystemCommandAsync("sync_group_members", groupId);
            WorkbenchPage.Current?.ShowToast(msg, isError: !ok);
        }

        private async void ReloadSimTargets_Click(object sender, RoutedEventArgs e)
        {
            await Task.WhenAll(
                AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: true),
                AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: true));
            PopulateSimTargets();
            WorkbenchPage.Current?.ShowToast("✓ 已刷新测试目标列表");
        }

        private void PopulateSimTargets()
        {
            if (SimUpTargetCombo is null || SimDownTargetCombo is null) return;
            string plat = SelectedSimPlatform;
            bool upIsGroup = ((SimUpTargetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) == "group";
            bool downIsGroup = ((SimDownTargetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) == "group";

            _isInitializingUi = true;
            try
            {
                _simUpTargetOptions = BuildTargetOptions(plat, upIsGroup);
                FillTargetCombo(SimUpTargetCombo, _simUpTargetOptions);

                _simDownTargetOptions = BuildTargetOptions(plat, downIsGroup);
                FillTargetCombo(SimDownTargetCombo, _simDownTargetOptions);
            }
            finally
            {
                _isInitializingUi = false;
            }
        }

        private static List<SimTargetOption> BuildTargetOptions(string platform, bool isGroup)
        {
            var list = new List<SimTargetOption>();
            if (platform == "wechat_work")
            {
                var r = AppServices.WeComSync.ActiveReader;
                if (r is not null)
                {
                    if (isGroup)
                    {
                        foreach (var g in r.Groups.OrderByDescending(x => x.LastMessageTime).Take(120))
                        {
                            string tag = g.IsExternalGroup ? "[外部群] " : "[内部群] ";
                            list.Add(new SimTargetOption(g.ConversationId, $"{tag}{g.DisplayName} ({g.Members.Count}人)", true));
                        }
                    }
                    else
                    {
                        foreach (var u in r.Users.Take(150))
                        {
                            string tag = u.IsExternal ? "[外部] " : "[内部] ";
                            list.Add(new SimTargetOption(u.UserId, $"{tag}{u.DisplayName} ({u.UserId})", false));
                        }
                    }
                }
            }
            else
            {
                var r = AppServices.WeChat4Sync.ActiveReader;
                if (r is not null)
                {
                    if (isGroup)
                    {
                        foreach (var g in r.Groups
                            .OrderByDescending(x => x.IsWeComGroup)
                            .ThenByDescending(x => x.LastMessageTime)
                            .Take(120))
                        {
                            string tag = g.IsWeComGroup ? "[企微外部群] " : g.HasWeComMembers ? "[含企微成员] " : "[微信群] ";
                            list.Add(new SimTargetOption(g.Username, $"{tag}{g.GroupName} ({g.MemberCount}人)", true));
                        }
                    }
                    else
                    {
                        foreach (var f in r.Friends.Take(150))
                        {
                            string tag = f.IsWeComContact ? "[企微好友] " : "";
                            list.Add(new SimTargetOption(f.Username, $"{tag}{f.DisplayName} ({f.Username})", false));
                        }
                    }
                }
            }
            return list;
        }

        private static void FillTargetCombo(ComboBox combo, List<SimTargetOption> options)
        {
            combo.Items.Clear();
            foreach (var opt in options)
            {
                combo.Items.Add(opt.DisplayLabel);
            }
        }

        private void SimUpTargetTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SimUpAtBox is null || SimUpAtCol is null) return;
            bool isGroup = ((SimUpTargetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) == "group";
            SimUpAtBox.Visibility = isGroup ? Visibility.Visible : Visibility.Collapsed;
            SimUpAtCol.Width = isGroup ? new GridLength(145) : new GridLength(0);
            if (!_isInitializingUi) PopulateSimTargets();
        }

        private void SimUpTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializingUi) return;
            int idx = SimUpTargetCombo.SelectedIndex;
            if (idx >= 0 && idx < _simUpTargetOptions.Count)
            {
                SimUpTargetIdBox.Text = _simUpTargetOptions[idx].ExternalId;
            }
        }

        private void SimUpContentTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SimUpTextBox is null || SimUpMediaRow is null) return;
            string ct = ((SimUpContentTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "text";
            bool isText = ct == "text";
            SimUpTextBox.Visibility = isText ? Visibility.Visible : Visibility.Collapsed;
            SimUpMediaRow.Visibility = isText ? Visibility.Collapsed : Visibility.Visible;
            UpdateSimMediaActionButtons(ct, SimUpQuickGenBtn, SimUpMicRecBtn);
        }

        private void PickSimUpFile_Click(object sender, RoutedEventArgs e)
        {
            string ct = ((SimUpContentTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "file";
            string? path = ct switch
            {
                "image" => Win32WindowHelper.PickImageFilePath(AppServices.MainWindowHandle),
                "audio" => Win32WindowHelper.PickAudioFilePath(AppServices.MainWindowHandle),
                _ => Win32WindowHelper.PickAnyFilePath(AppServices.MainWindowHandle)
            };
            if (string.IsNullOrWhiteSpace(path)) return;
            SetSimMediaPath(isDownlink: false, path, isTempGenerated: false);
        }

        private void ClearSimUpFile_Click(object sender, RoutedEventArgs e) =>
            SetSimMediaPath(isDownlink: false, string.Empty, isTempGenerated: false);

        private void SimUpQuickGen_Click(object sender, RoutedEventArgs e)
        {
            string ct = ((SimUpContentTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "text";
            GenerateQuickSimMedia(isDownlink: false, ct);
        }

        private async void SimUpMicRec_Click(object sender, RoutedEventArgs e) =>
            await ToggleSimMicRecordingAsync(isDownlink: false);

        private async void SendSimUpButton_Click(object sender, RoutedEventArgs e)
        {
            string targetId = SimUpTargetIdBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(targetId))
            {
                targetId = ((SimUpTargetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) == "group"
                    ? "sim_group_demo@chatroom"
                    : "sim_customer_demo";
                SimUpTargetIdBox.Text = targetId;
            }

            string targetType = ((SimUpTargetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "person";
            string senderType = ((SimUpSenderTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "customer";
            string contentType = ((SimUpContentTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "text";
            var atList = targetType == "group" ? ParseAtListInput(SimUpAtBox?.Text) : null;

            SendSimUpButton.IsEnabled = false;
            SimUpResultText.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            SimUpResultText.Text = "正在封装上行协议帧并发送至模拟 IM 服务端...";
            try
            {
                var (ok, msg) = await AppServices.ZhimeiConnector.SendSimulatedUpstreamMessageAsync(
                    externalId: targetId,
                    targetType: targetType,
                    contentType: contentType,
                    textContent: SimUpTextBox.Text,
                    localFilePath: contentType == "text" ? null : _simUpMediaPath,
                    senderType: senderType,
                    atList: atList);

                SimUpResultText.Foreground = (Brush)Application.Current.Resources[ok ? "SuccessTextBrush" : "DangerTextBrush"];
                SimUpResultText.Text = ok ? $"✓ {msg}" : $"✕ {msg}";
                WorkbenchPage.Current?.ShowToast(ok ? $"✓ {msg}" : msg, isError: !ok);
            }
            catch (Exception ex)
            {
                SimUpResultText.Foreground = (Brush)Application.Current.Resources["DangerTextBrush"];
                SimUpResultText.Text = $"✕ 上行测试异常：{ex.Message}";
                WorkbenchPage.Current?.ShowToast($"上行测试异常：{ex.Message}", isError: true);
            }
            finally
            {
                RefreshSimUiState();
            }
        }

        private void SimDownTargetTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SimDownAtBox is null || SimDownAtCol is null) return;
            bool isGroup = ((SimDownTargetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) == "group";
            SimDownAtBox.Visibility = isGroup ? Visibility.Visible : Visibility.Collapsed;
            SimDownAtCol.Width = isGroup ? new GridLength(165) : new GridLength(0);
            if (!_isInitializingUi) PopulateSimTargets();
        }

        private void SimDownTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializingUi) return;
            int idx = SimDownTargetCombo.SelectedIndex;
            if (idx >= 0 && idx < _simDownTargetOptions.Count)
            {
                SimDownTargetIdBox.Text = _simDownTargetOptions[idx].ExternalId;
            }
        }

        private void SimDownContentTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SimDownTextBox is null || SimDownMediaRow is null) return;
            string ct = ((SimDownContentTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "text";
            bool isText = ct == "text";
            SimDownTextBox.Visibility = isText ? Visibility.Visible : Visibility.Collapsed;
            SimDownMediaRow.Visibility = isText ? Visibility.Collapsed : Visibility.Visible;
            UpdateSimMediaActionButtons(ct, SimDownQuickGenBtn, SimDownMicRecBtn);
        }

        private void PickSimDownFile_Click(object sender, RoutedEventArgs e)
        {
            string ct = ((SimDownContentTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "file";
            string? path = ct switch
            {
                "image" => Win32WindowHelper.PickImageFilePath(AppServices.MainWindowHandle),
                "audio" => Win32WindowHelper.PickAudioFilePath(AppServices.MainWindowHandle),
                _ => Win32WindowHelper.PickAnyFilePath(AppServices.MainWindowHandle)
            };
            if (string.IsNullOrWhiteSpace(path)) return;
            SetSimMediaPath(isDownlink: true, path, isTempGenerated: false);
        }

        private void ClearSimDownFile_Click(object sender, RoutedEventArgs e) =>
            SetSimMediaPath(isDownlink: true, string.Empty, isTempGenerated: false);

        private void SimDownQuickGen_Click(object sender, RoutedEventArgs e)
        {
            string ct = ((SimDownContentTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "text";
            GenerateQuickSimMedia(isDownlink: true, ct);
        }

        private async void SimDownMicRec_Click(object sender, RoutedEventArgs e) =>
            await ToggleSimMicRecordingAsync(isDownlink: true);

        private static void UpdateSimMediaActionButtons(string contentType, Button? quickGenBtn, Button? micRecBtn)
        {
            if (quickGenBtn is not null)
            {
                if (contentType == "image")
                {
                    quickGenBtn.Content = "🖼 生成测试图";
                    quickGenBtn.Visibility = Visibility.Visible;
                }
                else if (contentType == "audio")
                {
                    quickGenBtn.Content = "♪ 生成测试音 (2.2s)";
                    quickGenBtn.Visibility = Visibility.Visible;
                }
                else
                {
                    quickGenBtn.Visibility = Visibility.Collapsed;
                }
            }
            if (micRecBtn is not null)
            {
                micRecBtn.Visibility = contentType == "audio" ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void SetSimMediaPath(bool isDownlink, string path, bool isTempGenerated)
        {
            string prev = isDownlink ? _simDownMediaPath : _simUpMediaPath;
            if (!string.IsNullOrWhiteSpace(prev) &&
                !string.Equals(prev, path, StringComparison.OrdinalIgnoreCase) &&
                _simTempMediaFiles.Remove(prev))
            {
                try { File.Delete(prev); } catch { }
            }

            if (isTempGenerated && !string.IsNullOrWhiteSpace(path))
            {
                _simTempMediaFiles.Add(path);
            }

            if (isDownlink)
            {
                _simDownMediaPath = path;
                SimDownMediaPathBox.Text = path;
            }
            else
            {
                _simUpMediaPath = path;
                SimUpMediaPathBox.Text = path;
            }
        }

        private void GenerateQuickSimMedia(bool isDownlink, string contentType)
        {
            try
            {
                if (contentType == "image")
                {
                    string png = LocalMockImServerService.CreateSyntheticTestPngFile();
                    SetSimMediaPath(isDownlink, png, isTempGenerated: true);
                    WorkbenchPage.Current?.ShowToast("✓ 已生成本地测试图片（PNG）");
                }
                else if (contentType == "audio")
                {
                    string wav = LocalMockImServerService.CreateSyntheticTestWavFile();
                    SetSimMediaPath(isDownlink, wav, isTempGenerated: true);
                    WorkbenchPage.Current?.ShowToast("✓ 已生成 2.2 秒测试音频（24kHz WAV）");
                }
            }
            catch (Exception ex)
            {
                WorkbenchPage.Current?.ShowToast($"生成测试媒体失败：{ex.Message}", isError: true);
            }
        }

        private async Task ToggleSimMicRecordingAsync(bool isDownlink)
        {
            string targetTag = isDownlink ? "down" : "up";
            Button activeBtn = isDownlink ? SimDownMicRecBtn : SimUpMicRecBtn;
            Button otherBtn = isDownlink ? SimUpMicRecBtn : SimDownMicRecBtn;

            if (AppServices.VirtualAudio.IsRecordingMic)
            {
                bool stoppingSame = string.Equals(_simRecTarget, targetTag, StringComparison.Ordinal);
                _simRecTimer?.Stop();
                _simRecTimer = null;
                string prevTag = _simRecTarget;
                _simRecTarget = string.Empty;

                SimUpMicRecBtn.Content = "🎙 现场录音";
                SimDownMicRecBtn.Content = "🎙 现场录音";
                SimUpMicRecBtn.IsEnabled = true;
                SimDownMicRecBtn.IsEnabled = true;

                var (ok, wavPath, durSec, err) = await AppServices.VirtualAudio.StopMicRecordingToTempWavAsync();
                if (ok && !string.IsNullOrWhiteSpace(wavPath))
                {
                    SetSimMediaPath(prevTag == "down", wavPath, isTempGenerated: true);
                    WorkbenchPage.Current?.ShowToast($"✓ 已录制 {durSec:F1} 秒语音 WAV，点击发送即可完整测试");
                }
                else if (!string.IsNullOrWhiteSpace(err))
                {
                    WorkbenchPage.Current?.ShowToast(err, isError: true);
                }

                if (stoppingSame) return;
            }

            var (started, startErr) = AppServices.VirtualAudio.StartMicRecording();
            if (!started)
            {
                WorkbenchPage.Current?.ShowToast(startErr, isError: true);
                return;
            }

            _simRecTarget = targetTag;
            otherBtn.IsEnabled = false;
            activeBtn.Content = "⏹ 停止录音 (00:00)";

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            timer.Tick += async (_, _) =>
            {
                if (!AppServices.VirtualAudio.IsRecordingMic)
                {
                    timer.Stop();
                    return;
                }
                var elapsed = AppServices.VirtualAudio.CurrentRecordingDuration;
                float lvl = AppServices.VirtualAudio.CurrentMicLevel;
                string vu = lvl >= 0.45f ? "音量饱满" : lvl >= 0.08f ? "收音正常" : "请说话";
                activeBtn.Content = $"⏹ 停止 ({elapsed:mm\\:ss} · {vu})";
                if (elapsed.TotalSeconds >= 55)
                {
                    await ToggleSimMicRecordingAsync(isDownlink);
                }
            };
            _simRecTimer = timer;
            timer.Start();
        }

        private void CancelSimMicRecordingIfActive()
        {
            _simRecTimer?.Stop();
            _simRecTimer = null;
            if (!string.IsNullOrEmpty(_simRecTarget) && AppServices.VirtualAudio.IsRecordingMic)
            {
                AppServices.VirtualAudio.CancelMicRecording();
            }
            _simRecTarget = string.Empty;
            if (SimUpMicRecBtn is not null) { SimUpMicRecBtn.Content = "🎙 现场录音"; SimUpMicRecBtn.IsEnabled = true; }
            if (SimDownMicRecBtn is not null) { SimDownMicRecBtn.Content = "🎙 现场录音"; SimDownMicRecBtn.IsEnabled = true; }
        }

        private static List<string> ParseAtListInput(string? raw)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return list;
            foreach (string part in raw.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries))
            {
                string s = part.Trim();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
            }
            return list;
        }

        private async void SendSimDownButton_Click(object sender, RoutedEventArgs e)
        {
            string targetId = SimDownTargetIdBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(targetId))
            {
                WorkbenchPage.Current?.ShowToast("请先选择或填写下行目标联系人 / 群聊 ID 或名称", isError: true);
                return;
            }

            string targetType = ((SimDownTargetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "person";
            string contentType = ((SimDownContentTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "text";
            var atList = targetType == "group" ? ParseAtListInput(SimDownAtBox.Text) : [];

            SendSimDownButton.IsEnabled = false;
            SimDownResultText.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            SimDownResultText.Text = "模拟服务端正在通过 WS 下发任务（按 ESC 可中止 OCR 发送）...";
            try
            {
                var (ok, origId, msg) = await AppServices.MockImServer.PushDownlinkMessageAsync(
                    externalId: targetId,
                    targetType: targetType,
                    contentType: contentType,
                    textContent: SimDownTextBox.Text,
                    localMediaFilePath: contentType == "text" ? null : _simDownMediaPath,
                    atList: atList);

                if (ok)
                {
                    _lastPendingDownlinkId = origId;
                    SimDownResultText.Foreground = (Brush)Application.Current.Resources["BrandPrimaryBrush"];
                    SimDownResultText.Text = $"⏳ 已下发 {origId}，等待连接器执行 OCR 发送并回执...";
                    WorkbenchPage.Current?.ShowToast($"已下发下行测试任务 {origId}");
                }
                else
                {
                    SimDownResultText.Foreground = (Brush)Application.Current.Resources["DangerTextBrush"];
                    SimDownResultText.Text = $"✕ {msg}";
                    WorkbenchPage.Current?.ShowToast(msg, isError: true);
                }
            }
            catch (Exception ex)
            {
                SimDownResultText.Foreground = (Brush)Application.Current.Resources["DangerTextBrush"];
                SimDownResultText.Text = $"✕ 下发异常：{ex.Message}";
                WorkbenchPage.Current?.ShowToast($"模拟下发异常：{ex.Message}", isError: true);
            }
            finally
            {
                RefreshSimUiState();
            }
        }

        private void CopySelectedPacketJson_Click(object sender, RoutedEventArgs e)
        {
            string json = SelectedPacketJsonText.Text;
            if (string.IsNullOrWhiteSpace(json) || json == "{}")
            {
                WorkbenchPage.Current?.ShowToast("当前没有可复制的协议报文", isError: true);
                return;
            }
            if (Win32WindowHelper.SetClipboardUnicodeText(json))
            {
                WorkbenchPage.Current?.ShowToast("✓ 已复制选中协议报文 JSON");
            }
        }

        private void ClearSimTraffic_Click(object sender, RoutedEventArgs e)
        {
            AppServices.MockImServer.ClearTraffic();
            _allSimTraffic.Clear();
            ApplySimTrafficFilter(autoSelectLatest: false);
        }
    }
}
