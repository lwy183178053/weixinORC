using System.Diagnostics;
using Client.Services;
using Client.Services.ZhimeiConnector;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace Client.Pages
{
    public sealed partial class ConnectorBridgePage : Page
    {
        private readonly Dictionary<string, ImageSource> _wxAvatarCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ImageSource> _wcAvatarCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _hydratingAvatarKeys = new(StringComparer.OrdinalIgnoreCase);

        private DispatcherQueueTimer? _loginPollTimer;
        private PlatformIdentity? _detectedWx;
        private PlatformIdentity? _detectedWc;
        private string _wxUiError = string.Empty;
        private string _wcUiError = string.Empty;
        private string _selectedWeComAccountId = string.Empty;
        private string _weComEnterpriseListSig = string.Empty;
        private bool _isUpdatingWeComCombo;
        private bool _isInitializingUi;
        private bool _isDetecting;
        private bool _wxBusy;
        private bool _wcBusy;

        public ConnectorBridgePage()
        {
            InitializeComponent();
            NavigationCacheMode = NavigationCacheMode.Required;
            Loaded += ConnectorBridgePage_Loaded;
            Unloaded += ConnectorBridgePage_Unloaded;
        }

        private async void ConnectorBridgePage_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                UnsubscribeEvents();
                SubscribeEvents();

                _isInitializingUi = true;
                MinimizeToTrayCheck.IsChecked = AppServices.ZhimeiConnector.Config.Local.MinimizeToTrayOnClose;
                _isInitializingUi = false;

                RefreshOrgBanner();
                RefreshAllCards();
                await DetectBothLocalLoginsAsync(allowHeavyRefresh: false);

                if (_loginPollTimer is null)
                {
                    _loginPollTimer = DispatcherQueue.CreateTimer();
                    _loginPollTimer.Interval = TimeSpan.FromSeconds(4);
                    _loginPollTimer.Tick += async (_, _) =>
                    {
                        try
                        {
                            await DetectBothLocalLoginsAsync(allowHeavyRefresh: false);
                        }
                        catch (Exception ex)
                        {
                            AppServices.Logs.Warn("IM", $"定时检测本地登录状态异常：{ex.Message}");
                        }
                    };
                }
                _loginPollTimer.Start();
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM", $"连接器页面加载异常：{ex.Message}");
            }
        }

        private void ConnectorBridgePage_Unloaded(object sender, RoutedEventArgs e)
        {
            UnsubscribeEvents();
            _loginPollTimer?.Stop();
        }

        private void SubscribeEvents()
        {
            AppServices.Settings.ThemeChanged += OnThemeChanged;
            AppServices.ZhimeiConnector.StateChanged += OnConnectorStateChanged;
            AppServices.WeChat4Sync.AccountsUpdated += OnLocalAccountsChanged;
            AppServices.WeComSync.AccountsUpdated += OnLocalAccountsChanged;
        }

        private void UnsubscribeEvents()
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.ZhimeiConnector.StateChanged -= OnConnectorStateChanged;
            AppServices.WeChat4Sync.AccountsUpdated -= OnLocalAccountsChanged;
            AppServices.WeComSync.AccountsUpdated -= OnLocalAccountsChanged;
        }

        private void OnThemeChanged(bool _) => DispatcherQueue.TryEnqueue(RefreshAllCards);
        private void OnConnectorStateChanged() => DispatcherQueue.TryEnqueue(RefreshAllCards);
        private void OnLocalAccountsChanged() => DispatcherQueue.TryEnqueue(() => _ = DetectBothLocalLoginsAsync(allowHeavyRefresh: false));

        private async Task DetectBothLocalLoginsAsync(bool allowHeavyRefresh = false)
        {
            if (_isDetecting) return;
            _isDetecting = true;
            try
            {
                var im = AppServices.ZhimeiConnector;
                string preferredWcId = im.Config.Local.WeCom.IsConfigured
                    ? im.Config.Local.WeCom.BoundAccountId
                    : _selectedWeComAccountId;
                var wxTask = im.WeChat.DetectLocalLoginAsync(default, im.Config.Local.WeChat.BoundAccountId, allowHeavyRefresh);
                var wcTask = im.WeCom.DetectLocalLoginAsync(default, preferredWcId, allowHeavyRefresh);
                await Task.WhenAll(wxTask, wcTask);
                _detectedWx = wxTask.Result;
                _detectedWc = wcTask.Result;
                RefreshWeComEnterprisePicker();
                RefreshAllCards();
            }
            catch
            {
            }
            finally
            {
                _isDetecting = false;
            }
        }

        private void RefreshWeComEnterprisePicker()
        {
            var live = AppServices.WeComSync.LiveLoggedInAccounts;
            bool configured = AppServices.ZhimeiConnector.Config.Local.WeCom.IsConfigured;
            if (configured || live.Count <= 1)
            {
                WcEnterpriseSelectPanel.Visibility = Visibility.Collapsed;
                if (!configured)
                {
                    _selectedWeComAccountId = live.Count == 1 ? live[0].AccountId : string.Empty;
                }
                return;
            }

            string sig = string.Join("|", live.Select(a => $"{a.AccountId}:{a.CorpName}:{a.SelfUser.DisplayName}"));
            WcEnterpriseSelectPanel.Visibility = Visibility.Visible;
            if (sig == _weComEnterpriseListSig && WcEnterpriseComboBox.Items.Count == live.Count)
            {
                return;
            }

            _weComEnterpriseListSig = sig;
            _isUpdatingWeComCombo = true;
            try
            {
                WcEnterpriseComboBox.Items.Clear();
                int selectedIdx = 0;
                for (int i = 0; i < live.Count; i++)
                {
                    var a = live[i];
                    WcEnterpriseComboBox.Items.Add(new ComboBoxItem
                    {
                        Content = $"{a.CorpName}（{a.SelfUser.DisplayName}）",
                        Tag = a.AccountId
                    });
                    if (!string.IsNullOrWhiteSpace(_selectedWeComAccountId) &&
                        string.Equals(a.AccountId, _selectedWeComAccountId, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i;
                    }
                }
                WcEnterpriseComboBox.SelectedIndex = selectedIdx;
                _selectedWeComAccountId = live[selectedIdx].AccountId;
            }
            finally
            {
                _isUpdatingWeComCombo = false;
            }
        }

        private async void WcEnterpriseComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            try
            {
                if (_isUpdatingWeComCombo) return;
                if (WcEnterpriseComboBox.SelectedItem is ComboBoxItem item && item.Tag is string accId)
                {
                    _selectedWeComAccountId = accId;
                    await DetectBothLocalLoginsAsync(allowHeavyRefresh: false);
                }
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM", $"切换企微企业下拉检测异常：{ex.Message}");
            }
        }

        private void RefreshOrgBanner()
        {
            var cfg = AppServices.ZhimeiConnector.Config;
            bool hasOrg = cfg.HasValidOrgLicense;
            OrgNameText.Text = $"所属机构：{(string.IsNullOrWhiteSpace(cfg.OrgName) ? "未配置" : cfg.OrgName)}";
            OrgLicenseMetaText.Text = hasOrg
                ? $"机构授权：{ConnectorConfigService.MaskSecret(cfg.OrgLicense)}"
                : "警告：编译配置 build_config.ini 未写入有效的 OrgLicense，请联系技术支持重新打包！";
            OrgServerEndpointText.Text = string.IsNullOrWhiteSpace(cfg.ImWsUrl) ? "-" : cfg.ImWsUrl;

            OrgBannerBorder.BorderBrush = (Brush)Application.Current.Resources[
                hasOrg ? "BrandSoftBorderBrush" : "DangerBorderBrush"];
        }

        private void RefreshAllCards()
        {
            var im = AppServices.ZhimeiConnector;
            RefreshOrgBanner();
            RelaunchAdminButton.Visibility = AppServices.WeChat4Sync.LastSyncNeedsAdmin ? Visibility.Visible : Visibility.Collapsed;

            // Overall Header Status
            bool anyRunning = im.WeChat.State == ImConnectorState.Running || im.WeCom.State == ImConnectorState.Running;
            bool anyBlocked = im.WeChat.State == ImConnectorState.AuthBlocked || im.WeCom.State == ImConnectorState.AuthBlocked;
            OverallStatusText.Text = im.SummaryStateText;
            OverallStatusDot.Fill = (Brush)Application.Current.Resources[
                anyRunning ? "SuccessTextBrush" : (anyBlocked ? "DangerTextBrush" : "BrandPrimaryBrush")];
            OverallStatusBadge.Background = (Brush)Application.Current.Resources[
                anyRunning ? "SuccessBgBrush" : (anyBlocked ? "DangerBgBrush" : "BrandSoftBgBrush")];
            OverallStatusText.Foreground = (Brush)Application.Current.Resources[
                anyRunning ? "SuccessTextBrush" : (anyBlocked ? "DangerTextBrush" : "BrandPrimaryBrush")];

            RefreshWeChatIdentityCard();
            RefreshWeComIdentityCard();

            RefreshChannelLicenseSection(
                channel: im.WeChat,
                loggedIn: _detectedWx?.Found == true,
                isBusy: _wxBusy,
                uiError: _wxUiError,
                stateBadge: WxStateBadge,
                stateDot: WxStateDot,
                stateText: WxStateText,
                startStopButton: WxStartStopButton,
                inputPanel: WxInputPanel,
                inputBox: WxLicenseInputBox,
                activateButton: WxActivateButton,
                boundPanel: WxBoundPanel,
                boundKeyText: WxBoundKeyText,
                boundAccountText: WxBoundAccountText,
                metricsText: WxMetricsText,
                syncNowButton: WxSyncNowButton,
                errorBorder: WxErrorBorder,
                errorText: WxErrorText);

            RefreshChannelLicenseSection(
                channel: im.WeCom,
                loggedIn: _detectedWc?.Found == true,
                isBusy: _wcBusy,
                uiError: _wcUiError,
                stateBadge: WcStateBadge,
                stateDot: WcStateDot,
                stateText: WcStateText,
                startStopButton: WcStartStopButton,
                inputPanel: WcInputPanel,
                inputBox: WcLicenseInputBox,
                activateButton: WcActivateButton,
                boundPanel: WcBoundPanel,
                boundKeyText: WcBoundKeyText,
                boundAccountText: WcBoundAccountText,
                metricsText: WcMetricsText,
                syncNowButton: WcSyncNowButton,
                errorBorder: WcErrorBorder,
                errorText: WcErrorText);
        }

        private void RefreshWeChatIdentityCard()
        {
            var detected = _detectedWx;
            var onlineDto = AppServices.WeChat4Sync.CurrentOnlineAccount;
            bool loggedIn = detected?.Found == true;

            SetOnlinePill(WxLoginBadge, WxLoginDot, WxLoginBadgeText, loggedIn);

            if (loggedIn && detected is not null)
            {
                string displayName = !string.IsNullOrWhiteSpace(detected.DisplayName)
                    ? detected.DisplayName
                    : (!string.IsNullOrWhiteSpace(onlineDto?.DisplayName) ? onlineDto.DisplayName : detected.ThirdPartyUserId);
                string alias = !string.IsNullOrWhiteSpace(detected.Alias)
                    ? detected.Alias
                    : (onlineDto?.Alias ?? string.Empty);
                string wxid = detected.ThirdPartyUserId;
                string initial = GetAvatarInitial(displayName, "微");

                WxAccountNameText.Text = displayName;

                if (!string.IsNullOrWhiteSpace(alias))
                {
                    WxAliasText.Text = $"微信号：{alias}";
                    WxAliasText.Visibility = Visibility.Visible;
                }
                else
                {
                    WxAliasText.Visibility = Visibility.Collapsed;
                }

                WxIdText.Text = $"wxid：{wxid}";
                WxIdText.Visibility = Visibility.Visible;

                WxAccountCardBorder.BorderBrush = (Brush)Application.Current.Resources["AppBorderBrush"];

                // Resolve avatar image (cached -> CurrentOnlineAccount.AvatarImage -> async local DB / HTTP hydration)
                ImageSource? avatar = null;
                if (_wxAvatarCache.TryGetValue(wxid, out var cached))
                {
                    avatar = cached;
                }
                else if (onlineDto?.AvatarImage is not null &&
                         (string.IsNullOrWhiteSpace(onlineDto.WechatId) ||
                          string.Equals(onlineDto.WechatId, wxid, StringComparison.OrdinalIgnoreCase)))
                {
                    avatar = onlineDto.AvatarImage;
                    _wxAvatarCache[wxid] = avatar;
                }

                ApplyAvatar(WxAvatarImage, WxAvatarInitialText, avatar, initial);
                if (avatar is null)
                {
                    string avatarUrl = !string.IsNullOrWhiteSpace(detected.AvatarUrl)
                        ? detected.AvatarUrl
                        : (onlineDto?.AvatarUrl ?? string.Empty);
                    EnsureWeChatAvatarHydrated(wxid, avatarUrl, detected.AvatarBytes);
                }
            }
            else
            {
                WxAccountNameText.Text = "未检测到个人微信登录";
                WxAliasText.Text = detected?.Message ?? "请先在电脑登录个人微信后再配置个人 License";
                WxAliasText.Visibility = Visibility.Visible;
                WxIdText.Visibility = Visibility.Collapsed;
                WxAccountCardBorder.BorderBrush = (Brush)Application.Current.Resources["AppBorderSubtleBrush"];
                ApplyAvatar(WxAvatarImage, WxAvatarInitialText, null, "微");
            }
        }

        private void RefreshWeComIdentityCard()
        {
            var detected = _detectedWc;
            bool loggedIn = detected?.Found == true;

            SetOnlinePill(WcLoginBadge, WcLoginDot, WcLoginBadgeText, loggedIn);

            if (loggedIn && detected is not null)
            {
                string corpName = detected.CorpName;
                string userName = detected.DisplayName;
                string accountId = detected.ThirdPartyUserId;

                string primaryTitle = !string.IsNullOrWhiteSpace(corpName) ? corpName : userName;
                string initial = GetAvatarInitial(primaryTitle, "企");

                WcCorpTitleText.Text = primaryTitle;

                string subLine = !string.IsNullOrWhiteSpace(corpName) ? userName : string.Empty;
                if (!string.IsNullOrWhiteSpace(detected.Phone))
                {
                    subLine = string.IsNullOrWhiteSpace(subLine)
                        ? detected.Phone
                        : $"{subLine} · {detected.Phone}";
                }
                if (!string.IsNullOrWhiteSpace(subLine))
                {
                    WcUserNameText.Text = subLine;
                    WcUserNameText.Visibility = Visibility.Visible;
                }
                else
                {
                    WcUserNameText.Visibility = Visibility.Collapsed;
                }

                WcAccountIdText.Text = $"企微 ID：{accountId}";
                WcAccountIdText.Visibility = Visibility.Visible;

                WcAccountCardBorder.BorderBrush = (Brush)Application.Current.Resources["AppBorderBrush"];

                _wcAvatarCache.TryGetValue(accountId, out var avatar);
                ApplyAvatar(WcAvatarImage, WcAvatarInitialText, avatar, initial);
                if (avatar is null)
                {
                    string avatarUrl = !string.IsNullOrWhiteSpace(detected.AvatarUrl)
                        ? detected.AvatarUrl
                        : detected.CorpLogoUrl;
                    if (!string.IsNullOrWhiteSpace(avatarUrl))
                    {
                        EnsureWeComAvatarHydrated(accountId, avatarUrl);
                    }
                }
            }
            else
            {
                WcCorpTitleText.Text = "未检测到企业微信登录";
                WcUserNameText.Text = detected?.Message ?? "请先在电脑登录企业微信后再配置个人 License";
                WcUserNameText.Visibility = Visibility.Visible;
                WcAccountIdText.Visibility = Visibility.Collapsed;
                WcAccountCardBorder.BorderBrush = (Brush)Application.Current.Resources["AppBorderSubtleBrush"];
                ApplyAvatar(WcAvatarImage, WcAvatarInitialText, null, "企");
            }
        }

        private void EnsureWeChatAvatarHydrated(string wxid, string avatarUrl, byte[]? prefetchedBytes)
        {
            if (string.IsNullOrWhiteSpace(wxid)) return;
            string key = "wx:" + wxid;
            if (!_hydratingAvatarKeys.Add(key)) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    byte[]? bytes = prefetchedBytes;
                    if (bytes is null or { Length: 0 })
                    {
                        var reader = AppServices.WeChat4Sync.ActiveReader;
                        if (reader is not null)
                        {
                            bytes = await reader.TryGetAvatarBytesAsync(wxid);
                        }
                    }
                    if (bytes is null or { Length: 0 } && !string.IsNullOrWhiteSpace(avatarUrl))
                    {
                        bytes = await AppServices.Backend.DownloadAvatarBytesAsync(avatarUrl);
                    }
                    if (bytes is null or { Length: 0 }) return;

                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        try
                        {
                            var img = await ChatImageHelper.BytesToBitmapImageAsync(bytes);
                            if (img is not null)
                            {
                                _wxAvatarCache[wxid] = img;
                                if (_detectedWx?.Found == true &&
                                    string.Equals(_detectedWx.ThirdPartyUserId, wxid, StringComparison.OrdinalIgnoreCase))
                                {
                                    ApplyAvatar(WxAvatarImage, WxAvatarInitialText, img, GetAvatarInitial(_detectedWx.DisplayName, "微"));
                                }
                            }
                        }
                        catch { }
                    });
                }
                catch { }
                finally
                {
                    DispatcherQueue.TryEnqueue(() => _hydratingAvatarKeys.Remove(key));
                }
            });
        }

        private void EnsureWeComAvatarHydrated(string accountId, string avatarUrl)
        {
            if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(avatarUrl)) return;
            string key = "wc:" + accountId;
            if (!_hydratingAvatarKeys.Add(key)) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    byte[]? bytes = await AppServices.Backend.DownloadAvatarBytesAsync(avatarUrl);
                    if (bytes is null or { Length: 0 }) return;

                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        try
                        {
                            var img = await ChatImageHelper.BytesToBitmapImageAsync(bytes);
                            if (img is not null)
                            {
                                _wcAvatarCache[accountId] = img;
                                if (_detectedWc?.Found == true &&
                                    string.Equals(_detectedWc.ThirdPartyUserId, accountId, StringComparison.OrdinalIgnoreCase))
                                {
                                    string title = !string.IsNullOrWhiteSpace(_detectedWc.CorpName) ? _detectedWc.CorpName : _detectedWc.DisplayName;
                                    ApplyAvatar(WcAvatarImage, WcAvatarInitialText, img, GetAvatarInitial(title, "企"));
                                }
                            }
                        }
                        catch { }
                    });
                }
                catch { }
                finally
                {
                    DispatcherQueue.TryEnqueue(() => _hydratingAvatarKeys.Remove(key));
                }
            });
        }

        private static void SetOnlinePill(Border badge, Microsoft.UI.Xaml.Shapes.Ellipse dot, TextBlock label, bool online)
        {
            badge.Background = (Brush)Application.Current.Resources[online ? "SuccessBgBrush" : "AppInputBgBrush"];
            dot.Fill = (Brush)Application.Current.Resources[online ? "SuccessTextBrush" : "TextMutedBrush"];
            label.Foreground = (Brush)Application.Current.Resources[online ? "SuccessTextBrush" : "TextSecondaryBrush"];
            label.Text = online ? "在线" : "未登录";
        }

        private static void ApplyAvatar(Image imgControl, TextBlock initialControl, ImageSource? img, string initial)
        {
            if (!string.Equals(initialControl.Text, initial, StringComparison.Ordinal))
            {
                initialControl.Text = initial;
            }
            if (img is not null)
            {
                if (!ReferenceEquals(imgControl.Source, img)) imgControl.Source = img;
                imgControl.Visibility = Visibility.Visible;
                initialControl.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (imgControl.Source is not null) imgControl.Source = null;
                imgControl.Visibility = Visibility.Collapsed;
                initialControl.Visibility = Visibility.Visible;
            }
        }

        private static string GetAvatarInitial(string? name, string fallback)
        {
            string trimmed = (name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed)) return fallback;
            return trimmed[..1].ToUpperInvariant();
        }

        private void RefreshChannelLicenseSection(
            ZhimeiPlatformChannel channel,
            bool loggedIn,
            bool isBusy,
            string uiError,
            Border stateBadge,
            Microsoft.UI.Xaml.Shapes.Ellipse stateDot,
            TextBlock stateText,
            Button startStopButton,
            StackPanel inputPanel,
            TextBox inputBox,
            Button activateButton,
            StackPanel boundPanel,
            TextBlock boundKeyText,
            TextBlock boundAccountText,
            TextBlock metricsText,
            Button syncNowButton,
            Border errorBorder,
            TextBlock errorText)
        {
            var slot = channel.Slot;
            bool configured = slot.IsConfigured;
            bool hasOrg = channel.Config.HasValidOrgLicense;

            // 1. Channel State Pill & Start/Stop Button
            string pillText = configured ? channel.StateText : "未配置";
            string fgKey = channel.State switch
            {
                ImConnectorState.Running => "SuccessTextBrush",
                ImConnectorState.AuthBlocked => "DangerTextBrush",
                ImConnectorState.Connecting or ImConnectorState.Authenticating or ImConnectorState.Reconnecting or ImConnectorState.CheckingAccount => "BrandPrimaryBrush",
                _ => "TextSecondaryBrush"
            };
            string bgKey = channel.State switch
            {
                ImConnectorState.Running => "SuccessBgBrush",
                ImConnectorState.AuthBlocked => "DangerBgBrush",
                ImConnectorState.Connecting or ImConnectorState.Authenticating or ImConnectorState.Reconnecting or ImConnectorState.CheckingAccount => "BrandSoftBgBrush",
                _ => "AppInputBgBrush"
            };
            stateText.Text = pillText;
            stateText.Foreground = (Brush)Application.Current.Resources[fgKey];
            stateDot.Fill = (Brush)Application.Current.Resources[channel.State == ImConnectorState.Stopped && !configured ? "TextMutedBrush" : fgKey];
            stateBadge.Background = (Brush)Application.Current.Resources[bgKey];

            startStopButton.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
            startStopButton.Content = channel.IsRunning ? "停止" : "启动";
            startStopButton.IsEnabled = !isBusy && (channel.IsRunning || (loggedIn && hasOrg));

            // 2. Input Panel vs Bound Panel
            inputPanel.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
            boundPanel.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;

            if (!configured)
            {
                bool canConfigure = loggedIn && hasOrg && !isBusy;
                inputBox.IsEnabled = canConfigure;
                activateButton.IsEnabled = canConfigure;
                activateButton.Content = isBusy ? "校验中..." : "校验并启用";
                if (channel.Platform == "wechat_work")
                {
                    WcEnterpriseComboBox.IsEnabled = canConfigure;
                }
            }
            else
            {
                boundKeyText.Text = ConnectorConfigService.MaskSecret(slot.PersonalLicense);
                string displayAcct = !string.IsNullOrWhiteSpace(channel.BoundAccountName)
                    ? channel.BoundAccountName
                    : (!string.IsNullOrWhiteSpace(slot.BoundDisplayName) ? slot.BoundDisplayName : slot.BoundAccountId);
                boundAccountText.Text = string.IsNullOrWhiteSpace(displayAcct) ? "等待识别" : displayAcct;
                if (channel.Platform == "wechat_work")
                {
                    string corpDisplay = !string.IsNullOrWhiteSpace(channel.BoundCorpName)
                        ? channel.BoundCorpName
                        : (!string.IsNullOrWhiteSpace(slot.BoundCorpName)
                            ? slot.BoundCorpName
                            : (AppServices.WeComSync.GetExactReaderForAccount(slot.BoundAccountId)?.SelfCorpName ?? "当前绑定企业"));
                    WcBoundCorpText.Text = corpDisplay;
                }

                string rtt = channel.LastPingRttMs >= 0 ? $"心跳 {channel.LastPingRttMs}ms" : "等待心跳";
                metricsText.Text = channel.State == ImConnectorState.Running
                    ? $"{rtt} · 上行 {channel.UpstreamSentCount} · 下行 {channel.DownlinkExecutedCount}"
                    : channel.StateText;
                syncNowButton.IsEnabled = channel.State == ImConnectorState.Running;
            }

            // 3. Inline Error Strip
            string effectiveErr = !string.IsNullOrWhiteSpace(uiError) ? uiError : channel.LastError;
            if (!string.IsNullOrWhiteSpace(effectiveErr))
            {
                errorText.Text = effectiveErr;
                errorBorder.Visibility = Visibility.Visible;
            }
            else
            {
                errorBorder.Visibility = Visibility.Collapsed;
            }
        }

        // ---- Activation & First-Time Binding Flow ----

        private async void WxActivateButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await HandleActivateSlotAsync("wechat", WxLicenseInputBox.Text);
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM", $"激活个微 License 异常：{ex.Message}");
            }
        }

        private async void WcActivateButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await HandleActivateSlotAsync("wechat_work", WcLicenseInputBox.Text);
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM", $"激活企微 License 异常：{ex.Message}");
            }
        }

        private async Task HandleActivateSlotAsync(string platform, string rawKey)
        {
            bool isWc = platform == "wechat_work";
            if (isWc ? _wcBusy : _wxBusy) return;

            if (isWc) _wcBusy = true; else _wxBusy = true;
            RefreshAllCards();

            try
            {
                string? preferredWeComId = isWc ? _selectedWeComAccountId : null;
                var pre = await AppServices.ZhimeiConnector.InspectLicenseForSlotAsync(platform, rawKey, preferredWeComId);
                if (!pre.Ok)
                {
                    SetCardValidationError(platform, pre.Message);
                    WorkbenchPage.Current?.ShowToast(pre.Message, isError: true);
                    return;
                }

                ClearCardValidationError(platform);

                if (pre.ActivatedImmediately)
                {
                    if (isWc) WcLicenseInputBox.Text = string.Empty;
                    else WxLicenseInputBox.Text = string.Empty;
                    WorkbenchPage.Current?.ShowToast(pre.Message);
                    RefreshWeComEnterprisePicker();
                    RefreshAllCards();
                    return;
                }

                if (pre.NeedsBindConfirmation && pre.LocalIdentity is not null)
                {
                    bool confirmed = await ShowFirstBindConfirmDialogAsync(pre);
                    if (!confirmed)
                    {
                        return;
                    }

                    var (ok, msg) = await AppServices.ZhimeiConnector.ConfirmBindAndStartSlotAsync(
                        platform,
                        pre.PersonalLicense,
                        pre.LocalIdentity);

                    if (!ok)
                    {
                        SetCardValidationError(platform, msg);
                        WorkbenchPage.Current?.ShowToast(msg, isError: true);
                        return;
                    }

                    if (isWc) WcLicenseInputBox.Text = string.Empty;
                    else WxLicenseInputBox.Text = string.Empty;
                    WorkbenchPage.Current?.ShowToast(msg);
                    RefreshWeComEnterprisePicker();
                    RefreshAllCards();
                }
            }
            catch (Exception ex)
            {
                string err = $"授权校验异常：{ex.Message}";
                SetCardValidationError(platform, err);
                WorkbenchPage.Current?.ShowToast(err, isError: true);
            }
            finally
            {
                if (isWc) _wcBusy = false; else _wxBusy = false;
                RefreshAllCards();
            }
        }

        private async Task<bool> ShowFirstBindConfirmDialogAsync(SlotPrecheckResult pre)
        {
            if (!AppServices.TryBeginModalDialog()) return false;
            try
            {
                string platLabel = pre.Platform == "wechat_work" ? "企业微信" : "个人微信";
                string orgLabel = !string.IsNullOrWhiteSpace(pre.ServerStatus?.OrgName)
                    ? pre.ServerStatus!.OrgName
                    : AppServices.ZhimeiConnector.Config.OrgName;
                var id = pre.LocalIdentity!;

                var content = new StackPanel { Spacing = 10, MinWidth = 360 };
                content.Children.Add(new TextBlock
                {
                    Text = "检测到该个人 License 尚未绑定任何账号，即将执行首次永久绑定：",
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap
                });

                var infoBox = new Border
                {
                    Padding = new Thickness(12, 10, 12, 10),
                    CornerRadius = new CornerRadius(8),
                    Background = (Brush)Application.Current.Resources["AppSurfaceAltBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["AppBorderBrush"],
                    BorderThickness = new Thickness(1)
                };
                var infoStack = new StackPanel { Spacing = 5 };
                infoStack.Children.Add(new TextBlock { Text = $"所属机构：{orgLabel}", FontSize = 12.5 });
                infoStack.Children.Add(new TextBlock { Text = $"绑定平台：{platLabel}", FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                if (pre.Platform == "wechat_work" && !string.IsNullOrWhiteSpace(id.CorpName))
                {
                    infoStack.Children.Add(new TextBlock { Text = $"绑定企业：{id.CorpName}", FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                }
                infoStack.Children.Add(new TextBlock { Text = $"目标账号：{id.DisplayName}", FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                if (pre.Platform != "wechat_work" && !string.IsNullOrWhiteSpace(id.Alias))
                {
                    infoStack.Children.Add(new TextBlock { Text = $"微信号：{id.Alias}", FontSize = 12 });
                }
                infoStack.Children.Add(new TextBlock
                {
                    Text = $"{(pre.Platform == "wechat_work" ? "企微 ID" : "wxid")}：{id.ThirdPartyUserId}",
                    FontSize = 12,
                    FontFamily = new FontFamily("Consolas")
                });
                infoStack.Children.Add(new TextBlock { Text = $"个人 License：{ConnectorConfigService.MaskSecret(pre.PersonalLicense)}", FontSize = 12, FontFamily = new FontFamily("Consolas") });
                infoBox.Child = infoStack;
                content.Children.Add(infoBox);

                var warnBox = new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(8),
                    Background = (Brush)Application.Current.Resources["DangerBgBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["DangerBorderBrush"],
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = pre.Platform == "wechat_work"
                            ? "注意：每个企业微信个人 License 仅可唯一绑定 1 个指定企业空间，确认绑定后不可修改或解绑。"
                            : "注意：每个个人 License 仅可唯一绑定一个个人微信账号，确认绑定后不可修改或解绑。",
                        FontSize = 11.5,
                        Foreground = (Brush)Application.Current.Resources["DangerTextBrush"],
                        TextWrapping = TextWrapping.Wrap
                    }
                };
                content.Children.Add(warnBox);

                var dlg = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    RequestedTheme = AppServices.Settings.CurrentElementTheme,
                    Title = $"确认永久绑定{platLabel}",
                    Content = content,
                    PrimaryButtonText = "确认绑定并启动",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary
                };

                var res = await dlg.ShowAsync();
                return res == ContentDialogResult.Primary;
            }
            finally
            {
                AppServices.EndModalDialog();
            }
        }

        private void SetCardValidationError(string platform, string message)
        {
            if (platform == "wechat_work") _wcUiError = message;
            else _wxUiError = message;
        }

        private void ClearCardValidationError(string platform)
        {
            if (platform == "wechat_work") _wcUiError = string.Empty;
            else _wxUiError = string.Empty;
        }

        // ---- Channel Controls ----

        private void WxStartStopButton_Click(object sender, RoutedEventArgs e) => ToggleChannel("wechat");
        private void WcStartStopButton_Click(object sender, RoutedEventArgs e) => ToggleChannel("wechat_work");

        private void ToggleChannel(string platform)
        {
            var ch = AppServices.ZhimeiConnector.GetChannel(platform);
            var slot = AppServices.ZhimeiConnector.Config.GetSlot(platform);
            if (ch.IsRunning)
            {
                slot.AutoStart = false;
                AppServices.ZhimeiConnector.Config.Save();
                ch.Stop("user_clicked_stop");
            }
            else
            {
                slot.AutoStart = true;
                AppServices.ZhimeiConnector.Config.Save();
                ch.Start();
            }
            RefreshAllCards();
        }

        private async void WxSyncNowButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await TriggerChannelSyncAsync("wechat");
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM", $"个微立即同步异常：{ex.Message}");
                WorkbenchPage.Current?.ShowToast($"同步失败：{ex.Message}", isError: true);
            }
        }

        private async void WcSyncNowButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await TriggerChannelSyncAsync("wechat_work");
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM", $"企微立即同步异常：{ex.Message}");
                WorkbenchPage.Current?.ShowToast($"同步失败：{ex.Message}", isError: true);
            }
        }

        private async Task TriggerChannelSyncAsync(string platform)
        {
            var (ok, msg) = await AppServices.ZhimeiConnector.GetChannel(platform).ManualTriggerFullSyncAsync();
            WorkbenchPage.Current?.ShowToast(ok ? $"✓ {msg}" : msg, isError: !ok);
        }

        private async void WxChangeLicenseButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await ConfirmClearSlotAsync("wechat");
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM", $"更换个微 License 异常：{ex.Message}");
                WorkbenchPage.Current?.ShowToast($"操作失败：{ex.Message}", isError: true);
            }
        }

        private async void WcChangeLicenseButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await ConfirmClearSlotAsync("wechat_work");
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM", $"更换企微 License 异常：{ex.Message}");
                WorkbenchPage.Current?.ShowToast($"操作失败：{ex.Message}", isError: true);
            }
        }

        private async Task ConfirmClearSlotAsync(string platform)
        {
            if (!AppServices.TryBeginModalDialog()) return;
            try
            {
                string platLabel = platform == "wechat_work" ? "企业微信" : "个人微信";
                var dlg = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    RequestedTheme = AppServices.Settings.CurrentElementTheme,
                    Title = $"更换本机{platLabel} License",
                    Content = $"确定停止当前{platLabel}通道并清除本机保存的个人 License 吗？\n\n注意：这仅清除本机配置以便填入新的个人 License，不会解除旧 License 在服务端已绑定的账号关系。",
                    PrimaryButtonText = "确认清除",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await dlg.ShowAsync() == ContentDialogResult.Primary)
                {
                    AppServices.ZhimeiConnector.ClearSlotLicense(platform);
                    ClearCardValidationError(platform);
                    WorkbenchPage.Current?.ShowToast($"已清除本机{platLabel} License 配置，可填入新的个人 License。");
                    RefreshWeComEnterprisePicker();
                    RefreshAllCards();
                }
            }
            finally
            {
                AppServices.EndModalDialog();
            }
        }

        // ---- Header Actions ----

        private void OpenLogsButton_Click(object sender, RoutedEventArgs e) =>
            _ = WorkbenchPage.Current?.OpenSettingsDialogAsync("logs");

        private async void RefreshDetectionButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (Client.Services.WeComDb.WeComPaths.GetPrimaryWXWorkPid() > 0)
                {
                    await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: true);
                }
                await DetectBothLocalLoginsAsync(allowHeavyRefresh: true);
                WorkbenchPage.Current?.ShowToast("已刷新本机微信与企业微信登录状态。");
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM", $"刷新登录状态检测异常：{ex.Message}");
                WorkbenchPage.Current?.ShowToast($"刷新检测失败：{ex.Message}", isError: true);
            }
        }

        private void MinimizeToTrayCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi) return;
            AppServices.ZhimeiConnector.Config.Local.MinimizeToTrayOnClose = MinimizeToTrayCheck.IsChecked == true;
            AppServices.ZhimeiConnector.Config.Save();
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
                WorkbenchPage.Current?.ShowToast($"管理员重启失败：{ex.Message}", isError: true);
            }
        }
    }
}
