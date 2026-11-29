using System.Collections.ObjectModel;
using System.Diagnostics;
using Client.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Client.Dialogs
{
    public sealed class CompactLogRow
    {
        public CompactLogRow(AppLogEntry entry)
        {
            Entry = entry;
            TimeLabel = entry.TimeText;
            LevelLabel = entry.LevelTag;
            ModuleLabel = $"[{entry.CategoryLabel}]";
            Message = entry.Message;

            string brushKey = entry.Level switch
            {
                AppLogLevel.Success => "SuccessTextBrush",
                AppLogLevel.Warning => "WarningTextBrush",
                AppLogLevel.Error => "DangerTextBrush",
                _ => "InfoTextBrush"
            };
            LevelBrush = Application.Current?.Resources[brushKey] as Brush
                ?? new SolidColorBrush(Colors.Gray);
        }

        public AppLogEntry Entry { get; }
        public string TimeLabel { get; }
        public string LevelLabel { get; }
        public string ModuleLabel { get; }
        public string Message { get; }
        public Brush LevelBrush { get; }
    }

    public sealed partial class SettingsDialog : ContentDialog
    {
        private readonly ObservableCollection<CompactLogRow> _visibleLogs = [];
        private readonly string _initialCategory;
        private string _activeSection = "general";
        private bool _logsSubscribed;
        private bool _isLoadingVCardUi;
        private bool _isLoadingGeneralUi;

        public SettingsDialog(string initialCategory = "general")
        {
            _initialCategory = string.IsNullOrWhiteSpace(initialCategory) ? "general" : initialCategory.Trim().ToLowerInvariant();
            InitializeComponent();
            RequestedTheme = AppServices.Settings.CurrentElementTheme;
            LogsListView.ItemsSource = _visibleLogs;
            Loaded += SettingsDialog_Loaded;
            Closed += (_, _) =>
            {
                AppServices.Settings.ThemeChanged -= Settings_ThemeChanged;
                UnsubscribeLogs();
            };
        }

        private void SettingsDialog_Loaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged += Settings_ThemeChanged;

            // Load general operator name, friend auto-accept toggle & built-in virtual sound card status
            _isLoadingGeneralUi = true;
            try
            {
                LocalOperatorNameBox.Text = AppServices.Settings.Current.LocalOperatorName;
                AutoAcceptFriendToggle.IsOn = AppServices.Settings.Current.AutoAcceptFriendEnabled;
            }
            finally
            {
                _isLoadingGeneralUi = false;
            }
            RefreshVirtualAudioCardUi();

            // Load direct LLM settings
            var ai = AppServices.Backend.DirectAi;
            ai.Load();
            AiEnabledToggle.IsOn = ai.Current.Enabled;
            AiBaseUrlBox.Text = ai.Current.BaseUrl;
            AiApiKeyBox.Password = ai.Current.ApiKey;
            AiModelBox.Text = ai.Current.Model;
            AiSystemPromptBox.Text = ai.Current.SystemPrompt;

            if (ai.IsConfigured)
            {
                SetAiTestStatus($"当前已配置模型「{ai.Current.Model}」（API Key 已本地 DPAPI 加密保存）", "SuccessBgBrush", "SuccessTextBrush");
            }

            // Load local storage stats
            RefreshStorageSummary();
            UpdateAppearanceControls();
            SelectCategory(_initialCategory is "ai" or "storage" or "logs" ? _initialCategory : "general");
        }

        private void RefreshStorageSummary()
        {
            var store = AppServices.Backend.Store;
            var (c, g, cm, gm) = store.GetWorkspaceCounts();
            LocalDbPathText.Text = $"本地数据库：{store.DatabasePath}";
            LocalAiCfgPathText.Text = $"大模型配置：{AppServices.Backend.DirectAi.ConfigFilePath}";
            LocalDbStatsText.Text = $"当前已归档：{c} 位客户 · {g} 个群聊 · {cm + gm} 条本地聊天记录";
        }

        private void Settings_ThemeChanged(bool isDark)
        {
            RequestedTheme = AppServices.Settings.CurrentElementTheme;
            UpdateAppearanceControls();
            UpdateNavVisuals();
        }

        private void ThemeModeBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string mode)
            {
                AppServices.Settings.ApplyTheme(isDark: mode == "dark", save: true);
            }
        }

        private void PaletteSwatch_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string palette)
            {
                AppServices.Settings.SetPalette(palette, save: true);
            }
        }

        private void SaveOperatorName_Click(object sender, RoutedEventArgs e)
        {
            string name = LocalOperatorNameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(name)) name = "本地工作台";
            AppServices.Settings.Current.LocalOperatorName = name;
            AppServices.Settings.Save();
            AppServices.Backend.RefreshLocalIdentity(name);
            AppServices.Logs.Success("SYS", $"已更新本地工作台昵称为「{name}」。");
        }

        private void AutoAcceptFriendToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isLoadingGeneralUi) return;
            bool enabled = AutoAcceptFriendToggle.IsOn;
            AppServices.FriendAutoAccept.ConfigureEnabled(enabled);
        }

        // ==================== Built-in Virtual Sound Card (Settings -> General) ====================

        private void RefreshVirtualAudioCardUi()
        {
            _isLoadingVCardUi = true;
            try
            {
                var ag = AppServices.AutoReplyAgent.Config;
                AutoSwitchDefaultMicCheck.IsChecked = ag.AutoSwitchDefaultMicOnVoiceSend;
                AutoBootstrapVCardCheck.IsChecked = AppServices.Settings.Current.AutoBootstrapVirtualCableOnStartup;

                SettingsVCardDeviceCombo.Items.Clear();
                SettingsVCardDeviceCombo.Items.Add(new ComboBoxItem
                {
                    Content = "自动选择虚拟声卡（优先 CABLE Input）",
                    Tag = string.Empty
                });
                foreach (var d in AppServices.VirtualAudio.ListPlaybackDevices())
                {
                    SettingsVCardDeviceCombo.Items.Add(new ComboBoxItem
                    {
                        Content = d.DisplayLabel,
                        Tag = d.Name
                    });
                }

                int selectedIdx = 0;
                for (int i = 0; i < SettingsVCardDeviceCombo.Items.Count; i++)
                {
                    if (SettingsVCardDeviceCombo.Items[i] is ComboBoxItem ci &&
                        string.Equals(ci.Tag as string, ag.VirtualAudioDeviceName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i;
                        break;
                    }
                }
                SettingsVCardDeviceCombo.SelectedIndex = selectedIdx;

                bool pairReady = AppServices.VirtualAudio.IsVirtualCablePairReady(ag.VirtualAudioDeviceName);
                VCardStatusPill.Background = (Brush)Application.Current.Resources[pairReady ? "SuccessBgBrush" : "WarningBgBrush"];
                VCardStatusPillText.Foreground = (Brush)Application.Current.Resources[pairReady ? "SuccessTextBrush" : "WarningTextBrush"];
                VCardStatusPillText.Text = pairReady ? "已就绪" : "未加载";
                VCardSummaryText.Text = AppServices.VirtualAudio.GetStatusSummary(ag.VirtualAudioDeviceName);
                InstallVCardButton.Content = pairReady ? "重新校验声卡" : "加载内置声卡";
            }
            finally
            {
                _isLoadingVCardUi = false;
            }
        }

        private void SettingsVCardDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingVCardUi) return;
            string selected = ((SettingsVCardDeviceCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? string.Empty;
            var ag = AppServices.AutoReplyAgent.Config;
            ag.VirtualAudioDeviceName = selected;
            AppServices.AutoReplyAgent.SaveConfig(ag);
            RefreshVirtualAudioCardUi();
        }

        private void VCardOptionCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingVCardUi) return;
            var ag = AppServices.AutoReplyAgent.Config;
            ag.AutoSwitchDefaultMicOnVoiceSend = AutoSwitchDefaultMicCheck.IsChecked == true;
            AppServices.AutoReplyAgent.SaveConfig(ag);

            AppServices.Settings.Current.AutoBootstrapVirtualCableOnStartup = AutoBootstrapVCardCheck.IsChecked == true;
            AppServices.Settings.Save();
        }

        private void RefreshVCardDevices_Click(object sender, RoutedEventArgs e)
        {
            RefreshVirtualAudioCardUi();
            ShowVCardBanner($"已刷新本机音频设备（共检测到 {AppServices.VirtualAudio.ListPlaybackDevices().Count} 个播放端）。", isSuccess: true);
        }

        private async void InstallVCardButton_Click(object sender, RoutedEventArgs e)
        {
            InstallVCardButton.IsEnabled = false;
            TestVCardButton.IsEnabled = false;
            InstallVCardButton.Content = "加载中...";
            ShowVCardBanner("正在提取并加载内置虚拟声卡驱动（如弹出管理员授权提示请点「是」），完成后将自动保持您原有扬声器/麦克风不变...", isSuccess: null);
            try
            {
                var (ok, _, msg) = await AppServices.VirtualAudio.EnsureVirtualCableLoadedAsync(isStartupAuto: false);
                RefreshVirtualAudioCardUi();
                ShowVCardBanner(msg, isSuccess: ok);
            }
            finally
            {
                InstallVCardButton.IsEnabled = true;
                TestVCardButton.IsEnabled = true;
                RefreshVirtualAudioCardUi();
            }
        }

        private async void TestVCardButton_Click(object sender, RoutedEventArgs e)
        {
            TestVCardButton.IsEnabled = false;
            InstallVCardButton.IsEnabled = false;
            TestVCardButton.Content = "检测中...";
            ShowVCardBanner("正在检测灌流端 / 虚拟麦配对、默认麦自动切回与静音灌流...", isSuccess: null);
            try
            {
                var (ok, msg) = await AppServices.VirtualAudio.RunFullDiagnosticCheckAsync(
                    AppServices.AutoReplyAgent.Config.VirtualAudioDeviceName);
                RefreshVirtualAudioCardUi();
                ShowVCardBanner(msg, isSuccess: ok);
            }
            finally
            {
                TestVCardButton.IsEnabled = true;
                InstallVCardButton.IsEnabled = true;
                TestVCardButton.Content = "一键检测";
            }
        }

        private void ShowVCardBanner(string text, bool? isSuccess)
        {
            VCardCheckBanner.Visibility = Visibility.Visible;
            VCardCheckText.Text = text;
            string bgKey = isSuccess switch
            {
                true => "SuccessBgBrush",
                false => "DangerBgBrush",
                _ => "AppCanvasBgBrush"
            };
            string fgKey = isSuccess switch
            {
                true => "SuccessTextBrush",
                false => "DangerTextBrush",
                _ => "TextSecondaryBrush"
            };
            VCardCheckBanner.Background = (Brush)Application.Current.Resources[bgKey];
            VCardCheckText.Foreground = (Brush)Application.Current.Resources[fgKey];
        }

        private void UpdateAppearanceControls()
        {
            bool isDark = AppServices.Settings.IsDarkMode;
            var activeBg = (Brush)Application.Current.Resources["AppSurfaceBrush"];
            var activeFg = (Brush)Application.Current.Resources["BrandPrimaryBrush"];
            var inactiveBg = new SolidColorBrush(Colors.Transparent);
            var inactiveFg = (Brush)Application.Current.Resources["TextSecondaryBrush"];

            SetNavState(LightModeBtn, LightModeIcon, LightModeText, !isDark, activeBg, activeFg, inactiveBg, inactiveFg);
            SetNavState(DarkModeBtn, DarkModeIcon, DarkModeText, isDark, activeBg, activeFg, inactiveBg, inactiveFg);

            string currentPalette = AppServices.Settings.CurrentPalette;
            var brandBorder = (Brush)Application.Current.Resources["BrandPrimaryBrush"];
            var defaultBorder = (Brush)Application.Current.Resources["AppBorderBrush"];
            var activeCardBg = (Brush)Application.Current.Resources["BrandSoftBgBrush"];
            var defaultCardBg = (Brush)Application.Current.Resources["AppCanvasBgBrush"];

            SetSwatchState(PaletteVioletBtn, PaletteVioletCheck, currentPalette == "violet", brandBorder, defaultBorder, activeCardBg, defaultCardBg);
            SetSwatchState(PalettePeachBtn, PalettePeachCheck, currentPalette == "peach", brandBorder, defaultBorder, activeCardBg, defaultCardBg);
            SetSwatchState(PaletteBlueBtn, PaletteBlueCheck, currentPalette == "blue", brandBorder, defaultBorder, activeCardBg, defaultCardBg);
            SetSwatchState(PaletteAmberBtn, PaletteAmberCheck, currentPalette == "amber", brandBorder, defaultBorder, activeCardBg, defaultCardBg);
            SetSwatchState(PaletteSageBtn, PaletteSageCheck, currentPalette == "sage", brandBorder, defaultBorder, activeCardBg, defaultCardBg);

            PaletteSwatchGrid.Opacity = isDark ? 0.58 : 1.0;
            PaletteHintText.Text = isDark
                ? "当前为黑夜模式，所选颜色偏好将在切换回明亮模式时生效"
                : "选择工作台主色调（仅在明亮模式下生效）";
        }

        private static void SetSwatchState(
            Button btn, FontIcon checkIcon, bool selected,
            Brush activeBorder, Brush defaultBorder, Brush activeBg, Brush defaultBg)
        {
            btn.BorderBrush = selected ? activeBorder : defaultBorder;
            btn.Background = selected ? activeBg : defaultBg;
            checkIcon.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        }

        private void NavCategory_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tag)
            {
                SelectCategory(tag);
            }
        }

        private void SelectCategory(string tag)
        {
            _activeSection = tag;
            bool isLogs = tag == "logs";

            GeneralPanel.Visibility = tag == "general" ? Visibility.Visible : Visibility.Collapsed;
            AiPanel.Visibility = tag == "ai" ? Visibility.Visible : Visibility.Collapsed;
            StoragePanel.Visibility = tag == "storage" ? Visibility.Visible : Visibility.Collapsed;
            LogsPanel.Visibility = isLogs ? Visibility.Visible : Visibility.Collapsed;

            (SectionTitleText.Text, SectionSubtitleText.Text) = tag switch
            {
                "ai" => ("大模型直连配置", "客户端直接调用 OpenAI 兼容接口，无需独立后端服务"),
                "storage" => ("本地存储", "本机 SQLite 存档位置与媒体缓存统计"),
                "logs" => ("运行日志", "全系统统一日志面板，按分类集中查看、筛选与导出"),
                _ => ("通用", "工作台基础偏好配置")
            };

            if (tag == "storage") RefreshStorageSummary();

            if (isLogs)
            {
                SubscribeLogs();
                ReloadLogs();
            }
            else
            {
                UnsubscribeLogs();
            }

            UpdateNavVisuals();
        }

        private void UpdateNavVisuals()
        {
            var activeBg = (Brush)Application.Current.Resources["BrandSoftBgBrush"];
            var activeFg = (Brush)Application.Current.Resources["BrandPrimaryBrush"];
            var inactiveBg = new SolidColorBrush(Colors.Transparent);
            var inactiveFg = (Brush)Application.Current.Resources["TextSecondaryBrush"];

            SetNavState(NavGeneralButton, NavGeneralIcon, NavGeneralText, _activeSection == "general", activeBg, activeFg, inactiveBg, inactiveFg);
            SetNavState(NavAiButton, NavAiIcon, NavAiText, _activeSection == "ai", activeBg, activeFg, inactiveBg, inactiveFg);
            SetNavState(NavStorageButton, NavStorageIcon, NavStorageText, _activeSection == "storage", activeBg, activeFg, inactiveBg, inactiveFg);
            SetNavState(NavLogsButton, NavLogsIcon, NavLogsText, _activeSection == "logs", activeBg, activeFg, inactiveBg, inactiveFg);
        }

        private static void SetNavState(Button btn, FontIcon icon, TextBlock text, bool active, Brush activeBg, Brush activeFg, Brush inactiveBg, Brush inactiveFg)
        {
            btn.Background = active ? activeBg : inactiveBg;
            icon.Foreground = active ? activeFg : inactiveFg;
            text.Foreground = active ? activeFg : inactiveFg;
            text.FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }

        // ==================== Direct Local LLM Settings ====================

        private bool SaveAiFormToLocal(out string errMsg)
        {
            string baseUrl = AiBaseUrlBox.Text.Trim().TrimEnd('/');
            string apiKey = AiApiKeyBox.Password.Trim();
            string model = AiModelBox.Text.Trim();
            string sysPrompt = AiSystemPromptBox.Text.Trim();
            bool enabled = AiEnabledToggle.IsOn;

            if (!string.IsNullOrWhiteSpace(baseUrl) &&
                (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
                 (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            {
                errMsg = "接口地址格式无效，请输入 http:// 或 https:// 开头的地址。";
                return false;
            }

            AppServices.Backend.DirectAi.Save(new LocalAiSettingsData
            {
                Enabled = enabled,
                BaseUrl = baseUrl,
                ApiKey = apiKey,
                Model = model,
                SystemPrompt = string.IsNullOrWhiteSpace(sysPrompt) ? LocalAiSettingsData.DefaultSystemPrompt : sysPrompt,
                TimeoutSec = AppServices.Backend.DirectAi.Current.TimeoutSec
            });

            errMsg = string.Empty;
            return true;
        }

        private void SaveAiSettingsBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!SaveAiFormToLocal(out var err))
            {
                SetAiTestStatus($"✕ {err}", "DangerBgBrush", "DangerTextBrush");
                return;
            }
            SetAiTestStatus("✓ 已保存本地大模型配置（API Key 已通过 Windows DPAPI 加密写入本地）。", "SuccessBgBrush", "SuccessTextBrush");
        }

        private async void TestAiConnectionBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!SaveAiFormToLocal(out var err))
            {
                SetAiTestStatus($"✕ {err}", "DangerBgBrush", "DangerTextBrush");
                return;
            }

            TestAiConnectionBtn.IsEnabled = false;
            SaveAiSettingsBtn.IsEnabled = false;
            SetAiTestStatus("正在直连测试大模型接口连通性...", "AppInputBgBrush", "TextSecondaryBrush");
            try
            {
                var (ok, _, msg) = await AppServices.Backend.DirectAi.TestConnectionAsync();
                SetAiTestStatus(msg, ok ? "SuccessBgBrush" : "DangerBgBrush", ok ? "SuccessTextBrush" : "DangerTextBrush");
            }
            finally
            {
                TestAiConnectionBtn.IsEnabled = true;
                SaveAiSettingsBtn.IsEnabled = true;
            }
        }

        private void SetAiTestStatus(string message, string bgKey, string fgKey)
        {
            AiTestStatusText.Text = message;
            AiTestBanner.Background = (Brush)Application.Current.Resources[bgKey];
            AiTestStatusText.Foreground = (Brush)Application.Current.Resources[fgKey];
        }

        // ==================== Storage & Logs ====================

        private void OpenDataDir_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = AppServices.Backend.Store.DataRootDir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("SYS", $"打开本地数据目录失败：{ex.Message}");
            }
        }

        private void SubscribeLogs()
        {
            if (_logsSubscribed) return;
            AppServices.Logs.LogAdded += Logs_LogAdded;
            AppServices.Logs.LogsCleared += Logs_LogsCleared;
            _logsSubscribed = true;
        }

        private void UnsubscribeLogs()
        {
            if (!_logsSubscribed) return;
            AppServices.Logs.LogAdded -= Logs_LogAdded;
            AppServices.Logs.LogsCleared -= Logs_LogsCleared;
            _logsSubscribed = false;
        }

        private void Logs_LogAdded(object? sender, AppLogEntry entry)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_logsSubscribed) return;
                if (MatchesLogFilter(entry))
                {
                    var row = new CompactLogRow(entry);
                    _visibleLogs.Add(row);
                    while (_visibleLogs.Count > 1000) _visibleLogs.RemoveAt(0);
                    UpdateLogSummary();
                    LogsListView.ScrollIntoView(row);
                }
            });
        }

        private void Logs_LogsCleared(object? sender, EventArgs e)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_logsSubscribed) return;
                _visibleLogs.Clear();
                UpdateLogSummary();
            });
        }

        private void ReloadLogs()
        {
            _visibleLogs.Clear();
            foreach (var entry in AppServices.Logs.GetSnapshot())
            {
                if (MatchesLogFilter(entry))
                {
                    _visibleLogs.Add(new CompactLogRow(entry));
                }
            }
            UpdateLogSummary();
            if (_visibleLogs.Count > 0) LogsListView.ScrollIntoView(_visibleLogs[^1]);
        }

        private bool MatchesLogFilter(AppLogEntry entry)
        {
            string levelTag = (LogLevelFilterCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
            bool levelOk = levelTag switch
            {
                "info" => entry.Level == AppLogLevel.Info,
                "ok" => entry.Level == AppLogLevel.Success,
                "warn" => entry.Level == AppLogLevel.Warning,
                "err" => entry.Level == AppLogLevel.Error,
                _ => true
            };
            if (!levelOk) return false;

            string modTag = (LogModuleFilterCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
            if (modTag != "all" && AppLogService.TryParseCategoryTag(modTag, out var expectedCat))
            {
                if (entry.Category != expectedCat) return false;
            }

            string query = LogSearchBox.Text.Trim();
            if (string.IsNullOrEmpty(query)) return true;

            return entry.Message.Contains(query, StringComparison.OrdinalIgnoreCase)
                || entry.CategoryLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
                || entry.Module.Contains(query, StringComparison.OrdinalIgnoreCase)
                || entry.LevelTag.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        private void UpdateLogSummary()
        {
            LogCountText.Text = $"共 {_visibleLogs.Count} 条记录";
            EmptyLogsHint.Visibility = _visibleLogs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void LogFilter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (LogsListView is not null && _activeSection == "logs") ReloadLogs();
        }

        private void LogSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (LogsListView is not null && _activeSection == "logs") ReloadLogs();
        }

        private async void RunSelfCheck_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                AppServices.Logs.Info("SYS", $"开始执行本地环境自检...（日志文件：{AppServices.Logs.CurrentLogFilePath}）");
                var (c, g, cm, gm) = AppServices.Backend.Store.GetWorkspaceCounts();
                AppServices.Logs.Success("SYS", $"本地 SQLite 数据库正常（客户 {c} · 群聊 {g} · 消息 {cm + gm}）。");

                var procs = Client.Services.WeChat4Db.WeChat4Paths.FindWeixinProcesses();
                var dirs = Client.Services.WeChat4Db.WeChat4Paths.ListAccountDirs();
                if (procs.Count > 0 && dirs.Count > 0)
                    AppServices.Logs.Success("WX4", $"个人微信环境正常（进程 {procs.Count} 个，账号目录 {dirs.Count} 个）。");
                else
                    AppServices.Logs.Warn("WX4", $"未发现运行中的个人微信或账号目录（进程 {procs.Count}、目录 {dirs.Count}）。");

                int wecomPid = Client.Services.WeComDb.WeComPaths.GetPrimaryWXWorkPid();
                int liveWeComCount = AppServices.WeComSync.LiveLoggedInAccounts.Count;
                if (wecomPid > 0)
                    AppServices.Logs.Success("WECOM", $"企业微信环境正常（PID={wecomPid}，已识别在线企业 {liveWeComCount} 个）。");
                else
                    AppServices.Logs.Warn("WECOM", "未检测到运行中的企业微信客户端。");

                var desk = WindowsSessionGuard.CheckInteractiveStatus();
                if (desk.IsInteractive)
                    AppServices.Logs.Success("WIN", desk.Message);
                else
                    AppServices.Logs.Warn("WIN", desk.Message);

                if (AppServices.Ocr.RapidEngine.IsAvailable)
                    AppServices.Logs.Success("OCR", $"本地识别引擎就绪（{AppServices.Ocr.RapidEngine.AvailabilityNote}）。");
                else
                    AppServices.Logs.Error("OCR", AppServices.Ocr.RapidEngine.AvailabilityNote);

                AppServices.Logs.Info("IM", $"接口通道状态：个微={AppServices.ZhimeiConnector.WeChat.StateText} · 企微={AppServices.ZhimeiConnector.WeCom.StateText}");

                if (AppServices.Backend.DirectAi.IsConfigured)
                {
                    var (ok, _, msg) = await AppServices.Backend.DirectAi.TestConnectionAsync();
                    if (ok) AppServices.Logs.Success("AI", msg);
                    else AppServices.Logs.Error("AI", msg);
                }
                else
                {
                    AppServices.Logs.Warn("AI", "本地大模型尚未配置，请前往「设置 → 大模型」填写接口地址、API Key 与模型名称。");
                }
            }
            catch (Exception ex)
            {
                AppServices.Logs.Error("SYS", $"自检异常：{ex.Message}");
            }
        }

        private void ExportLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = AppServices.Logs.ExportToFile(_visibleLogs.Select(x => x.Entry));
                LogCopyFeedbackText.Text = $"已导出：{Path.GetFileName(path)}";
                LogCopyFeedbackText.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                LogCopyFeedbackText.Text = $"导出失败：{ex.Message}";
                LogCopyFeedbackText.Visibility = Visibility.Visible;
            }
        }

        private void OpenLogFolder_Click(object sender, RoutedEventArgs e) => AppServices.Logs.OpenLogDirectory();

        private void CopyLogs_Click(object sender, RoutedEventArgs e)
        {
            if (_visibleLogs.Count == 0) return;
            try
            {
                var text = string.Join(Environment.NewLine, _visibleLogs.Select(x => x.Entry.FormattedLine));
                var pkg = new DataPackage();
                pkg.SetText(text);
                Clipboard.SetContent(pkg);
                LogCopyFeedbackText.Text = $"已复制 {_visibleLogs.Count} 条日志";
                LogCopyFeedbackText.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                LogCopyFeedbackText.Text = $"复制失败：{ex.Message}";
                LogCopyFeedbackText.Visibility = Visibility.Visible;
            }
        }

        private void ClearLogs_Click(object sender, RoutedEventArgs e)
        {
            LogCopyFeedbackText.Visibility = Visibility.Collapsed;
            AppServices.Logs.Clear();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Hide();

        private void CloseAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            args.Handled = true;
            Hide();
        }
    }
}
