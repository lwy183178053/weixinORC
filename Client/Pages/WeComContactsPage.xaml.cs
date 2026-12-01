using System.Collections.ObjectModel;
using Client.Controls;
using Client.Dialogs;
using Client.Models;
using Client.Services;
using Client.Services.WeComDb;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;

namespace Client.Pages
{
    public sealed partial class WeComContactsPage : Page
    {
        private readonly ObservableCollection<WeComSidebarRow> _rows = [];
        private readonly ObservableCollection<ChatBubbleItem> _messages = [];
        private readonly HashSet<string> _collapsedCorps = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _checkedItemKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ImageSource> _contactAvatarCache = new(StringComparer.OrdinalIgnoreCase);

        private List<WeComAccountSnapshot> _accounts = [];
        private WeComUser? _selectedUser;
        private PendingChatImage? _pendingChatImage;
        private bool _isMultiSelectMode;
        private bool _isLoading;
        private CancellationTokenSource? _avatarCts;
        private CancellationTokenSource? _voiceTranscribeCts;

        public WeComContactsPage()
        {
            InitializeComponent();
            NavigationCacheMode = NavigationCacheMode.Required;
            ContactsListView.ItemsSource = _rows;
            MessagesListView.ItemsSource = _messages;
            _ = ThreePaneResizeController.Attach(
                RootThreePaneGrid,
                LeftPaneColumn, LeftPaneSplitter,
                CenterPaneColumn, RightPaneSplitter,
                RightPaneColumn,
                leftDefault: 268, leftMin: 220, leftMax: 420,
                centerMin: 450,
                rightDefault: 356, rightMin: 290, rightMax: 520);
            _ = ComposerResizeController.Attach(ChatStageGrid, ComposerRow, ComposerSplitter, minHeight: 120);
            Loaded += WeComContactsPage_Loaded;
            Unloaded += WeComContactsPage_Unloaded;
        }

        private async void WeComContactsPage_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                AppServices.Settings.ThemeChanged -= OnThemeChanged;
                AppServices.WeComSync.AccountsUpdated -= OnWeComAccountsUpdated;
                AppServices.WeComSync.ImportedSelectionChanged -= OnImportedSelectionChanged;
                AppServices.Settings.ThemeChanged += OnThemeChanged;
                AppServices.WeComSync.AccountsUpdated += OnWeComAccountsUpdated;
                AppServices.WeComSync.ImportedSelectionChanged += OnImportedSelectionChanged;

                if (_accounts.Count == 0)
                {
                    await LoadAllAccountsAsync(forceRefresh: false);
                }
                else
                {
                    RebuildRows();
                }
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("WECOM", $"企微联系人页面加载异常：{ex.Message}");
            }
        }

        private void WeComContactsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.WeComSync.AccountsUpdated -= OnWeComAccountsUpdated;
            AppServices.WeComSync.ImportedSelectionChanged -= OnImportedSelectionChanged;
            _avatarCts?.Cancel();
            _avatarCts?.Dispose();
            _avatarCts = null;
            _voiceTranscribeCts?.Cancel();
            _voiceTranscribeCts?.Dispose();
            _voiceTranscribeCts = null;
        }

        private void OnThemeChanged(bool _)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                foreach (var row in _rows) row.NotifyVisualsChanged();
            });
        }

        private void OnImportedSelectionChanged() => DispatcherQueue.TryEnqueue(RebuildRows);

        private void OnWeComAccountsUpdated()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _accounts = AppServices.WeComSync.LoadedAccounts.ToList();
                RebuildRows();
                if (_selectedUser is not null)
                {
                    LoadConversationMessages(_selectedUser);
                }
            });
        }

        private async Task LoadAllAccountsAsync(bool forceRefresh)
        {
            if (_isLoading) return;
            _isLoading = true;
            try
            {
                await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh);
                _accounts = AppServices.WeComSync.LoadedAccounts.ToList();
                RebuildRows();
            }
            catch (Exception ex)
            {
                WorkbenchPage.Current?.ShowToast($"同步企微失败：{ex.Message}", isError: true);
            }
            finally
            {
                _isLoading = false;
            }
        }

        private void RebuildRows()
        {
            string q = SearchBox.Text.Trim();
            var importedKeys = AppServices.WeComSync.GetImportedContactKeys();
            _rows.Clear();

            WeComSidebarRow? activeRow = null;

            foreach (var acc in _accounts)
            {
                IEnumerable<WeComUser> list = acc.Reader.Users
                    .Where(u => importedKeys.Contains(WeComSyncService.MakeContactKey(acc.AccountId, u.UserId)));

                if (!string.IsNullOrEmpty(q))
                {
                    list = list.Where(u =>
                        u.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        u.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        u.Remark.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        u.ExternalCorpName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        u.OwnerCorpName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        u.UserId.Contains(q, StringComparison.OrdinalIgnoreCase));
                }

                var filtered = list.ToList();
                if (filtered.Count == 0) continue;

                string corpKey = acc.AccountId;
                bool collapsed = _collapsedCorps.Contains(corpKey) && string.IsNullOrEmpty(q);

                _rows.Add(new WeComSidebarRow
                {
                    IsCorpHeader = true,
                    CorpKey = corpKey,
                    CorpName = acc.CorpName,
                    CorpItemCount = filtered.Count,
                    IsCollapsed = collapsed
                });

                if (collapsed) continue;

                foreach (var u in filtered)
                {
                    string itemKey = WeComSyncService.MakeContactKey(acc.AccountId, u.UserId);
                    bool isSelected = _selectedUser is not null &&
                                      string.Equals(_selectedUser.OwnerAccountId, u.OwnerAccountId, StringComparison.OrdinalIgnoreCase) &&
                                      string.Equals(_selectedUser.UserId, u.UserId, StringComparison.OrdinalIgnoreCase);
                    _contactAvatarCache.TryGetValue(itemKey, out var cachedAvatar);
                    var row = new WeComSidebarRow
                    {
                        IsCorpHeader = false,
                        ItemKey = itemKey,
                        CorpKey = corpKey,
                        CorpName = acc.CorpName,
                        User = u,
                        IsActive = isSelected,
                        IsMultiSelectMode = _isMultiSelectMode,
                        IsChecked = _checkedItemKeys.Contains(itemKey),
                        AvatarImage = cachedAvatar
                    };
                    if (isSelected) activeRow = row;
                    _rows.Add(row);
                }
            }

            if (_rows.Count == 0)
            {
                if (!string.IsNullOrEmpty(q))
                {
                    EmptySidebarTitleText.Text = "未找到匹配联系人";
                    EmptySidebarText.Text = $"没有与「{q}」相关的联系人或企业，请更换关键词重试";
                }
                else
                {
                    EmptySidebarTitleText.Text = "暂无已导入企微联系人";
                    EmptySidebarText.Text = "点击上方「+」按企业勾选导入联系人，导入后即可同步与发送消息";
                }
            }
            EmptySidebarHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (_selectedUser is not null)
            {
                string selKey = WeComSyncService.MakeContactKey(_selectedUser.OwnerAccountId, _selectedUser.UserId);
                if (!importedKeys.Contains(selKey))
                {
                    ClearSelectedContact();
                }
            }

            if (activeRow is null && _selectedUser is null)
            {
                var firstItem = _rows.FirstOrDefault(r => !r.IsCorpHeader && r.User is not null);
                if (firstItem?.User is not null)
                {
                    SelectContact(firstItem);
                }
            }

            UpdateMultiSelectBarState();
            HydrateRowAvatars();
        }

        private void ClearSelectedContact()
        {
            _selectedUser = null;
            _messages.Clear();
            ClearPendingChatImage();
            ActiveContactTitle.Text = "未选择联系人";
            ActiveCorpBadge.Visibility = Visibility.Collapsed;
            ActiveContactMeta.Text = string.Empty;
            ActiveContactMeta.Visibility = Visibility.Collapsed;
            SendMessageButton.IsEnabled = false;
            UploadChatImageButton.IsEnabled = false;
            OpenInWeComButton.IsEnabled = false;
            SearchMessagesButton.IsEnabled = false;
            EmptyChatHint.Visibility = Visibility.Visible;
            EmptyProfileHint.Visibility = Visibility.Visible;
            ProfileContentScroll.Visibility = Visibility.Collapsed;
        }

        private void HydrateRowAvatars()
        {
            _avatarCts?.Cancel();
            _avatarCts?.Dispose();
            var cts = new CancellationTokenSource();
            _avatarCts = cts;

            var targets = _rows.Where(r => !r.IsCorpHeader && r.User is not null && r.AvatarImage is null).ToList();
            if (targets.Count == 0) return;

            _ = Task.Run(async () =>
            {
                using var gate = new SemaphoreSlim(4, 4);
                var tasks = targets.Select(async row =>
                {
                    await gate.WaitAsync(cts.Token);
                    try
                    {
                        if (cts.IsCancellationRequested || row.User is null) return;
                        var reader = AppServices.WeComSync.GetReaderForAccount(row.User.OwnerAccountId);
                        if (reader is null) return;

                        byte[]? bytes = await reader.TryGetUserAvatarBytesAsync(
                            row.User.UserId, row.User.AvatarUrl, row.User.ConversationId, cts.Token);
                        if (bytes is null || bytes.Length == 0 || cts.IsCancellationRequested) return;

                        DispatcherQueue.TryEnqueue(async () =>
                        {
                            if (cts.IsCancellationRequested || row.User is null) return;
                            try
                            {
                                var bmp = await AvatarImageService.BytesToBitmapImageAsync(bytes);
                                if (bmp is null || cts.IsCancellationRequested) return;
                                _contactAvatarCache[row.ItemKey] = bmp;
                                row.AvatarImage = bmp;
                                if (_selectedUser is not null &&
                                    string.Equals(_selectedUser.OwnerAccountId, row.User.OwnerAccountId, StringComparison.OrdinalIgnoreCase) &&
                                    string.Equals(_selectedUser.UserId, row.User.UserId, StringComparison.OrdinalIgnoreCase))
                                {
                                    ProfileAvatarImage.Source = bmp;
                                    ProfileAvatarImage.Visibility = Visibility.Visible;
                                    ProfileAvatarInitial.Visibility = Visibility.Collapsed;
                                    foreach (var b in _messages)
                                    {
                                        if (!b.IsOutgoing && b.SenderAvatar is null) b.SenderAvatar = bmp;
                                    }
                                }
                            }
                            catch { }
                        });
                    }
                    catch { }
                    finally
                    {
                        gate.Release();
                    }
                });

                try { await Task.WhenAll(tasks); }
                catch { }
            }, cts.Token);
        }

        private async void AddWeComContactButton_Click(object sender, RoutedEventArgs e)
        {
            if (!AppServices.TryBeginModalDialog()) return;
            try
            {
                var dialog = new ImportWeComContactsDialog { XamlRoot = XamlRoot };
                await dialog.ShowAsync();
                if (dialog.ImportedSelectedTotal > 0)
                {
                    _accounts = AppServices.WeComSync.LoadedAccounts.ToList();
                    RebuildRows();
                    string toast = dialog.ImportedAddedCount > 0
                        ? $"✓ 已导入 {dialog.ImportedAddedCount} 位联系人"
                        : "所选联系人已在列表中";
                    WorkbenchPage.Current?.ShowToast(toast);
                }
            }
            catch (Exception ex)
            {
                WorkbenchPage.Current?.ShowToast($"打开导入弹窗失败：{ex.Message}", isError: true);
            }
            finally
            {
                AppServices.EndModalDialog();
            }
        }

        private async void SwitchWeComEnterpriseMenuItem_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if ((sender as FrameworkElement)?.DataContext is not WeComSidebarRow row || !row.IsCorpHeader) return;
                WorkbenchPage.Current?.ShowToast($"正在切换企业微信至「{row.CorpName}」...");
                var (ok, msg) = await AppServices.ImOutbound.SwitchWeComEnterpriseAsync(row.CorpName);
                WorkbenchPage.Current?.ShowToast(ok ? $"✓ {msg}" : msg, isError: !ok);
                if (ok)
                {
                    await LoadAllAccountsAsync(forceRefresh: true);
                }
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("WECOM", $"切换企业微信企业异常：{ex.Message}");
                WorkbenchPage.Current?.ShowToast($"切换企业失败：{ex.Message}", isError: true);
            }
        }

        private void MultiSelectContactsButton_Click(object sender, RoutedEventArgs e) => SetMultiSelectMode(!_isMultiSelectMode);
        private void ExitMultiSelectButton_Click(object sender, RoutedEventArgs e) => SetMultiSelectMode(false);

        private void SetMultiSelectMode(bool enabled)
        {
            _isMultiSelectMode = enabled;
            if (!enabled) _checkedItemKeys.Clear();
            ContactMultiSelectBar.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            MultiSelectContactsIcon.Foreground = (Brush)Application.Current.Resources[
                enabled ? "BrandPrimaryBrush" : "TextSecondaryBrush"];
            foreach (var row in _rows)
            {
                row.IsMultiSelectMode = enabled;
                if (!enabled) row.IsChecked = false;
            }
            UpdateMultiSelectBarState();
        }

        private void ContactRowCheckBox_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not WeComSidebarRow row || row.IsCorpHeader) return;
            if (row.IsChecked) _checkedItemKeys.Add(row.ItemKey);
            else _checkedItemKeys.Remove(row.ItemKey);
            UpdateMultiSelectBarState();
        }

        private void SelectAllContactsButton_Click(object sender, RoutedEventArgs e)
        {
            var items = _rows.Where(r => !r.IsCorpHeader).ToList();
            bool target = !(items.Count > 0 && items.All(r => _checkedItemKeys.Contains(r.ItemKey)));
            foreach (var r in items)
            {
                r.IsChecked = target;
                if (target) _checkedItemKeys.Add(r.ItemKey);
                else _checkedItemKeys.Remove(r.ItemKey);
            }
            UpdateMultiSelectBarState();
        }

        private void RemoveSelectedContactsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_checkedItemKeys.Count == 0) return;
            int removed = AppServices.WeComSync.RemoveImportedContactKeys(_checkedItemKeys.ToList());
            SetMultiSelectMode(false);
            RebuildRows();
            WorkbenchPage.Current?.ShowToast($"✓ 已移除 {removed} 位联系人");
        }

        private void MultiSelectRowMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is WeComSidebarRow row && !row.IsCorpHeader)
            {
                _checkedItemKeys.Add(row.ItemKey);
            }
            SetMultiSelectMode(true);
            foreach (var r in _rows.Where(x => !x.IsCorpHeader))
            {
                r.IsChecked = _checkedItemKeys.Contains(r.ItemKey);
            }
            UpdateMultiSelectBarState();
        }

        private void RemoveContactRowMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not WeComSidebarRow row || row.IsCorpHeader) return;
            AppServices.WeComSync.RemoveImportedContactKeys(new[] { row.ItemKey });
            RebuildRows();
            WorkbenchPage.Current?.ShowToast($"已移除「{row.DisplayName}」");
        }

        private void UpdateMultiSelectBarState()
        {
            int count = _checkedItemKeys.Count;
            SelectedContactsCountText.Text = $"已选 {count}";
            RemoveSelectedContactsButton.IsEnabled = count > 0;
        }

        private void ContactsListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not WeComSidebarRow row) return;
            if (row.IsCorpHeader)
            {
                if (_collapsedCorps.Contains(row.CorpKey)) _collapsedCorps.Remove(row.CorpKey);
                else _collapsedCorps.Add(row.CorpKey);
                RebuildRows();
                return;
            }
            if (_isMultiSelectMode)
            {
                row.IsChecked = !row.IsChecked;
                if (row.IsChecked) _checkedItemKeys.Add(row.ItemKey);
                else _checkedItemKeys.Remove(row.ItemKey);
                UpdateMultiSelectBarState();
                return;
            }
            SelectContact(row);
        }

        private void SelectContact(WeComSidebarRow row)
        {
            if (row.User is null) return;
            foreach (var r in _rows) r.IsActive = ReferenceEquals(r, row);
            _selectedUser = row.User;
            ClearPendingChatImage();
            SendStatusText.Text = string.Empty;

            var u = row.User;
            ActiveContactTitle.Text = u.DisplayName;
            ActiveCorpBadgeText.Text = u.OwnerCorpName;
            ActiveCorpBadge.Visibility = Visibility.Visible;
            ActiveContactMeta.Text = u.IsExternal
                ? $"{(string.IsNullOrWhiteSpace(u.ExternalCorpName) ? "@微信" : u.ExternalCorpName)} · {u.UserId}"
                : $"内部同事 · {u.UserId}";
            ActiveContactMeta.Visibility = Visibility.Visible;

            SendMessageButton.IsEnabled = true;
            UploadChatImageButton.IsEnabled = true;
            OpenInWeComButton.IsEnabled = true;
            SearchMessagesButton.IsEnabled = true;

            EmptyProfileHint.Visibility = Visibility.Collapsed;
            ProfileContentScroll.Visibility = Visibility.Visible;

            ProfileNameText.Text = u.DisplayName;
            ProfileTypeText.Text = u.IsExternal ? "外部客户" : "内部同事";
            ProfileHeaderCorpText.Text = $"归属企业：{u.OwnerCorpName}";
            string companyDisplay = string.Join(" · ", new[] { u.ExternalCorpName, u.Position }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (string.IsNullOrWhiteSpace(companyDisplay)) companyDisplay = u.IsExternal ? "@微信" : u.OwnerCorpName;
            ProfileHeaderCompanyText.Text = $"对方企业：{companyDisplay}";
            ProfileAvatarInitial.Text = row.AvatarInitial;
            if (row.AvatarImage is not null)
            {
                ProfileAvatarImage.Source = row.AvatarImage;
                ProfileAvatarImage.Visibility = Visibility.Visible;
                ProfileAvatarInitial.Visibility = Visibility.Collapsed;
            }
            else
            {
                ProfileAvatarImage.Source = null;
                ProfileAvatarImage.Visibility = Visibility.Collapsed;
                ProfileAvatarInitial.Visibility = Visibility.Visible;
            }

            ProfileOwnerCorpText.Text = u.OwnerCorpName;
            ProfileRemarkText.Text = string.Join(" / ", new[] { u.Remark, u.Name, u.RealName }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            if (string.IsNullOrWhiteSpace(ProfileRemarkText.Text)) ProfileRemarkText.Text = "-";
            ProfileCompanyText.Text = companyDisplay;
            ProfilePhoneText.Text = string.Join(" / ", new[] { u.Phone, u.Email }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (string.IsNullOrWhiteSpace(ProfilePhoneText.Text)) ProfilePhoneText.Text = "-";
            ProfileDescText.Text = string.IsNullOrWhiteSpace(u.Description) ? "-" : u.Description;

            LoadConversationMessages(u);
        }

        private void LoadConversationMessages(WeComUser u)
        {
            _messages.Clear();
            var reader = AppServices.WeComSync.GetReaderForAccount(u.OwnerAccountId);
            if (reader is null)
            {
                EmptyChatHint.Visibility = Visibility.Visible;
                return;
            }

            string convId = !string.IsNullOrWhiteSpace(u.ConversationId)
                ? u.ConversationId
                : reader.BuildSingleConversationId(u.UserId);

            string contactKey = WeComSyncService.MakeContactKey(u.OwnerAccountId, u.UserId);
            _contactAvatarCache.TryGetValue(contactKey, out var contactAvatar);
            var savedTranscripts = AppServices.Backend.Store.LoadWeComVoiceTranscripts(u.OwnerAccountId, convId);

            var msgs = reader.ReadConversationMessages(convId, 200);
            foreach (var m in msgs)
            {
                var item = new ChatBubbleItem
                {
                    Id = m.MessageId,
                    IsOutgoing = m.IsOutgoing,
                    SenderName = m.IsOutgoing ? "我" : u.DisplayName,
                    SenderInitial = u.DisplayName.Length > 0 ? u.DisplayName[..1].ToUpperInvariant() : "客",
                    SenderAvatar = m.IsOutgoing ? null : contactAvatar,
                    Content = m.Content,
                    TimeLabel = m.SendTime > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(m.SendTime).ToLocalTime().ToString("MM-dd HH:mm")
                        : string.Empty
                };

                if (m.Kind == "image" && !string.IsNullOrWhiteSpace(m.LocalFilePath) && File.Exists(m.LocalFilePath))
                {
                    try
                    {
                        item.BubbleImageBytes = File.ReadAllBytes(m.LocalFilePath);
                        item.BubbleImage = new BitmapImage(new Uri(m.LocalFilePath));
                        item.Content = string.Empty;
                    }
                    catch { }
                }
                else if (m.Kind == "audio")
                {
                    if (!string.IsNullOrWhiteSpace(m.LocalFilePath) && File.Exists(m.LocalFilePath))
                    {
                        item.AudioUrl = m.LocalFilePath;
                    }
                    if (savedTranscripts.TryGetValue(m.MessageId, out string? savedTranscript) &&
                        !string.IsNullOrWhiteSpace(savedTranscript))
                    {
                        item.Content = savedTranscript;
                    }
                    else if (string.IsNullOrWhiteSpace(item.Content) || item.Content == "[语音]")
                    {
                        item.Content = "🎤 [语音]";
                    }
                }

                _messages.Add(item);
            }

            EmptyChatHint.Visibility = _messages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_messages.Count > 0)
            {
                MessagesListView.ScrollIntoView(_messages[^1]);
            }
        }

        // ---- Chat Header Actions: Open in WeCom / Search History / Refresh ----

        private async void OpenInWeComButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedUser is null) return;
            OpenInWeComButton.IsEnabled = false;
            try
            {
                var (ok, msg) = await AppServices.ImOutbound.OpenConversationAsync(
                    platform: ImPlatform.WeCom,
                    searchKey: !string.IsNullOrWhiteSpace(_selectedUser.Remark) ? _selectedUser.Remark : _selectedUser.DisplayName,
                    expectedDisplayName: _selectedUser.DisplayName,
                    isGroup: false,
                    targetCorpName: _selectedUser.OwnerCorpName);
                WorkbenchPage.Current?.ShowToast(ok ? $"✓ {msg}" : msg, isError: !ok);
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("WECOM", $"在企业微信打开会话异常：{ex.Message}");
                WorkbenchPage.Current?.ShowToast($"打开企业微信会话失败：{ex.Message}", isError: true);
            }
            finally
            {
                OpenInWeComButton.IsEnabled = _selectedUser is not null;
            }
        }

        private async void SearchMessagesButton_Click(object sender, RoutedEventArgs e)
        {
            var u = _selectedUser;
            if (u is null || !AppServices.TryBeginModalDialog()) return;
            try
            {
                var reader = AppServices.WeComSync.GetReaderForAccount(u.OwnerAccountId);
                string convId = !string.IsNullOrWhiteSpace(u.ConversationId)
                    ? u.ConversationId
                    : reader?.BuildSingleConversationId(u.UserId) ?? string.Empty;

                var allMsgs = reader?.ReadConversationMessages(convId, 2000) ?? [];
                var savedTranscripts = !string.IsNullOrWhiteSpace(convId)
                    ? await AppServices.Backend.LoadWeComVoiceTranscriptsAsync(u.OwnerAccountId, convId)
                    : [];
                var items = allMsgs.Select(m => new ChatHistorySearchItem
                {
                    Id = m.MessageId,
                    SenderName = m.IsOutgoing ? "我" : u.DisplayName,
                    IsOutgoing = m.IsOutgoing,
                    Content = m.Kind == "audio" &&
                              savedTranscripts.TryGetValue(m.MessageId, out string? savedText) &&
                              !string.IsNullOrWhiteSpace(savedText)
                        ? savedText
                        : (m.Content ?? string.Empty),
                    ImageUrl = m.Kind == "image" ? (m.LocalFilePath ?? string.Empty) : string.Empty,
                    LocalTime = m.SendTime > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(m.SendTime).ToLocalTime().DateTime
                        : DateTime.MinValue
                });

                var dialog = new ChatHistorySearchDialog(u.DisplayName, items) { XamlRoot = XamlRoot };
                await dialog.ShowAsync();
                if (dialog.SelectedJumpMessageId > 0)
                {
                    var match = _messages.FirstOrDefault(b => b.Id == dialog.SelectedJumpMessageId);
                    if (match is not null) MessagesListView.ScrollIntoView(match, ScrollIntoViewAlignment.Leading);
                }
            }
            catch (Exception ex)
            {
                WorkbenchPage.Current?.ShowToast($"查找记录失败：{ex.Message}", isError: true);
            }
            finally
            {
                AppServices.EndModalDialog();
            }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RebuildRows();

        // ---- Bubble Context Menu & Image Viewer ----

        private void BubbleBorder_ContextRequested(UIElement sender, ContextRequestedEventArgs args) =>
            ChatPageSharedHelper.ShowBubbleContextMenu(
                sender,
                args,
                onTranscribeVoiceAsync: TranscribeVoiceBubbleAsync,
                onStatus: msg =>
                {
                    SendStatusText.Text = msg;
                    WorkbenchPage.Current?.ShowToast(msg, isError: msg.StartsWith("复制失败", StringComparison.Ordinal));
                });

        private async Task TranscribeVoiceBubbleAsync(ChatBubbleItem item)
        {
            var user = _selectedUser;
            _voiceTranscribeCts ??= new CancellationTokenSource();
            var ct = _voiceTranscribeCts.Token;
            string convId = string.Empty;
            if (user is not null)
            {
                var reader = AppServices.WeComSync.GetReaderForAccount(user.OwnerAccountId);
                convId = !string.IsNullOrWhiteSpace(user.ConversationId)
                    ? user.ConversationId
                    : reader?.BuildSingleConversationId(user.UserId) ?? string.Empty;
            }

            SendStatusText.Text = "正在将语音转为文字...";
            WorkbenchPage.Current?.ShowToast("正在将语音转为文字...");
            string resultMsg = await ChatPageSharedHelper.TranscribeVoiceBubbleAsync(
                item,
                user is not null && !string.IsNullOrWhiteSpace(convId)
                    ? async mergedContent =>
                    {
                        var saveRes = await AppServices.Backend.SaveWeComVoiceTranscriptAsync(
                            user.OwnerAccountId, convId, item.Id, mergedContent, CancellationToken.None);
                        return saveRes.IsSuccess
                            ? (true, string.Empty)
                            : (false, saveRes.ErrorMessage);
                    }
                    : null,
                DispatcherQueue,
                ct);
            if (ct.IsCancellationRequested) return;
            if (_selectedUser?.OwnerAccountId == user?.OwnerAccountId &&
                string.Equals(_selectedUser?.UserId, user?.UserId, StringComparison.Ordinal))
            {
                SendStatusText.Text = resultMsg;
            }
            WorkbenchPage.Current?.ShowToast(resultMsg, isError: !resultMsg.StartsWith("✓", StringComparison.Ordinal));
        }

        private void BubbleImage_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not ChatBubbleItem item) return;
            if (item.BubbleImageBytes is { Length: > 0 })
            {
                ImageViewerWindow.ShowImage(item.BubbleImageBytes, $"{_selectedUser?.DisplayName ?? "企微"} · 图片");
            }
        }

        // ---- Image Attachment & Direct Send ----

        private async void UploadChatImageButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedUser is null) return;
            string? path = Win32WindowHelper.PickImageFilePath(AppServices.MainWindowHandle);
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var img = await ChatImageHelper.TryLoadFromFileAsync(path);
                if (img is not null)
                {
                    SetPendingChatImage(img);
                    SendStatusText.Text = $"已附加图片「{img.DisplayName}」，按 Enter 或点发送将自动发送到企业微信。";
                }
                else
                {
                    SendStatusText.Text = "读取图片失败，请选择 PNG / JPG / WebP 格式。";
                }
            }
            catch (Exception ex)
            {
                SendStatusText.Text = $"加载图片异常：{ex.Message}";
            }
        }

        private async void SendInputBox_Paste(object sender, TextControlPasteEventArgs e)
        {
            try
            {
                var img = await ChatImageHelper.TryLoadFromClipboardAsync();
                if (img is not null)
                {
                    e.Handled = true;
                    SetPendingChatImage(img);
                }
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("WECOM", $"剪贴板粘贴图片异常：{ex.Message}");
            }
        }

        private void SetPendingChatImage(PendingChatImage img)
        {
            _pendingChatImage = img;
            PendingChatImagePreview.Source = img.Preview;
            PendingChatImageNameText.Text = img.DisplayName;
            PendingChatImageBar.Visibility = Visibility.Visible;
        }

        private void ClearPendingChatImage_Click(object sender, RoutedEventArgs e) => ClearPendingChatImage();

        private void ClearPendingChatImage()
        {
            _pendingChatImage = null;
            PendingChatImagePreview.Source = null;
            PendingChatImageNameText.Text = string.Empty;
            PendingChatImageBar.Visibility = Visibility.Collapsed;
        }

        private void SendInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                bool shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
                if (!shiftDown)
                {
                    e.Handled = true;
                    _ = SendCurrentDraftAsync();
                }
            }
        }

        private void SendMessageButton_Click(object sender, RoutedEventArgs e) => _ = SendCurrentDraftAsync();

        private async Task SendCurrentDraftAsync()
        {
            var target = _selectedUser;
            if (target is null) return;
            string text = SendInputBox.Text.Trim();
            var pendingImg = _pendingChatImage;
            if (string.IsNullOrWhiteSpace(text) && pendingImg is null) return;

            SendMessageButton.IsEnabled = false;
            UploadChatImageButton.IsEnabled = false;
            SendStatusText.Text = $"正在通过 OCR 发送至企业微信「{target.DisplayName}」...";
            string? tempFilePath = null;
            try
            {
                if (pendingImg is { Bytes.Length: > 0 })
                {
                    string ext = ChatImageHelper.DetectMimeType(pendingImg.Bytes) switch
                    {
                        "image/png" => ".png",
                        "image/gif" => ".gif",
                        "image/webp" => ".webp",
                        _ => ".jpg"
                    };
                    tempFilePath = Path.Combine(Path.GetTempPath(), $"wecom_send_{Guid.NewGuid():N}{ext}");
                    await File.WriteAllBytesAsync(tempFilePath, pendingImg.Bytes);
                }

                var reader = AppServices.WeComSync.GetReaderForAccount(target.OwnerAccountId);
                string convId = !string.IsNullOrWhiteSpace(target.ConversationId)
                    ? target.ConversationId
                    : reader?.BuildSingleConversationId(target.UserId) ?? string.Empty;

                var sendRes = await AppServices.ImOutbound.SendAsync(new ImOutboundRequest
                {
                    Platform = ImPlatform.WeCom,
                    IsGroup = false,
                    TargetId = !string.IsNullOrWhiteSpace(convId) ? convId : target.UserId,
                    SearchKey = !string.IsNullOrWhiteSpace(target.Remark) ? target.Remark : target.DisplayName,
                    DisplayName = target.DisplayName,
                    AccountId = target.OwnerAccountId,
                    CorpName = target.OwnerCorpName,
                    Text = text,
                    FilePaths = !string.IsNullOrWhiteSpace(tempFilePath) ? [tempFilePath] : [],
                    AutoSend = true,
                    VerifyWal = true,
                    CallerTag = "UI-WECOM"
                });
                bool ok = sendRes.Success;
                string msg = sendRes.Message;

                WorkbenchPage.Current?.ShowToast(ok ? $"✓ {msg}" : msg, isError: !ok);
                if (ok)
                {
                    SendInputBox.Text = string.Empty;
                    ClearPendingChatImage();
                    SendStatusText.Text = "已发送到企业微信，正在同步消息...";
                    await Task.Delay(!string.IsNullOrWhiteSpace(tempFilePath) ? 800 : 350);
                    await LoadAllAccountsAsync(forceRefresh: true);
                    if (_selectedUser is not null) LoadConversationMessages(_selectedUser);
                    SendStatusText.Text = string.Empty;
                }
                else
                {
                    SendStatusText.Text = msg;
                }
            }
            catch (Exception ex)
            {
                SendStatusText.Text = $"发送失败：{ex.Message}";
                WorkbenchPage.Current?.ShowToast($"发送失败：{ex.Message}", isError: true);
            }
            finally
            {
                if (tempFilePath is not null)
                {
                    try { File.Delete(tempFilePath); } catch { }
                }
                bool hasUser = _selectedUser is not null;
                SendMessageButton.IsEnabled = hasUser;
                UploadChatImageButton.IsEnabled = hasUser;
            }
        }
    }
}
