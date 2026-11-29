using System.Collections.ObjectModel;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;
using Client.Services.ZhimeiConnector;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace Client.Pages
{
    public sealed partial class ConnectorBridgePage : Page
    {
        private readonly ObservableCollection<string> _trafficLogs = [];
        private readonly ObservableCollection<string> _imLogs = [];
        private List<WeComAccountSnapshot> _wecomAccounts = [];
        private List<WeChat4Group> _taskBGroups = [];
        private string _lastTaskAMarkdown = string.Empty;
        private bool _isInitializingUi;
        private bool _hasLoadedConfigIntoFields;

        public ConnectorBridgePage()
        {
            InitializeComponent();
            NavigationCacheMode = NavigationCacheMode.Required;
            TrafficLogListView.ItemsSource = _trafficLogs;
            ImLogListView.ItemsSource = _imLogs;
            Loaded += ConnectorBridgePage_Loaded;
            Unloaded += ConnectorBridgePage_Unloaded;
        }

        private async void ConnectorBridgePage_Loaded(object sender, RoutedEventArgs e)
        {
            AppServices.LocalBridge.StateChanged -= OnBridgeStateChanged;
            AppServices.LocalBridge.TrafficLogged -= OnTrafficLogged;
            AppServices.WeComSync.AccountsUpdated -= OnWeComUpdated;
            AppServices.ZhimeiConnector.StateChanged -= OnImStateChanged;
            AppServices.ZhimeiConnector.LogAdded -= OnImLogAdded;

            AppServices.LocalBridge.StateChanged += OnBridgeStateChanged;
            AppServices.LocalBridge.TrafficLogged += OnTrafficLogged;
            AppServices.WeComSync.AccountsUpdated += OnWeComUpdated;
            AppServices.ZhimeiConnector.StateChanged += OnImStateChanged;
            AppServices.ZhimeiConnector.LogAdded += OnImLogAdded;

            if (!_hasLoadedConfigIntoFields)
            {
                LoadConnectorConfigIntoUi();
                _hasLoadedConfigIntoFields = true;
            }

            LoadExistingImLogs();
            LoadExistingTrafficLogs();
            RefreshUiState();

            if (AppServices.WeComSync.LoadedAccounts.Count == 0)
            {
                await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: false);
                RefreshUiState();
            }
        }

        private void ConnectorBridgePage_Unloaded(object sender, RoutedEventArgs e)
        {
            AppServices.LocalBridge.StateChanged -= OnBridgeStateChanged;
            AppServices.LocalBridge.TrafficLogged -= OnTrafficLogged;
            AppServices.WeComSync.AccountsUpdated -= OnWeComUpdated;
            AppServices.ZhimeiConnector.StateChanged -= OnImStateChanged;
            AppServices.ZhimeiConnector.LogAdded -= OnImLogAdded;
        }

        private void OnBridgeStateChanged() => DispatcherQueue.TryEnqueue(RefreshUiState);
        private void OnWeComUpdated() => DispatcherQueue.TryEnqueue(RefreshUiState);
        private void OnImStateChanged() => DispatcherQueue.TryEnqueue(RefreshUiState);

        private void OnImLogAdded(ConnectorLogEntry entry)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_imLogs.Count == 1 && _imLogs[0].StartsWith("暂无连接器日志", StringComparison.Ordinal))
                {
                    _imLogs.Clear();
                }
                _imLogs.Insert(0, entry.FormattedLine);
                while (_imLogs.Count > 240) _imLogs.RemoveAt(_imLogs.Count - 1);
            });
        }

        private void OnTrafficLogged(LocalConnectorBridgeService.BridgeTrafficEntry entry)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_trafficLogs.Count == 1 && _trafficLogs[0].StartsWith("暂无接口请求", StringComparison.Ordinal))
                {
                    _trafficLogs.Clear();
                }
                _trafficLogs.Insert(0, entry.FormattedLine);
                while (_trafficLogs.Count > 120) _trafficLogs.RemoveAt(_trafficLogs.Count - 1);
            });
        }

        private void LoadExistingImLogs()
        {
            _imLogs.Clear();
            foreach (var item in AppServices.ZhimeiConnector.GetRecentLogs())
            {
                _imLogs.Add(item.FormattedLine);
            }
            if (_imLogs.Count == 0)
            {
                _imLogs.Add("暂无连接器日志。填入账号 licence 保存并点击右上角「运行连接器」即可建立智美 IM WebSocket 直连。");
            }
        }

        private void LoadExistingTrafficLogs()
        {
            _trafficLogs.Clear();
            foreach (var item in AppServices.LocalBridge.GetRecentTraffic())
            {
                _trafficLogs.Add(item.FormattedLine);
            }
            if (_trafficLogs.Count == 0)
            {
                _trafficLogs.Add("暂无接口请求记录。点击上方任意自检按钮或由旧版连接器调用 8989/8990 后，此处将实时显示流量日志。");
            }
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
                    : "机构预置：未检测到 org_preset.json（支持手动覆盖）";
                ConfigPathHintText.Text = $"配置文件：{cfgSvc.ConfigFilePath}";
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

                // Header & Zhimei IM state
                string dotBrushKey = im.State switch
                {
                    ImConnectorState.Running => "SuccessTextBrush",
                    ImConnectorState.AuthBlocked => "DangerTextBrush",
                    ImConnectorState.PausedByEnvironment or ImConnectorState.Reconnecting => "WarningTextBrush",
                    ImConnectorState.CheckingAccount or ImConnectorState.Connecting or ImConnectorState.Authenticating => "BrandPrimaryBrush",
                    _ => "TextMutedBrush"
                };
                ImStatusDot.Fill = (Brush)res[dotBrushKey];
                ImStatusBadgeText.Text = im.StateText;
                ImLatencyBadgeText.Text = im.LastPingRttMs >= 0 ? $"RTT {im.LastPingRttMs}ms" : "RTT --";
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
                        : "尚未绑定（点击右上角「运行连接器」自动采集并校验）");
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
                    ? "当前账号头像：待运行校验时采集（自动读取本地缓存/CDN）"
                    : $"当前账号头像：已就绪（{(avatarUrl.Length > 48 ? avatarUrl[..48] + "..." : avatarUrl)}）";

                ImReadyPillText.Text = im.LastWeChatReady ? "微信已就绪" : "未就绪";
                ImReadyPill.Background = (Brush)res[im.LastWeChatReady ? "SuccessBgBrush" : "AppInputBgBrush"];
                ImReadyPillText.Foreground = (Brush)res[im.LastWeChatReady ? "SuccessTextBrush" : "TextSecondaryBrush"];

                MetricUpCountText.Text = im.UpstreamSentCount.ToString();
                MetricDownOkText.Text = im.DownlinkExecutedCount.ToString();
                MetricDownFailText.Text = im.DownlinkFailedCount.ToString();

                var desk = WindowsSessionGuard.CheckInteractiveStatus();
                DesktopGuardSummaryText.Text = im.IsRunning
                    ? $"运行环境：{im.EnvironmentStatusText}"
                    : $"桌面环境自检：{(desk.IsInteractive ? "正常（可交互）" : desk.Message)}";

                // Legacy 8989/8990 state
                var cfg = AppServices.Settings.Current;
                var bridge = AppServices.LocalBridge;
                BridgeMasterToggle.IsOn = cfg.LocalBridgeEnabled;

                WxEndpointText.Text = $"http://127.0.0.1:{cfg.WeChatBridgePort}/api";
                WxStatusPillText.Text = bridge.IsWeChatListening ? "监听中" : "未启动";
                WxStatusPill.Background = (Brush)res[bridge.IsWeChatListening ? "SuccessBgBrush" : "AppInputBgBrush"];
                WxStatusPillText.Foreground = (Brush)res[bridge.IsWeChatListening ? "SuccessTextBrush" : "TextSecondaryBrush"];

                var wxProcs = WeChat4Paths.FindWeixinProcesses();
                var wxReader = AppServices.WeChat4Sync.ActiveReader;
                string wxId = AppServices.WeChat4Sync.ActiveOwnerWxid;
                string wxNick = wxReader?.SelfContact?.NickName ?? string.Empty;
                WxAccountInfoText.Text = wxProcs.Count > 0
                    ? $"Weixin.exe PID={wxProcs[0].Pid} · 账号：{(string.IsNullOrWhiteSpace(wxNick) ? (string.IsNullOrWhiteSpace(wxId) ? "待首次查询自动加载" : wxId) : $"{wxNick} ({wxId})")}"
                    : "电脑个人微信未运行（启动登录后自动接入）";
                int wecomExtGroups = wxReader?.Groups.Count(g => g.IsWeComGroup) ?? 0;
                WxCountsText.Text = wxReader is not null
                    ? $"好友 {wxReader.Friends.Count} · 群聊 {wxReader.Groups.Count}（企微外部群 {wecomExtGroups}） · 回调 {cfg.WeChatPushUrl}"
                    : $"推送目标：{cfg.WeChatPushUrl}";

                WcEndpointText.Text = $"http://127.0.0.1:{cfg.WeComBridgePort}/api";
                WcStatusPillText.Text = bridge.IsWeComListening ? "监听中" : "未启动";
                WcStatusPill.Background = (Brush)res[bridge.IsWeComListening ? "SuccessBgBrush" : "AppInputBgBrush"];
                WcStatusPillText.Foreground = (Brush)res[bridge.IsWeComListening ? "SuccessTextBrush" : "TextSecondaryBrush"];

                int wcPid = WeComPaths.GetPrimaryWXWorkPid();
                var wcReader = AppServices.WeComSync.ActiveReader;
                WcAccountInfoText.Text = wcReader is not null
                    ? $"WXWork PID={(wcPid > 0 ? wcPid.ToString() : "离线缓存")} · 当前企业：{wcReader.SelfCorpName} ({wcReader.SelfUser?.DisplayName ?? wcReader.AccountId})"
                    : (wcPid > 0 ? $"WXWork PID={wcPid} · 点击刷新加载企业数据" : "企业微信未运行");
                WcCountsText.Text = wcReader is not null
                    ? $"联系人 {wcReader.Users.Count} · 群聊 {wcReader.Groups.Count}（外部群 {wcReader.Groups.Count(g => g.IsExternalGroup)} / 内部群 {wcReader.Groups.Count(g => !g.IsExternalGroup)}）"
                    : $"推送目标：{cfg.WeComPushUrl}";

                _wecomAccounts = AppServices.WeComSync.LoadedAccounts.ToList();
                WeComAccountCombo.Items.Clear();
                int selectedIndex = -1;
                for (int i = 0; i < _wecomAccounts.Count; i++)
                {
                    var a = _wecomAccounts[i];
                    WeComAccountCombo.Items.Add($"{a.CorpName} · {a.SelfUser.DisplayName} ({a.AccountId})");
                    if (a.IsPrimary) selectedIndex = i;
                }
                if (selectedIndex >= 0) WeComAccountCombo.SelectedIndex = selectedIndex;
            }
            finally
            {
                _isInitializingUi = false;
            }
        }

        // ==================== Sub-Tab Switching ====================

        private void SwitchTab(int index)
        {
            DirectImPanel.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
            VerifyPanel.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
            LegacyBridgePanel.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;

            var primary = (Style)Application.Current.Resources["PrimaryVioletButtonStyle"];
            var secondary = (Style)Application.Current.Resources["SecondaryOutlineButtonStyle"];
            TabDirectImBtn.Style = index == 0 ? primary : secondary;
            TabVerifyBtn.Style = index == 1 ? primary : secondary;
            TabLegacyBridgeBtn.Style = index == 2 ? primary : secondary;

            if (index == 1 && _taskBGroups.Count == 0)
            {
                PopulateTaskBGroupsFromActiveReader();
            }
        }

        private void SwitchTabDirectIm_Click(object sender, RoutedEventArgs e) => SwitchTab(0);
        private void SwitchTabVerify_Click(object sender, RoutedEventArgs e) => SwitchTab(1);
        private void SwitchTabLegacyBridge_Click(object sender, RoutedEventArgs e) => SwitchTab(2);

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

        private void ClearImLogsButton_Click(object sender, RoutedEventArgs e)
        {
            AppServices.ZhimeiConnector.ClearLogs();
            LoadExistingImLogs();
        }

        private void MinimizeToTrayButton_Click(object sender, RoutedEventArgs e)
        {
            MainWindow.Instance?.MinimizeToTray();
        }

        // ==================== Tab 2: Task A & B Verification Actions ====================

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
                WorkbenchPage.Current?.ShowToast("请先点击「运行任务 A 核查」生成报告", isError: true);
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

        // ==================== Tab 3: Legacy 8989/8990 Actions ====================

        private void BridgeMasterToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi) return;
            AppServices.LocalBridge.ConfigureEnabled(BridgeMasterToggle.IsOn);
            RefreshUiState();
        }

        private async void RefreshAllStatusButton_Click(object sender, RoutedEventArgs e)
        {
            WorkbenchPage.Current?.ShowToast("正在刷新个人微信与企业微信双端只读快照...");
            await Task.WhenAll(
                AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: true),
                AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: true));
            PopulateTaskBGroupsFromActiveReader();
            RefreshUiState();
            WorkbenchPage.Current?.ShowToast("✓ 双端只读快照已刷新");
        }

        private async void WeComAccountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializingUi) return;
            int idx = WeComAccountCombo.SelectedIndex;
            if (idx < 0 || idx >= _wecomAccounts.Count) return;
            var target = _wecomAccounts[idx];
            if (target.IsPrimary) return;

            var (ok, msg) = await AppServices.WeComSync.SwitchPrimaryAccountAsync(target.AccountId);
            RefreshUiState();
            WorkbenchPage.Current?.ShowToast(ok ? $"✓ 8989 端口已切换至企业「{target.CorpName}」" : msg, isError: !ok);
        }

        private async Task ExecuteSelfTestAsync(bool isWeCom, string label, string path, string? jsonBody = null)
        {
            TestResultHeaderText.Text = $"正在请求 {label}...";
            var (code, body) = await AppServices.LocalBridge.RunLocalSelfTestAsync(isWeCom, path, jsonBody);
            TestResultHeaderText.Text = $"{label} -> HTTP {code} ({DateTime.Now:HH:mm:ss})";
            TestResponseJsonText.Text = body;
            RefreshUiState();
        }

        private async void TestWxHealth_Click(object sender, RoutedEventArgs e) =>
            await ExecuteSelfTestAsync(false, "个微:8990 GET /health", "/health");

        private async void TestWxProfile_Click(object sender, RoutedEventArgs e) =>
            await ExecuteSelfTestAsync(false, "个微:8990 POST /api type=3", "/api", "{\"type\":3}");

        private async void TestWxContacts_Click(object sender, RoutedEventArgs e) =>
            await ExecuteSelfTestAsync(false, "个微:8990 POST /api type=5", "/api", "{\"type\":5,\"pull_type\":1}");

        private async void TestWcHealth_Click(object sender, RoutedEventArgs e) =>
            await ExecuteSelfTestAsync(true, "企微:8989 GET /health", "/health");

        private async void TestWcProfile_Click(object sender, RoutedEventArgs e) =>
            await ExecuteSelfTestAsync(true, "企微:8989 POST /api type=1002", "/api", "{\"type\":1002}");

        private async void TestWcGroups_Click(object sender, RoutedEventArgs e) =>
            await ExecuteSelfTestAsync(true, "企微:8989 POST /api type=2002", "/api", "{\"type\":2002,\"page_num\":1,\"page_size\":20}");

        private void CopyWxEndpoint_Click(object sender, RoutedEventArgs e)
        {
            if (Win32WindowHelper.SetClipboardUnicodeText(WxEndpointText.Text))
                WorkbenchPage.Current?.ShowToast($"已复制：{WxEndpointText.Text}");
        }

        private void CopyWcEndpoint_Click(object sender, RoutedEventArgs e)
        {
            if (Win32WindowHelper.SetClipboardUnicodeText(WcEndpointText.Text))
                WorkbenchPage.Current?.ShowToast($"已复制：{WcEndpointText.Text}");
        }

        private void ClearTrafficLogsButton_Click(object sender, RoutedEventArgs e)
        {
            AppServices.LocalBridge.ClearTrafficLogs();
            LoadExistingTrafficLogs();
        }
    }
}
