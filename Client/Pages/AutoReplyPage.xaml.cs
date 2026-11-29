using System.Collections.ObjectModel;
using System.Diagnostics;
using Client.Dialogs;
using Client.Models;
using Client.Services;
using Client.Services.WeComDb;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Client.Pages
{
    public sealed partial class AutoReplyPage : Page
    {
        private readonly ObservableCollection<ManagedAutoReplyGroupRow> _managedGroups = [];
        private readonly List<ManagedAutoReplyGroupRow> _allManagedGroups = [];
        private readonly List<GroupDto> _activeWeChatGroups = [];
        private readonly List<(WeComAccountSnapshot Account, WeComGroup Group)> _activeWeComGroups = [];
        private readonly ObservableCollection<AutoReplyExampleItem> _examples = [];
        private readonly ObservableCollection<AutoReplyExecutionRecord> _records = [];
        private readonly ObservableCollection<CompactLogRow> _diagLogs = [];

        private string _activeSubTab = "groups";
        private string? _editingExampleId;
        private bool _isInitializingUi = true;
        private bool _isUpdatingManagedToggles;
        private bool _isTesting;

        public AutoReplyPage()
        {
            InitializeComponent();
            NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
            ManagedGroupsListView.ItemsSource = _managedGroups;
            ExamplesListView.ItemsSource = _examples;
            RecordsListView.ItemsSource = _records;
            DiagLogsListView.ItemsSource = _diagLogs;
            Loaded += AutoReplyPage_Loaded;
            Unloaded += AutoReplyPage_Unloaded;
        }

        private async void AutoReplyPage_Loaded(object sender, RoutedEventArgs e)
        {
            AppServices.GroupAutoReply.EnsureInitialized();

            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.WeChat4Sync.AccountsUpdated -= OnAccountsUpdated;
            AppServices.WeComSync.AccountsUpdated -= OnAccountsUpdated;
            AppServices.WeComSync.ImportedSelectionChanged -= OnAccountsUpdated;
            AppServices.GroupAutoReply.StateChanged -= OnAutoReplyStateChanged;
            AppServices.GroupAutoReply.ExecutionRecorded -= OnExecutionRecorded;
            AppServices.GroupAutoReply.GroupAutoReplyToggled -= OnWeChatGroupAutoReplyToggled;
            AppServices.GroupAutoReply.WeComGroupAutoReplyToggled -= OnWeComGroupAutoReplyToggled;
            AppServices.Backend.DirectAi.SettingsChanged -= OnAiConfigChanged;
            AppServices.AutoReplyAgent.ConfigChanged -= OnAiConfigChanged;
            AppServices.Logs.LogAdded -= OnLogAdded;
            AppServices.Logs.LogsCleared -= OnLogsCleared;

            AppServices.Settings.ThemeChanged += OnThemeChanged;
            AppServices.WeChat4Sync.AccountsUpdated += OnAccountsUpdated;
            AppServices.WeComSync.AccountsUpdated += OnAccountsUpdated;
            AppServices.WeComSync.ImportedSelectionChanged += OnAccountsUpdated;
            AppServices.GroupAutoReply.StateChanged += OnAutoReplyStateChanged;
            AppServices.GroupAutoReply.ExecutionRecorded += OnExecutionRecorded;
            AppServices.GroupAutoReply.GroupAutoReplyToggled += OnWeChatGroupAutoReplyToggled;
            AppServices.GroupAutoReply.WeComGroupAutoReplyToggled += OnWeComGroupAutoReplyToggled;
            AppServices.Backend.DirectAi.SettingsChanged += OnAiConfigChanged;
            AppServices.AutoReplyAgent.ConfigChanged += OnAiConfigChanged;
            AppServices.Logs.LogAdded += OnLogAdded;
            AppServices.Logs.LogsCleared += OnLogsCleared;

            LoadConfigIntoUi();
            ReloadRecords();
            ReloadDiagLogs();
            SelectSubTab(_activeSubTab);
            await RefreshManagedGroupsAsync();
            UpdateHeaderAndCapabilityPills();
        }

        private void AutoReplyPage_Unloaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.WeChat4Sync.AccountsUpdated -= OnAccountsUpdated;
            AppServices.WeComSync.AccountsUpdated -= OnAccountsUpdated;
            AppServices.WeComSync.ImportedSelectionChanged -= OnAccountsUpdated;
            AppServices.GroupAutoReply.StateChanged -= OnAutoReplyStateChanged;
            AppServices.GroupAutoReply.ExecutionRecorded -= OnExecutionRecorded;
            AppServices.GroupAutoReply.GroupAutoReplyToggled -= OnWeChatGroupAutoReplyToggled;
            AppServices.GroupAutoReply.WeComGroupAutoReplyToggled -= OnWeComGroupAutoReplyToggled;
            AppServices.Backend.DirectAi.SettingsChanged -= OnAiConfigChanged;
            AppServices.AutoReplyAgent.ConfigChanged -= OnAiConfigChanged;
            AppServices.Logs.LogAdded -= OnLogAdded;
            AppServices.Logs.LogsCleared -= OnLogsCleared;
        }

        private void OnAccountsUpdated()
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                await RefreshManagedGroupsAsync();
                UpdateHeaderAndCapabilityPills();
            });
        }

        private void OnThemeChanged(bool _)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                foreach (var r in _allManagedGroups) r.NotifyVisualsChanged();
                UpdateSubTabVisuals();
                UpdateHeaderAndCapabilityPills();
                ReloadDiagLogs();
            });
        }

        private void OnAutoReplyStateChanged() =>
            DispatcherQueue.TryEnqueue(UpdateHeaderAndCapabilityPills);

        private void OnAiConfigChanged() =>
            DispatcherQueue.TryEnqueue(UpdateHeaderAndCapabilityPills);

        private void OnExecutionRecorded(AutoReplyExecutionRecord record)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _records.Insert(0, record);
                while (_records.Count > 100) _records.RemoveAt(_records.Count - 1);
                UpdateRecordsEmptyState();
                UpdateHeaderAndCapabilityPills();
            });
        }

        private void OnWeChatGroupAutoReplyToggled(long groupId, bool enabled)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                var found = _activeWeChatGroups.FirstOrDefault(g => g.Id == groupId);
                if (found is not null) found.AutoReplyEnabled = enabled;
                var row = _allManagedGroups.FirstOrDefault(r => !r.IsWeCom && r.WeChatGroupId == groupId);
                if (row is not null)
                {
                    _isUpdatingManagedToggles = true;
                    try { row.IsEnabled = enabled; }
                    finally { _isUpdatingManagedToggles = false; }
                }
                UpdateManagedGroupsSummary();
                UpdateHeaderAndCapabilityPills();
            });
        }

        private void OnWeComGroupAutoReplyToggled(string key, bool enabled)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                var row = _allManagedGroups.FirstOrDefault(r => r.IsWeCom && string.Equals(r.UniqueKey, "wecom:" + key, StringComparison.OrdinalIgnoreCase));
                if (row is not null)
                {
                    _isUpdatingManagedToggles = true;
                    try { row.IsEnabled = enabled; }
                    finally { _isUpdatingManagedToggles = false; }
                }
                UpdateManagedGroupsSummary();
                UpdateHeaderAndCapabilityPills();
            });
        }

        // =========================================================================
        // Config <-> UI Binding
        // =========================================================================

        private void LoadConfigIntoUi()
        {
            _isInitializingUi = true;
            try
            {
                var cfg = AppServices.GroupAutoReply.Config;
                GlobalEnabledToggle.IsOn = cfg.GlobalEnabled;
                ExtraTriggerNamesBox.Text = cfg.ExtraTriggerNames;
                BlockedKeywordsBox.Text = cfg.BlockedKeywords;
                CooldownSecondsBox.Text = cfg.CooldownSecondsPerGroup.ToString();
                MaxMessageAgeBox.Text = cfg.MaxMessageAgeSeconds.ToString();
                MaxReplyCharsBox.Text = cfg.MaxReplyChars.ToString();
                IgnoreAtAllCheck.IsChecked = cfg.IgnoreAtAll;
                PrefixMentionSenderCheck.IsChecked = cfg.PrefixMentionSender;
                CustomPromptBox.Text = cfg.CustomSystemPrompt;
                FallbackReplyBox.Text = cfg.FallbackReply;
                AutoSendAfterPasteCheck.IsChecked = cfg.AutoSendAfterPaste;
                PreOpenGroupWhileGeneratingCheck.IsChecked = cfg.PreOpenGroupWhileGenerating;
                ShowClickOverlayCheck.IsChecked = cfg.ShowClickOverlay;
                VerifyGroupTitleCheck.IsChecked = cfg.VerifyGroupTitleBeforePaste;
                RestoreClipboardCheck.IsChecked = cfg.RestoreClipboardAfterSend;
                SlowStableModeCheck.IsChecked = cfg.SlowStableMode;

                _examples.Clear();
                foreach (var ex in cfg.Examples) _examples.Add(ex);
                UpdateExamplesHeader();

                // Load Agent Multimodal Provider Config
                var ag = AppServices.AutoReplyAgent.Config;
                SelectComboByTag(AgentReplyModeCombo, ag.ReplyMode);
                VoiceAlsoSendTextCheck.IsChecked = ag.VoiceReplyAlsoSendText;

                ImageGenEnabledToggle.IsOn = ag.ImageGenEnabled;
                ImageGenUseMainApiCheck.IsChecked = ag.ImageGenUseMainApi;
                ImageGenBaseUrlBox.Text = ag.ImageGenBaseUrl;
                ImageGenApiKeyBox.Password = ag.ImageGenApiKey;
                ImageGenModelBox.Text = ag.ImageGenModel;
                SelectComboByTag(ImageGenSizeCombo, ag.ImageGenSize);

                TtsEnabledToggle.IsOn = ag.TtsEnabled;
                SelectComboByTag(TtsProviderModeCombo, ag.TtsProviderMode);
                TtsUseMainApiCheck.IsChecked = ag.TtsUseMainApi;
                TtsBaseUrlBox.Text = ag.TtsBaseUrl;
                TtsApiKeyBox.Password = ag.TtsApiKey;
                TtsModelBox.Text = ag.TtsModel;
                TtsVoiceBox.Text = ag.TtsVoice;
                TtsSpeedBox.Text = ag.TtsSpeed.ToString("0.0#");
                PreferNativeWeChatVoiceCheck.IsChecked = ag.PreferNativeWeChatVoiceBubble;

                PopulateWindowsVoices(ag.WindowsTtsVoiceName);
                PopulateAudioDevices(ag.VirtualAudioDeviceName);
                UpdateMediaFieldsVisibility();
            }
            finally
            {
                _isInitializingUi = false;
            }
        }

        private void PopulateWindowsVoices(string selectedName)
        {
            WindowsVoiceCombo.Items.Clear();
            WindowsVoiceCombo.Items.Add(new ComboBoxItem { Content = "自动选择中文系统语音", Tag = string.Empty });
            foreach (string v in AutoReplyAgentService.ListWindowsTtsVoiceNames())
            {
                WindowsVoiceCombo.Items.Add(new ComboBoxItem { Content = v, Tag = v });
            }
            SelectComboByTag(WindowsVoiceCombo, selectedName ?? string.Empty);
        }

        private void PopulateAudioDevices(string selectedDeviceName)
        {
            VirtualAudioDeviceCombo.Items.Clear();
            VirtualAudioDeviceCombo.Items.Add(new ComboBoxItem { Content = "自动检测虚拟声卡（推荐 VB-CABLE Input）", Tag = string.Empty });
            foreach (var d in AppServices.VirtualAudio.ListPlaybackDevices())
            {
                VirtualAudioDeviceCombo.Items.Add(new ComboBoxItem { Content = d.DisplayLabel, Tag = d.Name });
            }
            SelectComboByTag(VirtualAudioDeviceCombo, selectedDeviceName ?? string.Empty);
        }

        private void UpdateMediaFieldsVisibility()
        {
            ImageGenFieldsPanel.Opacity = ImageGenEnabledToggle.IsOn ? 1.0 : 0.55;
            ImageGenCustomApiRow.Visibility = ImageGenUseMainApiCheck.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;

            TtsFieldsPanel.Opacity = TtsEnabledToggle.IsOn ? 1.0 : 0.55;
            string ttsMode = ((TtsProviderModeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "windows_local";
            bool isApiMode = ttsMode == "openai_api";
            OpenAiTtsPanel.Visibility = isApiMode ? Visibility.Visible : Visibility.Collapsed;
            WindowsVoiceCombo.IsEnabled = !isApiMode;
            TtsCustomApiRow.Visibility = TtsUseMainApiCheck.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        }

        private AgentProviderConfigData ReadAgentConfigFromUi()
        {
            string replyMode = ((AgentReplyModeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "auto";
            string imgSize = ((ImageGenSizeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "1024x1024";
            string ttsMode = ((TtsProviderModeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "windows_local";
            string winVoice = ((WindowsVoiceCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? string.Empty;
            string vDev = ((VirtualAudioDeviceCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? string.Empty;
            double speed = double.TryParse(TtsSpeedBox.Text.Trim(), out double sp) ? Math.Clamp(sp, 0.5, 2.0) : 1.0;

            return new AgentProviderConfigData
            {
                ReplyMode = replyMode,
                VoiceReplyAlsoSendText = VoiceAlsoSendTextCheck.IsChecked == true,
                ImageGenEnabled = ImageGenEnabledToggle.IsOn,
                ImageGenUseMainApi = ImageGenUseMainApiCheck.IsChecked == true,
                ImageGenBaseUrl = ImageGenBaseUrlBox.Text.Trim(),
                ImageGenApiKey = ImageGenApiKeyBox.Password.Trim(),
                ImageGenModel = ImageGenModelBox.Text.Trim(),
                ImageGenSize = imgSize,
                TtsEnabled = TtsEnabledToggle.IsOn,
                TtsProviderMode = ttsMode,
                TtsUseMainApi = TtsUseMainApiCheck.IsChecked == true,
                TtsBaseUrl = TtsBaseUrlBox.Text.Trim(),
                TtsApiKey = TtsApiKeyBox.Password.Trim(),
                TtsModel = TtsModelBox.Text.Trim(),
                TtsVoice = TtsVoiceBox.Text.Trim(),
                WindowsTtsVoiceName = winVoice,
                TtsSpeed = speed,
                PreferNativeWeChatVoiceBubble = PreferNativeWeChatVoiceCheck.IsChecked == true,
                AutoSwitchDefaultMicOnVoiceSend = AppServices.AutoReplyAgent.Config.AutoSwitchDefaultMicOnVoiceSend,
                VirtualAudioDeviceName = vDev
            };
        }

        // =========================================================================
        // Header Status & Capability Pills
        // =========================================================================

        private void UpdateHeaderAndCapabilityPills()
        {
            var svc = AppServices.GroupAutoReply;
            var (wxCnt, wwCnt, totalCnt) = svc.GetEnabledGroupCounts();
            bool globalOn = svc.Config.GlobalEnabled;

            if (svc.IsExecuting || svc.PendingQueueCount > 0)
            {
                StatusDot.Fill = (Brush)Application.Current.Resources["BrandPrimaryBrush"];
                StatusBadge.Background = (Brush)Application.Current.Resources["BrandSoftBgBrush"];
                StatusBadgeText.Foreground = (Brush)Application.Current.Resources["BrandPrimaryBrush"];
                StatusBadgeText.Text = svc.LiveStatusText;
            }
            else if (globalOn && totalCnt > 0)
            {
                StatusDot.Fill = (Brush)Application.Current.Resources["SuccessTextBrush"];
                StatusBadge.Background = (Brush)Application.Current.Resources["SuccessBgBrush"];
                StatusBadgeText.Foreground = (Brush)Application.Current.Resources["SuccessTextBrush"];
                StatusBadgeText.Text = $"监听中 · 个微 {wxCnt} 群 / 企微 {wwCnt} 群";
            }
            else if (globalOn)
            {
                StatusDot.Fill = (Brush)Application.Current.Resources["WarningTextBrush"];
                StatusBadge.Background = (Brush)Application.Current.Resources["WarningBgBrush"];
                StatusBadgeText.Foreground = (Brush)Application.Current.Resources["WarningTextBrush"];
                StatusBadgeText.Text = "已开启 · 尚未托管群聊";
            }
            else
            {
                StatusDot.Fill = (Brush)Application.Current.Resources["TextMutedBrush"];
                StatusBadge.Background = (Brush)Application.Current.Resources["AppInputBgBrush"];
                StatusBadgeText.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
                StatusBadgeText.Text = "全局已暂停";
            }

            var okBrush = (Brush)Application.Current.Resources["SuccessTextBrush"];
            var warnBrush = (Brush)Application.Current.Resources["WarningTextBrush"];
            var mutedBrush = (Brush)Application.Current.Resources["TextMutedBrush"];

            var mainAi = AppServices.Backend.DirectAi;
            bool llmReady = mainAi.IsConfigured;
            CapLlmDot.Fill = llmReady ? okBrush : warnBrush;
            CapLlmText.Text = llmReady ? $"对话：{mainAi.Current.Model}" : "对话模型：未配置";
            MainLlmSummaryText.Text = llmReady
                ? $"当前对话主模型：{mainAi.Current.Model}（{mainAi.Current.BaseUrl}）"
                : "尚未配置主对话大模型，请先点击右侧「配置主对话模型」。";

            var agent = AppServices.AutoReplyAgent;
            CapImgDot.Fill = agent.IsImageGenReady ? okBrush : (agent.Config.ImageGenEnabled ? warnBrush : mutedBrush);
            CapImgText.Text = agent.IsImageGenReady
                ? $"生图：{agent.Config.ImageGenModel}"
                : (agent.Config.ImageGenEnabled ? "生图：配置不全" : "生图：未启用");

            CapTtsDot.Fill = agent.IsTtsReady ? okBrush : (agent.Config.TtsEnabled ? warnBrush : mutedBrush);
            CapTtsText.Text = agent.IsTtsReady
                ? (agent.Config.TtsProviderMode == "windows_local" ? "语音：本地离线" : $"语音：{agent.Config.TtsModel}")
                : (agent.Config.TtsEnabled ? "语音：配置不全" : "语音：未启用");

            var vDev = AppServices.VirtualAudio.ResolveTargetDevice(agent.Config.VirtualAudioDeviceName);
            CapVCardDot.Fill = vDev is not null ? okBrush : mutedBrush;
            CapVCardText.Text = vDev is not null ? "虚拟声卡：原生语音就绪" : "虚拟声卡：文件兜底";
        }

        // =========================================================================
        // Tab Switching
        // =========================================================================

        private void SubTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tag) SelectSubTab(tag);
        }

        private void JumpToAgentTab_Click(object sender, RoutedEventArgs e) => SelectSubTab("agent");

        private async void OpenMainLlmSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (WorkbenchPage.Current is not null)
            {
                await WorkbenchPage.Current.OpenSettingsDialogAsync("ai");
                UpdateHeaderAndCapabilityPills();
            }
        }

        private void SelectSubTab(string tag)
        {
            _activeSubTab = tag;
            GroupsTabView.Visibility = tag == "groups" ? Visibility.Visible : Visibility.Collapsed;
            AgentTabView.Visibility = tag == "agent" ? Visibility.Visible : Visibility.Collapsed;
            ExamplesTabView.Visibility = tag == "examples" ? Visibility.Visible : Visibility.Collapsed;
            RulesTabView.Visibility = tag == "rules" ? Visibility.Visible : Visibility.Collapsed;
            LogsTabView.Visibility = tag == "logs" ? Visibility.Visible : Visibility.Collapsed;
            UpdateSubTabVisuals();
        }

        private void UpdateSubTabVisuals()
        {
            var activeFg = (Brush)Application.Current.Resources["BrandPrimaryBrush"];
            var inactiveFg = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            var transparent = new SolidColorBrush(Colors.Transparent);

            SetTabStyle(TabGroupsIcon, TabGroupsText, TabGroupsLine, _activeSubTab == "groups", activeFg, inactiveFg, transparent);
            SetTabStyle(TabAgentIcon, TabAgentText, TabAgentLine, _activeSubTab == "agent", activeFg, inactiveFg, transparent);
            SetTabStyle(TabExamplesIcon, TabExamplesText, TabExamplesLine, _activeSubTab == "examples", activeFg, inactiveFg, transparent);
            SetTabStyle(TabRulesIcon, TabRulesText, TabRulesLine, _activeSubTab == "rules", activeFg, inactiveFg, transparent);
            SetTabStyle(TabLogsIcon, TabLogsText, TabLogsLine, _activeSubTab == "logs", activeFg, inactiveFg, transparent);
        }

        private static void SetTabStyle(FontIcon icon, TextBlock text, Border line, bool active, Brush activeFg, Brush inactiveFg, Brush transparent)
        {
            icon.Foreground = active ? activeFg : inactiveFg;
            text.Foreground = active ? activeFg : inactiveFg;
            text.FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            line.Background = active ? activeFg : transparent;
        }

        // =========================================================================
        // TAB 1: Unified Dual-Platform Managed Groups + Test Bench
        // =========================================================================

        private async Task RefreshManagedGroupsAsync()
        {
            try
            {
                var allWx = await AppServices.Backend.ListAllGroupsAsync();
                AppServices.GroupAutoReply.SyncGroupsSnapshot(allWx);
                string activeWxid = AppServices.WeChat4Sync.ActiveOwnerWxid;
                _activeWeChatGroups.Clear();
                foreach (var g in allWx.Where(g =>
                    string.IsNullOrWhiteSpace(activeWxid) ||
                    string.IsNullOrWhiteSpace(g.OwnerWxid) ||
                    string.Equals(g.OwnerWxid, activeWxid, StringComparison.OrdinalIgnoreCase)))
                {
                    _activeWeChatGroups.Add(g);
                }

                // Ensure WeCom accounts snapshot is loaded if available
                if (AppServices.WeComSync.LoadedAccounts.Count == 0)
                {
                    try { await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: false); }
                    catch { }
                }

                _activeWeComGroups.Clear();
                var importedWeComKeys = AppServices.WeComSync.GetImportedGroupKeys();
                foreach (var acc in AppServices.WeComSync.LoadedAccounts)
                {
                    foreach (var wg in acc.Reader.Groups)
                    {
                        string key = WeComSyncService.MakeGroupKey(acc.AccountId, wg.ConversationId);
                        bool imported = importedWeComKeys.Count == 0 || importedWeComKeys.Contains(key) ||
                                        AppServices.GroupAutoReply.IsWeComGroupEnabled(acc.AccountId, wg.ConversationId);
                        if (imported)
                        {
                            _activeWeComGroups.Add((acc, wg));
                        }
                    }
                }

                _allManagedGroups.Clear();
                foreach (var g in _activeWeChatGroups.OrderByDescending(x => x.AutoReplyEnabled).ThenBy(x => x.DisplayName))
                {
                    _allManagedGroups.Add(new ManagedAutoReplyGroupRow
                    {
                        Platform = "wechat",
                        UniqueKey = $"wechat:{g.Id}",
                        WeChatGroupId = g.Id,
                        WeChatGroup = g,
                        GroupName = g.DisplayName,
                        MemberCount = g.MemberCount,
                        IsEnabled = g.AutoReplyEnabled
                    });
                }

                foreach (var (acc, wg) in _activeWeComGroups)
                {
                    string key = WeComSyncService.MakeGroupKey(acc.AccountId, wg.ConversationId);
                    bool on = AppServices.GroupAutoReply.IsWeComGroupEnabled(acc.AccountId, wg.ConversationId);
                    _allManagedGroups.Add(new ManagedAutoReplyGroupRow
                    {
                        Platform = "wecom",
                        UniqueKey = $"wecom:{key}",
                        WeComAccountId = acc.AccountId,
                        WeComConversationId = wg.ConversationId,
                        CorpName = !string.IsNullOrWhiteSpace(wg.OwnerCorpName) ? wg.OwnerCorpName : acc.CorpName,
                        GroupName = wg.DisplayName,
                        MemberCount = wg.Members.Count,
                        IsEnabled = on
                    });
                }

                ApplyManagedGroupFilter();
                RebuildTestGroupCombo();
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("REPLY", $"刷新双端托管群聊列表失败：{ex.Message}");
            }
        }

        private void ApplyManagedGroupFilter()
        {
            string filter = ((GroupPlatformFilterCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "all";
            string q = GroupSearchBox.Text.Trim();

            IEnumerable<ManagedAutoReplyGroupRow> query = _allManagedGroups;
            if (filter == "wechat") query = query.Where(r => !r.IsWeCom);
            else if (filter == "wecom") query = query.Where(r => r.IsWeCom);
            else if (filter == "enabled") query = query.Where(r => r.IsEnabled);

            if (!string.IsNullOrWhiteSpace(q))
            {
                query = query.Where(r =>
                    r.GroupName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.CorpName.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            _isUpdatingManagedToggles = true;
            try
            {
                _managedGroups.Clear();
                foreach (var row in query.OrderByDescending(r => r.IsEnabled).ThenBy(r => r.IsWeCom).ThenBy(r => r.GroupName))
                {
                    _managedGroups.Add(row);
                }
            }
            finally
            {
                _isUpdatingManagedToggles = false;
            }

            ManagedGroupsListView.Visibility = _managedGroups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyManagedGroupsHint.Visibility = _managedGroups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateManagedGroupsSummary();
        }

        private void UpdateManagedGroupsSummary()
        {
            int enabled = _allManagedGroups.Count(r => r.IsEnabled);
            ManagedGroupsCountText.Text = $"已开启 {enabled} / {_allManagedGroups.Count}";
        }

        private void GroupFilter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitializingUi) ApplyManagedGroupFilter();
        }

        private void GroupSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isInitializingUi) ApplyManagedGroupFilter();
        }

        private async void RefreshManagedGroupsButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshManagedGroupsAsync();
            UpdateHeaderAndCapabilityPills();
            ShowBanner("✓ 已刷新双端群聊列表", isError: false);
        }

        private async void ManagedGroupRowToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingManagedToggles || _isInitializingUi) return;
            if (sender is not ToggleSwitch sw || sw.Tag is not string uKey) return;

            var row = _allManagedGroups.FirstOrDefault(r => string.Equals(r.UniqueKey, uKey, StringComparison.OrdinalIgnoreCase));
            if (row is null) return;

            bool target = sw.IsOn;
            row.IsEnabled = target;

            if (row.IsWeCom)
            {
                AppServices.GroupAutoReply.SetWeComGroupAutoReply(row.WeComAccountId, row.WeComConversationId, row.GroupName, target);
                UpdateManagedGroupsSummary();
                UpdateHeaderAndCapabilityPills();
                ShowBanner(target ? $"✓ 已开启企微群「{row.GroupName}」自动回复" : $"已关闭企微群「{row.GroupName}」自动回复", isError: false);
            }
            else if (row.WeChatGroup is not null)
            {
                var res = await AppServices.Backend.SetGroupAutoReplyAsync(row.WeChatGroupId, target);
                if (res.IsSuccess && res.Data is not null)
                {
                    row.WeChatGroup.AutoReplyEnabled = target;
                    AppServices.GroupAutoReply.NotifyGroupAutoReplyChanged(res.Data);
                    UpdateManagedGroupsSummary();
                    UpdateHeaderAndCapabilityPills();
                    ShowBanner(target ? $"✓ 已开启微信群「{row.GroupName}」自动回复" : $"已关闭微信群「{row.GroupName}」自动回复", isError: false);
                }
                else
                {
                    _isUpdatingManagedToggles = true;
                    try
                    {
                        row.IsEnabled = !target;
                        sw.IsOn = !target;
                    }
                    finally { _isUpdatingManagedToggles = false; }
                    ShowBanner($"更新失败：{res.ErrorMessage}", isError: true);
                }
            }
        }

        private void RebuildTestGroupCombo()
        {
            string? prevTag = (TestGroupCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            TestGroupCombo.Items.Clear();

            foreach (var row in _allManagedGroups.OrderByDescending(r => r.IsEnabled).ThenBy(r => r.IsWeCom).ThenBy(r => r.GroupName))
            {
                string prefix = row.IsWeCom ? $"[企微·{row.CorpName}] " : "[个微] ";
                string suffix = row.IsEnabled ? " (已托管)" : string.Empty;
                TestGroupCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{prefix}{row.GroupName}{suffix}",
                    Tag = row.UniqueKey
                });
            }

            if (TestGroupCombo.Items.Count > 0)
            {
                int idx = 0;
                if (!string.IsNullOrEmpty(prevTag))
                {
                    for (int i = 0; i < TestGroupCombo.Items.Count; i++)
                    {
                        if (((TestGroupCombo.Items[i] as ComboBoxItem)?.Tag as string) == prevTag)
                        {
                            idx = i;
                            break;
                        }
                    }
                }
                TestGroupCombo.SelectedIndex = idx;
            }
        }

        private async void RunTestButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isTesting) return;
            if ((TestGroupCombo.SelectedItem as ComboBoxItem)?.Tag is not string uKey)
            {
                ShowBanner("请先选择一个测试群聊（个人微信或企业微信）。", isError: true);
                return;
            }

            string question = TestQuestionBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(question)) question = "您好，请问工作时间是几点？";
            bool sendNow = TestSendImmediatelyCheck.IsChecked == true;

            _isTesting = true;
            RunTestButton.IsEnabled = false;
            RunTestButton.Content = "执行中...";
            try
            {
                AutoReplyExecutionRecord rec;
                var row = _allManagedGroups.FirstOrDefault(r => r.UniqueKey == uKey);
                if (row is null)
                {
                    ShowBanner("所选测试群聊不存在，请刷新列表后重试。", isError: true);
                    return;
                }

                if (row.IsWeCom)
                {
                    var match = _activeWeComGroups.FirstOrDefault(x =>
                        string.Equals(x.Account.AccountId, row.WeComAccountId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(x.Group.ConversationId, row.WeComConversationId, StringComparison.OrdinalIgnoreCase));
                    if (match.Group is null)
                    {
                        ShowBanner("未找到该企微群快照，请先同步企业微信。", isError: true);
                        return;
                    }
                    rec = await AppServices.GroupAutoReply.RunManualWeComTestAsync(match.Account, match.Group, question, sendNow);
                }
                else
                {
                    if (row.WeChatGroup is null)
                    {
                        ShowBanner("未找到该微信群信息。", isError: true);
                        return;
                    }
                    rec = await AppServices.GroupAutoReply.RunManualTestAsync(row.WeChatGroup, question, sendNow);
                }

                ShowBanner(rec.IsSuccess
                    ? $"✓ {rec.StatusLabel}（{rec.MediaSummary}，{rec.ElapsedMs} ms）：{rec.Detail}"
                    : $"{rec.StatusLabel}：{rec.Detail}", isError: !rec.IsSuccess);
            }
            catch (Exception ex)
            {
                ShowBanner($"测试执行异常：{ex.Message}", isError: true);
            }
            finally
            {
                _isTesting = false;
                RunTestButton.IsEnabled = true;
                RunTestButton.Content = "开始测试";
                UpdateHeaderAndCapabilityPills();
            }
        }

        // =========================================================================
        // TAB 2: Agent Persona, ImageGen API, TTS API & Virtual Audio Cable
        // =========================================================================

        private void MediaProviderUi_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi) return;
            UpdateMediaFieldsVisibility();
        }

        private void TtsProviderModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializingUi) return;
            UpdateMediaFieldsVisibility();
        }

        private void SaveAgentCoreButton_Click(object sender, RoutedEventArgs e)
        {
            var cfg = AppServices.GroupAutoReply.Config;
            cfg.CustomSystemPrompt = CustomPromptBox.Text.Trim();
            cfg.FallbackReply = FallbackReplyBox.Text.Trim();
            AppServices.GroupAutoReply.SaveConfig();

            AppServices.AutoReplyAgent.SaveConfig(ReadAgentConfigFromUi());
            FlashSavedHint(AgentPersonaSavedHint);
            UpdateHeaderAndCapabilityPills();
            ShowBanner("✓ Agent 人设与决策模式已保存。", isError: false);
        }

        private void SaveImageGenButton_Click(object sender, RoutedEventArgs e)
        {
            AppServices.AutoReplyAgent.SaveConfig(ReadAgentConfigFromUi());
            UpdateHeaderAndCapabilityPills();
            ShowBanner("✓ 图片生成 API 配置已加密保存。", isError: false);
        }

        private async void TestImageGenButton_Click(object sender, RoutedEventArgs e)
        {
            AppServices.AutoReplyAgent.SaveConfig(ReadAgentConfigFromUi());
            UpdateHeaderAndCapabilityPills();

            TestImageGenButton.IsEnabled = false;
            TestImageGenButton.Content = "生成中...";
            ImageGenStatusText.Visibility = Visibility.Visible;
            ImageGenStatusText.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            ImageGenStatusText.Text = "正在调用生图 API 生成测试样图...";

            try
            {
                var (ok, path, detail) = await AppServices.AutoReplyAgent.GenerateImageAsync(
                    "一张简洁清新的绿色植物桌面插画，极简扁平风格，无文字");
                ImageGenStatusText.Foreground = (Brush)Application.Current.Resources[ok ? "SuccessTextBrush" : "DangerTextBrush"];
                ImageGenStatusText.Text = ok ? $"✓ {detail}（样图：{path}）" : $"✕ {detail}";
                ShowBanner(ok ? $"✓ {detail}" : $"生图测试失败：{detail}", isError: !ok);
            }
            finally
            {
                TestImageGenButton.IsEnabled = true;
                TestImageGenButton.Content = "测试生图";
            }
        }

        private void RefreshAudioDevicesButton_Click(object sender, RoutedEventArgs e)
        {
            string cur = ((VirtualAudioDeviceCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? string.Empty;
            PopulateAudioDevices(cur);
            UpdateHeaderAndCapabilityPills();
            ShowBanner($"已刷新音频播放设备（共 {AppServices.VirtualAudio.ListPlaybackDevices().Count} 个）", isError: false);
        }

        private void SaveTtsButton_Click(object sender, RoutedEventArgs e)
        {
            AppServices.AutoReplyAgent.SaveConfig(ReadAgentConfigFromUi());
            UpdateHeaderAndCapabilityPills();
            ShowBanner("✓ 语音合成与虚拟声卡配置已保存。", isError: false);
        }

        private async void TestTtsButton_Click(object sender, RoutedEventArgs e)
        {
            var savedCfg = ReadAgentConfigFromUi();
            AppServices.AutoReplyAgent.SaveConfig(savedCfg);
            UpdateHeaderAndCapabilityPills();

            TestTtsButton.IsEnabled = false;
            TestTtsButton.Content = "合成中...";
            TtsStatusText.Visibility = Visibility.Visible;
            TtsStatusText.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            TtsStatusText.Text = "正在合成测试语音...";

            try
            {
                var (ok, audioPath, detail) = await AppServices.AutoReplyAgent.SynthesizeVoiceAsync(
                    "您好，智美自动回复语音测试正常，感谢您的咨询。");
                if (!ok)
                {
                    TtsStatusText.Foreground = (Brush)Application.Current.Resources["DangerTextBrush"];
                    TtsStatusText.Text = $"✕ {detail}";
                    ShowBanner($"语音合成测试失败：{detail}", isError: true);
                    return;
                }

                // If a playback/virtual device is available, also test streaming to it
                var targetDev = AppServices.VirtualAudio.ResolveTargetDevice(savedCfg.VirtualAudioDeviceName);
                if (targetDev is not null)
                {
                    TtsStatusText.Text = $"✓ {detail}，正在向「{targetDev.Name}」测试灌流...";
                    var (prepOk, chunks, prepErr) = await AppServices.VirtualAudio.PrepareAudioChunksForWeChatAsync(audioPath);
                    if (prepOk && chunks.Count > 0)
                    {
                        var (playOk, playErr) = await AppServices.VirtualAudio.StreamChunkToDeviceAsync(targetDev.DeviceId, chunks[0]);
                        TtsStatusText.Foreground = (Brush)Application.Current.Resources[playOk ? "SuccessTextBrush" : "WarningTextBrush"];
                        TtsStatusText.Text = playOk
                            ? $"✓ {detail}；已成功向「{targetDev.Name}」灌流 {chunks[0].DurationSeconds:F1} 秒（微信原生语音就绪）"
                            : $"✓ {detail}；但灌流至「{targetDev.Name}」失败：{playErr}";
                    }
                    else
                    {
                        TtsStatusText.Foreground = (Brush)Application.Current.Resources["WarningTextBrush"];
                        TtsStatusText.Text = $"✓ {detail}；音频预处理失败：{prepErr}";
                    }
                }
                else
                {
                    TtsStatusText.Foreground = (Brush)Application.Current.Resources["SuccessTextBrush"];
                    TtsStatusText.Text = $"✓ {detail}（当前未检测到虚拟声卡，自动回复将以音频文件发送；安装免费 VB-CABLE 后即可发出原生绿色语音条）";
                }
                ShowBanner($"✓ {detail}", isError: false);
            }
            finally
            {
                TestTtsButton.IsEnabled = true;
                TestTtsButton.Content = "测试合成与发声";
            }
        }

        // =========================================================================
        // TAB 3: Q&A Examples CRUD
        // =========================================================================

        private void UpdateExamplesHeader()
        {
            int enabled = _examples.Count(x => x.Enabled);
            ExamplesCountText.Text = $"共 {_examples.Count} 条 · {enabled} 条启用";
            ExamplesListView.Visibility = _examples.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyExamplesHint.Visibility = _examples.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void NewExampleButton_Click(object sender, RoutedEventArgs e)
        {
            _editingExampleId = null;
            ExampleEditorTitleText.Text = "新增问答示例";
            EditorCategoryBox.Text = string.Empty;
            EditorMatchModeCombo.SelectedIndex = 0;
            EditorQuestionBox.Text = string.Empty;
            EditorAnswerBox.Text = string.Empty;
            ExampleEditorCard.Visibility = Visibility.Visible;
            EditorQuestionBox.Focus(FocusState.Programmatic);
        }

        private void EditExampleButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string id) return;
            var item = _examples.FirstOrDefault(x => x.Id == id);
            if (item is null) return;

            _editingExampleId = item.Id;
            ExampleEditorTitleText.Text = "编辑问答示例";
            EditorCategoryBox.Text = item.Category;
            EditorMatchModeCombo.SelectedIndex = item.DirectMatch ? 1 : 0;
            EditorQuestionBox.Text = item.QuestionPattern;
            EditorAnswerBox.Text = item.AnswerExample;
            ExampleEditorCard.Visibility = Visibility.Visible;
            EditorQuestionBox.Focus(FocusState.Programmatic);
        }

        private void CancelEditExampleButton_Click(object sender, RoutedEventArgs e)
        {
            _editingExampleId = null;
            ExampleEditorCard.Visibility = Visibility.Collapsed;
        }

        private void SaveExampleButton_Click(object sender, RoutedEventArgs e)
        {
            string question = EditorQuestionBox.Text.Trim();
            string answer = EditorAnswerBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(question) || string.IsNullOrWhiteSpace(answer))
            {
                ShowBanner("请完整填写典型问题和标准回答示例。", isError: true);
                return;
            }

            string category = EditorCategoryBox.Text.Trim();
            bool direct = ((EditorMatchModeCombo.SelectedItem as ComboBoxItem)?.Tag as string) == "direct";

            if (!string.IsNullOrEmpty(_editingExampleId))
            {
                var existing = _examples.FirstOrDefault(x => x.Id == _editingExampleId);
                if (existing is not null)
                {
                    existing.Category = category;
                    existing.QuestionPattern = question;
                    existing.AnswerExample = answer;
                    existing.DirectMatch = direct;
                }
            }
            else
            {
                _examples.Insert(0, new AutoReplyExampleItem
                {
                    Enabled = true,
                    Category = category,
                    QuestionPattern = question,
                    AnswerExample = answer,
                    DirectMatch = direct
                });
            }

            _editingExampleId = null;
            ExampleEditorCard.Visibility = Visibility.Collapsed;
            UpdateExamplesHeader();
            AppServices.GroupAutoReply.Config.Examples = _examples.ToList();
            AppServices.GroupAutoReply.SaveConfig();
            ShowBanner("✓ 问答示例已保存。", isError: false);
        }

        private void ExampleEnabledCheckBox_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox cb || cb.Tag is not string id) return;
            var item = _examples.FirstOrDefault(x => x.Id == id);
            if (item is null) return;
            item.Enabled = cb.IsChecked == true;
            UpdateExamplesHeader();
            AppServices.GroupAutoReply.Config.Examples = _examples.ToList();
            AppServices.GroupAutoReply.SaveConfig();
        }

        private void DeleteExampleButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string id) return;
            var item = _examples.FirstOrDefault(x => x.Id == id);
            if (item is null) return;
            _examples.Remove(item);
            if (_editingExampleId == id)
            {
                _editingExampleId = null;
                ExampleEditorCard.Visibility = Visibility.Collapsed;
            }
            UpdateExamplesHeader();
            AppServices.GroupAutoReply.Config.Examples = _examples.ToList();
            AppServices.GroupAutoReply.SaveConfig();
            ShowBanner("已删除该条问答示例。", isError: false);
        }

        private void LoadStarterTemplatesButton_Click(object sender, RoutedEventArgs e)
        {
            var starters = AppServices.GroupAutoReply.BuildStarterTemplates();
            int added = 0;
            foreach (var st in starters)
            {
                if (_examples.Any(x => string.Equals(x.QuestionPattern, st.QuestionPattern, StringComparison.OrdinalIgnoreCase)))
                    continue;
                _examples.Add(st);
                added++;
            }
            UpdateExamplesHeader();
            AppServices.GroupAutoReply.Config.Examples = _examples.ToList();
            AppServices.GroupAutoReply.SaveConfig();
            ShowBanner(added > 0 ? $"✓ 已载入 {added} 条问答示例模板。" : "模板已存在。", isError: false);
        }

        // =========================================================================
        // TAB 4: Trigger Rules & UI Automation Safety
        // =========================================================================

        private void GlobalEnabledToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi) return;
            AppServices.GroupAutoReply.Config.GlobalEnabled = GlobalEnabledToggle.IsOn;
            AppServices.GroupAutoReply.SaveConfig();
            AppServices.Logs.Info("REPLY", GlobalEnabledToggle.IsOn ? "已全局开启双端自动回复。" : "已全局暂停双端自动回复。");
            UpdateHeaderAndCapabilityPills();
        }

        private void SaveTriggerRulesButton_Click(object sender, RoutedEventArgs e)
        {
            var cfg = AppServices.GroupAutoReply.Config;
            cfg.ExtraTriggerNames = ExtraTriggerNamesBox.Text.Trim();
            cfg.BlockedKeywords = BlockedKeywordsBox.Text.Trim();
            cfg.CooldownSecondsPerGroup = int.TryParse(CooldownSecondsBox.Text.Trim(), out int cd) ? Math.Clamp(cd, 0, 600) : 10;
            cfg.MaxMessageAgeSeconds = int.TryParse(MaxMessageAgeBox.Text.Trim(), out int age) ? Math.Clamp(age, 30, 1800) : 180;
            cfg.MaxReplyChars = int.TryParse(MaxReplyCharsBox.Text.Trim(), out int mc) ? Math.Clamp(mc, 40, 2000) : 1000;
            cfg.IgnoreAtAll = IgnoreAtAllCheck.IsChecked == true;
            cfg.PrefixMentionSender = PrefixMentionSenderCheck.IsChecked == true;

            CooldownSecondsBox.Text = cfg.CooldownSecondsPerGroup.ToString();
            MaxMessageAgeBox.Text = cfg.MaxMessageAgeSeconds.ToString();
            MaxReplyCharsBox.Text = cfg.MaxReplyChars.ToString();

            AppServices.GroupAutoReply.SaveConfig();
            FlashSavedHint(TriggerRulesSavedHint);
        }

        private void AutomationOptionCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi) return;
            var cfg = AppServices.GroupAutoReply.Config;
            cfg.AutoSendAfterPaste = AutoSendAfterPasteCheck.IsChecked == true;
            cfg.PreOpenGroupWhileGenerating = PreOpenGroupWhileGeneratingCheck.IsChecked == true;
            cfg.ShowClickOverlay = ShowClickOverlayCheck.IsChecked == true;
            cfg.VerifyGroupTitleBeforePaste = VerifyGroupTitleCheck.IsChecked == true;
            cfg.RestoreClipboardAfterSend = RestoreClipboardCheck.IsChecked == true;
            cfg.SlowStableMode = SlowStableModeCheck.IsChecked == true;
            AppServices.GroupAutoReply.SaveConfig();
        }

        // =========================================================================
        // TAB 5: Execution Records & Structured Diagnostic Logs
        // =========================================================================

        private void ReloadRecords()
        {
            _records.Clear();
            foreach (var r in AppServices.GroupAutoReply.GetRecentRecords()) _records.Add(r);
            UpdateRecordsEmptyState();
        }

        private void UpdateRecordsEmptyState()
        {
            RecordsCountText.Text = $"{_records.Count} 条";
            RecordsListView.Visibility = _records.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyRecordsHint.Visibility = _records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ClearRecordsButton_Click(object sender, RoutedEventArgs e)
        {
            AppServices.GroupAutoReply.ClearRecentRecords();
            _records.Clear();
            UpdateRecordsEmptyState();
        }

        private void OnLogAdded(object? sender, AppLogEntry entry)
        {
            if (!MatchesDiagFilter(entry)) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                _diagLogs.Insert(0, new CompactLogRow(entry));
                while (_diagLogs.Count > 400) _diagLogs.RemoveAt(_diagLogs.Count - 1);
            });
        }

        private void OnLogsCleared(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => _diagLogs.Clear());

        private void ReloadDiagLogs()
        {
            _diagLogs.Clear();
            var all = AppServices.Logs.GetSnapshot();
            for (int i = all.Count - 1; i >= 0 && _diagLogs.Count < 400; i--)
            {
                if (MatchesDiagFilter(all[i])) _diagLogs.Add(new CompactLogRow(all[i]));
            }
        }

        private bool MatchesDiagFilter(AppLogEntry entry)
        {
            string levelTag = ((DiagLevelCombo?.SelectedItem as ComboBoxItem)?.Tag as string) ?? "all";
            if (levelTag != "all")
            {
                bool lvlOk = levelTag switch
                {
                    "info" => entry.Level == AppLogLevel.Info,
                    "ok" => entry.Level == AppLogLevel.Success,
                    "warn" => entry.Level == AppLogLevel.Warning,
                    "err" => entry.Level == AppLogLevel.Error,
                    _ => true
                };
                if (!lvlOk) return false;
            }

            string modTag = ((DiagModuleCombo?.SelectedItem as ComboBoxItem)?.Tag as string) ?? "AUTOREPLY_CHAIN";
            if (modTag == "AUTOREPLY_CHAIN")
            {
                if (entry.Module is not ("REPLY" or "AGENT" or "IMG" or "VOICE" or "AUTO" or "WECOM-RPA" or "OCR" or "CLICK" or "AI" or "WX4" or "WECOM"))
                    return false;
            }
            else if (modTag != "all" && !string.Equals(entry.Module, modTag, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string q = DiagSearchBox?.Text.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(q) &&
                !entry.Message.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !entry.Module.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }

        private void DiagLogFilter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitializingUi) ReloadDiagLogs();
        }

        private void DiagSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isInitializingUi) ReloadDiagLogs();
        }

        private void OpenLogFolderButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = AppServices.Logs.LogDirectory;
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
                }
            }
            catch { }
        }

        private void CopyDiagLogsButton_Click(object sender, RoutedEventArgs e)
        {
            string text = string.Join(Environment.NewLine, _diagLogs.Take(200).Select(r => $"[{r.TimeLabel}] [{r.LevelLabel}] [{r.ModuleLabel}] {r.Message}"));
            var dp = new DataPackage();
            dp.SetText(text);
            Clipboard.SetContent(dp);
            ShowBanner($"已复制 {_diagLogs.Count} 条诊断日志。", isError: false);
        }

        private void ClearDiagLogsButton_Click(object sender, RoutedEventArgs e) => AppServices.Logs.Clear();

        // ---- Small Helpers ----

        private static void SelectComboByTag(ComboBox combo, string tag)
        {
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem ci &&
                    string.Equals(ci.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
            if (combo.Items.Count > 0) combo.SelectedIndex = 0;
        }

        private void FlashSavedHint(TextBlock hint)
        {
            hint.Visibility = Visibility.Visible;
            _ = Task.Run(async () =>
            {
                await Task.Delay(2200);
                DispatcherQueue.TryEnqueue(() => hint.Visibility = Visibility.Collapsed);
            });
        }

        private static void ShowBanner(string text, bool isError) =>
            WorkbenchPage.Current?.ShowToast(text, isError);
    }
}
