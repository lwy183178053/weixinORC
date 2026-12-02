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
        private bool _isRunningSelfCheck;

        public SettingsDialog(string initialCategory = "general")
        {
            _initialCategory = string.IsNullOrWhiteSpace(initialCategory) ? "general" : initialCategory.Trim().ToLowerInvariant();
            InitializeComponent();
            RequestedTheme = AppThemeService.CurrentElementTheme;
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

            // Load general operator name, friend auto-accept rules, standalone window pool & built-in virtual sound card status
            _isLoadingGeneralUi = true;
            try
            {
                var cfg = AppServices.Settings.Current;
                LocalOperatorNameBox.Text = cfg.LocalOperatorName;

                AutoAcceptFriendToggle.IsOn = cfg.AutoAcceptFriendEnabled;
                AutoAcceptCountPillText.Text = $"累计通过 {cfg.AutoAcceptTotalAcceptedCount} 人";
                AutoAcceptRemarkPrefixBox.Text = cfg.AutoAcceptRemarkPrefix ?? string.Empty;
                AutoAcceptKeywordFilterBox.Text = cfg.AutoAcceptKeywordFilter ?? string.Empty;
                AutoAcceptChatOnlyPermissionCheck.IsChecked = cfg.AutoAcceptChatOnlyPermission;
                AutoAcceptReturnToChatTabCheck.IsChecked = cfg.AutoAcceptReturnToChatTab;
                AutoAcceptIncludeExpiredCheck.IsChecked = cfg.AutoAcceptIncludeExpired;
                SelectComboByTag(AutoAcceptTriggerModeCombo, cfg.AutoAcceptTriggerMode ?? "smart");
                UpdateAutoAcceptConfigPanelVisual(cfg.AutoAcceptFriendEnabled);

                AutoPopoutChatsToggle.IsOn = cfg.RpaAutoPopoutActiveChats;
                MaxPopoutWindowsBox.Value = cfg.RpaMaxPopoutWindows;
                RefreshPopoutPoolStatusPill();

                ShowOcrOverlayToggle.IsOn = cfg.RpaShowOcrOverlay;
                ShowClickOverlayToggle.IsOn = cfg.RpaShowClickOverlay;
                AutoOcrReadToggle.IsOn = cfg.RpaAutoOcrRead;
            }
            finally
            {
                _isLoadingGeneralUi = false;
            }
            RefreshVirtualAudioCardUi();

            // Load local storage stats
            RefreshStorageSummary();
            UpdateAppearanceControls();
            SelectCategory(_initialCategory is "storage" or "logs" ? _initialCategory : "general");
        }

        private void RefreshStorageSummary()
        {
            var store = AppServices.Backend.Store;
            var (c, g, cm, gm) = store.GetWorkspaceCounts();
            LocalDbPathText.Text = $"本地存档：{store.DatabasePath}";
            LocalDbStatsText.Text = $"当前已归档：{c} 位客户 · {g} 个群聊 · {cm + gm} 条本地聊天记录";
        }

        private void Settings_ThemeChanged(bool isDark)
        {
            RequestedTheme = AppThemeService.CurrentElementTheme;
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

        private static void SelectComboByTag(ComboBox combo, string tag)
        {
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
            if (combo.Items.Count > 0) combo.SelectedIndex = 0;
        }

        private void UpdateAutoAcceptConfigPanelVisual(bool enabled)
        {
            AutoAcceptConfigPanel.Opacity = enabled ? 1.0 : 0.56;
        }

        private void RefreshPopoutPoolStatusPill()
        {
            var (total, wx, wc, bound, items) = StandaloneChatWindowPool.GetLiveManagedSnapshot();
            PopoutPoolCountPillText.Text = total > 0
                ? $"托管 {total} 个（个微 {wx} · 企微 {wc}）"
                : "托管 0 个";

            if (total == 0)
            {
                PopoutPoolSummaryText.Text = "暂无已打开的独立聊天窗口";
                return;
            }

            string preview = string.Join("、", items.Take(8).Select(e =>
            {
                string plat = e.Platform == ImPlatform.WeCom ? "企微" : "个微";
                string kind = e.IsGroup ? "群" : "私聊";
                string bindTag = e.BoundToDb ? "" : "/待同步";
                return $"[{plat}]{e.Title}({kind}{bindTag})";
            }));
            if (items.Count > 8) preview += $" 等 {items.Count} 个";
            PopoutPoolSummaryText.Text = $"已关联 {bound}/{total}：{preview}";
        }

        private void AutoAcceptFriendToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isLoadingGeneralUi) return;
            bool enabled = AutoAcceptFriendToggle.IsOn;
            UpdateAutoAcceptConfigPanelVisual(enabled);
            AppServices.FriendAutoAccept.ConfigureEnabled(enabled);
        }

        private void PersistAutoAcceptRules(bool logNotice)
        {
            var cfg = AppServices.Settings.Current;
            string mode = ((AutoAcceptTriggerModeCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? "smart";
            cfg.AutoAcceptTriggerMode = mode;
            cfg.AutoAcceptRemarkPrefix = (AutoAcceptRemarkPrefixBox.Text ?? string.Empty).Trim();
            cfg.AutoAcceptKeywordFilter = (AutoAcceptKeywordFilterBox.Text ?? string.Empty).Trim();
            cfg.AutoAcceptChatOnlyPermission = AutoAcceptChatOnlyPermissionCheck.IsChecked == true;
            cfg.AutoAcceptReturnToChatTab = AutoAcceptReturnToChatTabCheck.IsChecked == true;
            cfg.AutoAcceptIncludeExpired = AutoAcceptIncludeExpiredCheck.IsChecked == true;
            AppServices.Settings.Save();
            if (logNotice)
            {
                AppServices.Logs.Success("FRIEND", $"已保存自动同意好友规则（模式={mode}，备注前缀=「{cfg.AutoAcceptRemarkPrefix}」，关键词=「{cfg.AutoAcceptKeywordFilter}」）。");
            }
        }

        private void AutoAcceptRuleControl_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingGeneralUi) return;
            PersistAutoAcceptRules(logNotice: false);
        }

        private void AutoAcceptRuleText_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isLoadingGeneralUi) return;
            PersistAutoAcceptRules(logNotice: false);
        }

        private void SaveAutoAcceptRules_Click(object sender, RoutedEventArgs e)
        {
            PersistAutoAcceptRules(logNotice: true);
        }

        private void AutoPopoutChatsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isLoadingGeneralUi) return;
            var cfg = AppServices.Settings.Current;
            cfg.RpaAutoPopoutActiveChats = AutoPopoutChatsToggle.IsOn;
            AppServices.Settings.Save();
            AppServices.Logs.Info("SYS",
                cfg.RpaAutoPopoutActiveChats
                    ? $"已开启独立聊天窗口自动弹窗常驻（最大 {cfg.RpaMaxPopoutWindows} 个）。"
                    : "已关闭自动双击弹出新独立窗（已打开的所有独立窗仍会继续统一托管与 0.05ms 直发）。");
        }

        private void MaxPopoutWindowsBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_isLoadingGeneralUi || double.IsNaN(args.NewValue)) return;
            int val = Math.Clamp((int)Math.Round(args.NewValue), 0, 30);
            if (AppServices.Settings.Current.RpaMaxPopoutWindows == val) return;
            AppServices.Settings.Current.RpaMaxPopoutWindows = val;
            AppServices.Settings.Save();
            if (val > 0)
            {
                StandaloneChatWindowPool.EnforceCapNow(val);
            }
            RefreshPopoutPoolStatusPill();
            AppServices.Logs.Info("SYS", $"已更新最大常驻独立窗口数：{val} 个（所有独立窗超限将自动关闭最久未用窗口）。");
        }

        private void SyncPopoutWindows_Click(object sender, RoutedEventArgs e)
        {
            StandaloneChatWindowPool.SyncLiveWindows(filterPlatform: null, enforceCap: true);
            RefreshPopoutPoolStatusPill();
        }

        private void CloseAllPopoutWindows_Click(object sender, RoutedEventArgs e)
        {
            int closed = StandaloneChatWindowPool.CloseAllManagedWindows();
            RefreshPopoutPoolStatusPill();
            if (closed == 0)
            {
                AppServices.Logs.Info("SYS", "当前没有已打开的微信/企微独立聊天窗口。");
            }
        }

        private void VisualOverlayToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isLoadingGeneralUi) return;
            var cfg = AppServices.Settings.Current;
            cfg.RpaShowOcrOverlay = ShowOcrOverlayToggle.IsOn;
            cfg.RpaShowClickOverlay = ShowClickOverlayToggle.IsOn;
            cfg.AutoAcceptShowClickOverlay = ShowClickOverlayToggle.IsOn;
            AppServices.Settings.Save();

            OcrVisualOverlay.IsEnabled = cfg.RpaShowOcrOverlay;
            ClickVisualOverlay.IsEnabled = cfg.RpaShowClickOverlay;
            if (!cfg.RpaShowOcrOverlay) OcrVisualOverlay.HideImmediately();
        }

        private void AutoOcrReadToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isLoadingGeneralUi) return;
            var cfg = AppServices.Settings.Current;
            cfg.RpaAutoOcrRead = AutoOcrReadToggle.IsOn;
            AppServices.Settings.Save();
            if (!cfg.RpaAutoOcrRead)
            {
                AppServices.WeChatOcrRead.CancelPending();
            }
            AppServices.Logs.Info("AUTO",
                cfg.RpaAutoOcrRead
                    ? "已开启微信 4.x 新消息自动桌面 OCR 读取。"
                    : "已关闭自动桌面 OCR 读取（后台消息同步仍正常运行）。");
        }

        private void PreviewOcrOverlay_Click(object sender, RoutedEventArgs e)
        {
            Win32WindowHelper.RECT anchor = new() { Left = 260, Top = 180, Right = 980, Bottom = 660 };
            if (MainWindow.Instance is not null)
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance);
                if (hwnd != nint.Zero && Win32WindowHelper.GetWindowRect(hwnd, out var rect) && rect.Width > 300)
                {
                    anchor = rect;
                }
            }
            OcrVisualOverlay.ShowOverlayPreview(anchor);
        }

        // ==================== Built-in Virtual Sound Card (Settings -> General) ====================

        private void RefreshVirtualAudioCardUi()
        {
            _isLoadingVCardUi = true;
            try
            {
                var cfg = AppServices.Settings.Current;
                AutoSwitchDefaultMicCheck.IsChecked = cfg.AutoSwitchDefaultMicOnVoiceSend;
                AutoBootstrapVCardCheck.IsChecked = cfg.AutoBootstrapVirtualCableOnStartup;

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
                        string.Equals(ci.Tag as string, cfg.VirtualAudioDeviceName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i;
                        break;
                    }
                }
                SettingsVCardDeviceCombo.SelectedIndex = selectedIdx;

                bool pairReady = AppServices.VirtualAudio.IsVirtualCablePairReady(cfg.VirtualAudioDeviceName);
                VCardStatusPill.Background = (Brush)Application.Current.Resources[pairReady ? "SuccessBgBrush" : "WarningBgBrush"];
                VCardStatusPillText.Foreground = (Brush)Application.Current.Resources[pairReady ? "SuccessTextBrush" : "WarningTextBrush"];
                VCardStatusPillText.Text = pairReady ? "已就绪" : "未加载";
                VCardSummaryText.Text = AppServices.VirtualAudio.GetStatusSummary(cfg.VirtualAudioDeviceName);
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
            AppServices.Settings.Current.VirtualAudioDeviceName = selected;
            AppServices.Settings.Save();
            RefreshVirtualAudioCardUi();
        }

        private void VCardOptionCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingVCardUi) return;
            AppServices.Settings.Current.AutoSwitchDefaultMicOnVoiceSend = AutoSwitchDefaultMicCheck.IsChecked == true;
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
            catch (Exception ex)
            {
                AppServices.Logs.Warn("AUDIO", $"安装虚拟声卡异常：{ex.Message}");
                ShowVCardBanner($"安装虚拟声卡异常：{ex.Message}", isSuccess: false);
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
                    AppServices.Settings.Current.VirtualAudioDeviceName);
                RefreshVirtualAudioCardUi();
                ShowVCardBanner(msg, isSuccess: ok);
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("AUDIO", $"检测虚拟声卡异常：{ex.Message}");
                ShowVCardBanner($"检测虚拟声卡异常：{ex.Message}", isSuccess: false);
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
            StoragePanel.Visibility = tag == "storage" ? Visibility.Visible : Visibility.Collapsed;
            LogsPanel.Visibility = isLogs ? Visibility.Visible : Visibility.Collapsed;

            (SectionTitleText.Text, SectionSubtitleText.Text) = tag switch
            {
                "storage" => ("本地存储", "本机工作台存档位置与媒体缓存统计"),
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
            if (_isRunningSelfCheck) return;
            _isRunningSelfCheck = true;
            var selfCheckButton = sender as Button;
            if (selfCheckButton is not null) selfCheckButton.IsEnabled = false;
            try
            {
                AppServices.Logs.Info("SYS", $"开始执行本地环境自检...（日志文件：{AppServices.Logs.CurrentLogFilePath}）");
                string audioDeviceName = AppServices.Settings.Current.VirtualAudioDeviceName;

                var (counts, procs, dirs, wecomPid, liveWeComCount, desk, audioSummary) = await Task.Run(() =>
                {
                    var storeCounts = AppServices.Backend.Store.GetWorkspaceCounts();
                    var wxProcs = Client.Services.WeChat4Db.WeChat4Paths.FindWeixinProcesses();
                    var wxDirs = Client.Services.WeChat4Db.WeChat4Paths.ListAccountDirs();
                    int wcPid = Client.Services.WeComDb.WeComPaths.GetPrimaryWXWorkPid();
                    int wcLiveCount = AppServices.WeComSync.LiveLoggedInAccounts.Count;
                    var deskStatus = WindowsSessionGuard.CheckInteractiveStatus();
                    string audSummary = AppServices.VirtualAudio.GetStatusSummary(audioDeviceName);
                    return (storeCounts, wxProcs, wxDirs, wcPid, wcLiveCount, deskStatus, audSummary);
                });

                var (c, g, cm, gm) = counts;
                AppServices.Logs.Success("SYS", $"本地存储状态正常（客户 {c} · 群聊 {g} · 消息 {cm + gm}）。");

                if (procs.Count > 0 && dirs.Count > 0)
                    AppServices.Logs.Success("WX4", $"个人微信环境正常（进程 {procs.Count} 个，账号目录 {dirs.Count} 个）。");
                else
                    AppServices.Logs.Warn("WX4", $"未发现运行中的个人微信或账号目录（进程 {procs.Count}、目录 {dirs.Count}）。");

                if (wecomPid > 0)
                    AppServices.Logs.Success("WECOM", $"企业微信环境正常（PID={wecomPid}，已识别在线企业 {liveWeComCount} 个）。");
                else
                    AppServices.Logs.Warn("WECOM", "未检测到运行中的企业微信客户端。");

                if (desk.IsInteractive)
                    AppServices.Logs.Success("WIN", desk.Message);
                else
                    AppServices.Logs.Warn("WIN", desk.Message);

                if (AppServices.Ocr.RapidEngine.IsAvailable)
                    AppServices.Logs.Success("OCR", $"本地识别引擎就绪（{AppServices.Ocr.RapidEngine.AvailabilityNote}）。");
                else
                    AppServices.Logs.Error("OCR", AppServices.Ocr.RapidEngine.AvailabilityNote);

                AppServices.Logs.Info("IM", $"接口通道状态：个微={AppServices.ZhimeiConnector.WeChat.StateText} · 企微={AppServices.ZhimeiConnector.WeCom.StateText}");
                AppServices.Logs.Info("VOICE", $"虚拟声卡状态：{audioSummary}");
            }
            catch (Exception ex)
            {
                AppServices.Logs.Error("SYS", $"自检异常：{ex.Message}");
            }
            finally
            {
                _isRunningSelfCheck = false;
                if (selfCheckButton is not null) selfCheckButton.IsEnabled = true;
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
