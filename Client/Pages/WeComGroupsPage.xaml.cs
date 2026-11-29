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
    public sealed partial class WeComGroupsPage : Page
    {
        private readonly ObservableCollection<WeComSidebarRow> _rows = [];
        private readonly ObservableCollection<ChatBubbleItem> _messages = [];
        private readonly ObservableCollection<WeComGroupMemberRow> _members = [];
        private readonly HashSet<string> _collapsedCorps = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _checkedItemKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _pendingAtNames = [];

        private List<WeComAccountSnapshot> _accounts = [];
        private WeComGroup? _selectedGroup;
        private PendingChatImage? _pendingChatImage;
        private bool _isMultiSelectMode;
        private bool _isLoading;
        private bool _updatingAutoReplyToggle;

        public WeComGroupsPage()
        {
            InitializeComponent();
            NavigationCacheMode = NavigationCacheMode.Required;
            GroupsListView.ItemsSource = _rows;
            MessagesListView.ItemsSource = _messages;
            MembersListView.ItemsSource = _members;
            _ = ThreePaneResizeController.Attach(
                RootThreePaneGrid,
                LeftPaneColumn, LeftPaneSplitter,
                CenterPaneColumn, RightPaneSplitter,
                RightPaneColumn,
                leftDefault: 268, leftMin: 220, leftMax: 420,
                centerMin: 450,
                rightDefault: 356, rightMin: 290, rightMax: 520);
            _ = ComposerResizeController.Attach(ChatStageGrid, ComposerRow, ComposerSplitter, minHeight: 120);
            Loaded += WeComGroupsPage_Loaded;
            Unloaded += WeComGroupsPage_Unloaded;
        }

        private async void WeComGroupsPage_Loaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.WeComSync.AccountsUpdated -= OnWeComAccountsUpdated;
            AppServices.WeComSync.ImportedSelectionChanged -= OnImportedSelectionChanged;
            AppServices.GroupAutoReply.WeComGroupAutoReplyToggled -= OnWeComAutoReplyToggled;
            AppServices.Settings.ThemeChanged += OnThemeChanged;
            AppServices.WeComSync.AccountsUpdated += OnWeComAccountsUpdated;
            AppServices.WeComSync.ImportedSelectionChanged += OnImportedSelectionChanged;
            AppServices.GroupAutoReply.WeComGroupAutoReplyToggled += OnWeComAutoReplyToggled;

            if (_accounts.Count == 0)
            {
                await LoadAllAccountsAsync(forceRefresh: false);
            }
            else
            {
                RebuildRows();
            }
        }

        private void WeComGroupsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.WeComSync.AccountsUpdated -= OnWeComAccountsUpdated;
            AppServices.WeComSync.ImportedSelectionChanged -= OnImportedSelectionChanged;
            AppServices.GroupAutoReply.WeComGroupAutoReplyToggled -= OnWeComAutoReplyToggled;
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
                if (_selectedGroup is not null)
                {
                    LoadGroupMessages(_selectedGroup);
                }
            });
        }

        private async Task LoadAllAccountsAsync(bool forceRefresh)
        {
            if (_isLoading) return;
            _isLoading = true;
            ReloadChatButton.IsEnabled = false;
            try
            {
                await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh);
                _accounts = AppServices.WeComSync.LoadedAccounts.ToList();
                RebuildRows();
            }
            catch (Exception ex)
            {
                WorkbenchPage.Current?.ShowToast($"同步企微群聊失败：{ex.Message}", isError: true);
            }
            finally
            {
                _isLoading = false;
                ReloadChatButton.IsEnabled = true;
            }
        }

        private void RebuildRows()
        {
            string q = SearchBox.Text.Trim();
            var importedKeys = AppServices.WeComSync.GetImportedGroupKeys();
            _rows.Clear();

            WeComSidebarRow? activeRow = null;

            foreach (var acc in _accounts)
            {
                IEnumerable<WeComGroup> list = acc.Reader.Groups
                    .Where(g => importedKeys.Contains(WeComSyncService.MakeGroupKey(acc.AccountId, g.ConversationId)));

                if (!string.IsNullOrEmpty(q))
                {
                    list = list.Where(g =>
                        g.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        g.OwnerCorpName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        g.ConversationId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        g.Members.Any(m => m.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)));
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

                foreach (var g in filtered)
                {
                    string itemKey = WeComSyncService.MakeGroupKey(acc.AccountId, g.ConversationId);
                    bool isSelected = _selectedGroup is not null &&
                                      string.Equals(_selectedGroup.OwnerAccountId, g.OwnerAccountId, StringComparison.OrdinalIgnoreCase) &&
                                      string.Equals(_selectedGroup.ConversationId, g.ConversationId, StringComparison.OrdinalIgnoreCase);
                    var row = new WeComSidebarRow
                    {
                        IsCorpHeader = false,
                        ItemKey = itemKey,
                        CorpKey = corpKey,
                        CorpName = acc.CorpName,
                        Group = g,
                        IsActive = isSelected,
                        IsMultiSelectMode = _isMultiSelectMode,
                        IsChecked = _checkedItemKeys.Contains(itemKey)
                    };
                    if (isSelected) activeRow = row;
                    _rows.Add(row);
                }
            }

            EmptySidebarText.Text = !string.IsNullOrEmpty(q)
                ? $"未找到「{q}」"
                : "点上方「+」导入";
            EmptySidebarHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (_selectedGroup is not null)
            {
                string selKey = WeComSyncService.MakeGroupKey(_selectedGroup.OwnerAccountId, _selectedGroup.ConversationId);
                if (!importedKeys.Contains(selKey))
                {
                    ClearSelectedGroup();
                }
            }

            if (activeRow is null && _selectedGroup is null)
            {
                var first = _rows.FirstOrDefault(r => !r.IsCorpHeader && r.Group is not null);
                if (first?.Group is not null) SelectGroup(first);
            }

            UpdateMultiSelectBarState();
        }

        private void ClearSelectedGroup()
        {
            _selectedGroup = null;
            _messages.Clear();
            _members.Clear();
            ClearPendingChatImage();
            ClearPendingAt();
            ActiveGroupTitle.Text = "未选择群组";
            ActiveCorpBadge.Visibility = Visibility.Collapsed;
            ActiveGroupMeta.Text = string.Empty;
            ActiveGroupMeta.Visibility = Visibility.Collapsed;
            SendMessageButton.IsEnabled = false;
            UploadChatImageButton.IsEnabled = false;
            OpenInWeComButton.IsEnabled = false;
            SearchMessagesButton.IsEnabled = false;
            EmptyChatHint.Visibility = Visibility.Visible;
            EmptyDetailHint.Visibility = Visibility.Visible;
            DetailContentScroll.Visibility = Visibility.Collapsed;
        }

        private async void AddWeComGroupButton_Click(object sender, RoutedEventArgs e)
        {
            if (!AppServices.TryBeginModalDialog()) return;
            try
            {
                var dialog = new ImportWeComGroupsDialog { XamlRoot = XamlRoot };
                await dialog.ShowAsync();
                if (dialog.ImportedSelectedTotal > 0)
                {
                    _accounts = AppServices.WeComSync.LoadedAccounts.ToList();
                    RebuildRows();
                    string toast = dialog.ImportedAddedCount > 0
                        ? $"✓ 已导入 {dialog.ImportedAddedCount} 个群聊"
                        : "所选群聊已在列表中";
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
            if ((sender as FrameworkElement)?.DataContext is not WeComSidebarRow row || !row.IsCorpHeader) return;
            WorkbenchPage.Current?.ShowToast($"正在切换企业微信至「{row.CorpName}」...");
            var (ok, msg) = await AppServices.ImOutbound.SwitchWeComEnterpriseAsync(row.CorpName);
            WorkbenchPage.Current?.ShowToast(ok ? $"✓ {msg}" : msg, isError: !ok);
            if (ok)
            {
                await LoadAllAccountsAsync(forceRefresh: true);
            }
        }

        private void MultiSelectGroupsButton_Click(object sender, RoutedEventArgs e) => SetMultiSelectMode(!_isMultiSelectMode);
        private void ExitMultiSelectButton_Click(object sender, RoutedEventArgs e) => SetMultiSelectMode(false);

        private void SetMultiSelectMode(bool enabled)
        {
            _isMultiSelectMode = enabled;
            if (!enabled) _checkedItemKeys.Clear();
            GroupMultiSelectBar.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            MultiSelectGroupsIcon.Foreground = (Brush)Application.Current.Resources[
                enabled ? "BrandPrimaryBrush" : "TextSecondaryBrush"];
            foreach (var row in _rows)
            {
                row.IsMultiSelectMode = enabled;
                if (!enabled) row.IsChecked = false;
            }
            UpdateMultiSelectBarState();
        }

        private void GroupRowCheckBox_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not WeComSidebarRow row || row.IsCorpHeader) return;
            if (row.IsChecked) _checkedItemKeys.Add(row.ItemKey);
            else _checkedItemKeys.Remove(row.ItemKey);
            UpdateMultiSelectBarState();
        }

        private void SelectAllGroupsButton_Click(object sender, RoutedEventArgs e)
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

        private void RemoveSelectedGroupsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_checkedItemKeys.Count == 0) return;
            int removed = AppServices.WeComSync.RemoveImportedGroupKeys(_checkedItemKeys.ToList());
            SetMultiSelectMode(false);
            RebuildRows();
            WorkbenchPage.Current?.ShowToast($"✓ 已移除 {removed} 个群聊");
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

        private void RemoveGroupRowMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not WeComSidebarRow row || row.IsCorpHeader) return;
            AppServices.WeComSync.RemoveImportedGroupKeys(new[] { row.ItemKey });
            RebuildRows();
            WorkbenchPage.Current?.ShowToast($"已移除群聊「{row.DisplayName}」");
        }

        private void UpdateMultiSelectBarState()
        {
            int count = _checkedItemKeys.Count;
            SelectedGroupsCountText.Text = $"已选 {count}";
            RemoveSelectedGroupsButton.IsEnabled = count > 0;
        }

        private void GroupsListView_ItemClick(object sender, ItemClickEventArgs e)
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
            SelectGroup(row);
        }

        private void SelectGroup(WeComSidebarRow row)
        {
            if (row.Group is null) return;
            foreach (var r in _rows) r.IsActive = ReferenceEquals(r, row);
            _selectedGroup = row.Group;
            ClearPendingChatImage();
            ClearPendingAt();
            SendStatusText.Text = string.Empty;

            var g = row.Group;
            ActiveGroupTitle.Text = g.DisplayName;
            ActiveCorpBadgeText.Text = g.OwnerCorpName;
            ActiveCorpBadge.Visibility = Visibility.Visible;
            ActiveGroupMeta.Text = $"{g.Members.Count} 人 · {g.ConversationId}";
            ActiveGroupMeta.Visibility = Visibility.Visible;

            SendMessageButton.IsEnabled = true;
            UploadChatImageButton.IsEnabled = true;
            OpenInWeComButton.IsEnabled = true;
            SearchMessagesButton.IsEnabled = true;

            EmptyDetailHint.Visibility = Visibility.Collapsed;
            DetailContentScroll.Visibility = Visibility.Visible;

            DetailAvatarText.Text = g.DisplayName.Length > 0 ? g.DisplayName[..1].ToUpperInvariant() : "群";
            ProfileGroupNameText.Text = g.DisplayName;
            ProfileOwnerCorpText.Text = $"归属企业：{g.OwnerCorpName}";
            ProfileRoomIdText.Text = $"chat_room_id: {g.ConversationId}";
            ProfileStatsText.Text = $"成员人数：{g.Members.Count} 人 · 本地消息 {g.MessageCount} 条";

            if (!string.IsNullOrWhiteSpace(g.Announcement))
            {
                AnnouncementText.Text = g.Announcement;
                AnnouncementCard.Visibility = Visibility.Visible;
            }
            else
            {
                AnnouncementCard.Visibility = Visibility.Collapsed;
            }

            SyncSelectedGroupAutoReplyToggle();
            RebuildMembersList();
            LoadGroupMessages(g);
        }

        private void SyncSelectedGroupAutoReplyToggle()
        {
            if (_selectedGroup is null) return;
            bool enabled = AppServices.GroupAutoReply.IsWeComGroupEnabled(_selectedGroup.OwnerAccountId, _selectedGroup.ConversationId);
            _updatingAutoReplyToggle = true;
            try
            {
                WeComGroupAutoReplyToggle.IsOn = enabled;
                WeComAutoReplyHintText.Text = enabled
                    ? "已开启：本群有人 @我 时将自动切换企业并回复"
                    : "开启后有人 @我 时由本地 Agent 自动回复";
            }
            finally
            {
                _updatingAutoReplyToggle = false;
            }
        }

        private void OnWeComAutoReplyToggled(string key, bool enabled)
        {
            DispatcherQueue.TryEnqueue(SyncSelectedGroupAutoReplyToggle);
        }

        private void WeComGroupAutoReplyToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_updatingAutoReplyToggle || _selectedGroup is null) return;
            bool target = WeComGroupAutoReplyToggle.IsOn;
            AppServices.GroupAutoReply.SetWeComGroupAutoReply(
                _selectedGroup.OwnerAccountId,
                _selectedGroup.ConversationId,
                _selectedGroup.DisplayName,
                target);
            WeComAutoReplyHintText.Text = target
                ? "已开启：本群有人 @我 时将自动切换企业并回复"
                : "开启后有人 @我 时由本地 Agent 自动回复";
            WorkbenchPage.Current?.ShowToast(target
                ? $"✓ 已为企微群「{_selectedGroup.DisplayName}」开启 AI 自动回复"
                : $"已关闭企微群「{_selectedGroup.DisplayName}」AI 自动回复");
        }

        private void RebuildMembersList()
        {
            _members.Clear();
            if (_selectedGroup is null)
            {
                MembersHeaderText.Text = "群成员 (0)";
                return;
            }

            string q = MemberSearchBox.Text.Trim();
            var list = _selectedGroup.Members.AsEnumerable();
            if (!string.IsNullOrEmpty(q))
            {
                list = list.Where(m =>
                    m.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    m.UserId.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            var items = list.ToList();
            MembersHeaderText.Text = $"群成员 ({items.Count}/{_selectedGroup.Members.Count})";

            foreach (var m in items)
            {
                bool isOwner = string.Equals(m.UserId, _selectedGroup.OwnerUserId, StringComparison.OrdinalIgnoreCase);
                _members.Add(new WeComGroupMemberRow
                {
                    UserId = m.UserId,
                    DisplayName = m.DisplayName,
                    SubText = m.UserId,
                    RoleText = isOwner ? "群主" : (m.IsAdmin ? "管理员" : string.Empty),
                    AvatarUrl = m.AvatarUrl
                });
            }
        }

        private void MembersListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not WeComGroupMemberRow member || string.IsNullOrWhiteSpace(member.DisplayName)) return;
            if (!_pendingAtNames.Any(n => string.Equals(n, member.DisplayName, StringComparison.OrdinalIgnoreCase)))
            {
                _pendingAtNames.Add(member.DisplayName);
                UpdatePendingAtBar();
            }
            SendInputBox.Focus(FocusState.Programmatic);
        }

        private void ClearPendingAt_Click(object sender, RoutedEventArgs e) => ClearPendingAt();

        private void ClearPendingAt()
        {
            _pendingAtNames.Clear();
            UpdatePendingAtBar();
        }

        private void UpdatePendingAtBar()
        {
            if (_pendingAtNames.Count == 0)
            {
                PendingAtBar.Visibility = Visibility.Collapsed;
                PendingAtText.Text = string.Empty;
            }
            else
            {
                PendingAtText.Text = "将真实 @：" + string.Join(" ", _pendingAtNames.Select(n => $"@{n}"));
                PendingAtBar.Visibility = Visibility.Visible;
            }
        }

        private void LoadGroupMessages(WeComGroup g)
        {
            _messages.Clear();
            var reader = AppServices.WeComSync.GetReaderForAccount(g.OwnerAccountId);
            if (reader is null)
            {
                EmptyChatHint.Visibility = Visibility.Visible;
                return;
            }

            var msgs = reader.ReadConversationMessages(g.ConversationId, 200);
            foreach (var m in msgs)
            {
                string sender = string.IsNullOrWhiteSpace(m.SenderName) ? m.SenderId : m.SenderName;
                var item = new ChatBubbleItem
                {
                    Id = m.MessageId,
                    IsOutgoing = m.IsOutgoing,
                    SenderName = sender,
                    SenderInitial = sender.Length > 0 ? sender[..1].ToUpperInvariant() : "员",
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
            if (_selectedGroup is null) return;
            OpenInWeComButton.IsEnabled = false;
            try
            {
                var (ok, msg) = await AppServices.ImOutbound.OpenConversationAsync(
                    platform: ImPlatform.WeCom,
                    searchKey: _selectedGroup.DisplayName,
                    expectedDisplayName: _selectedGroup.DisplayName,
                    isGroup: true,
                    targetCorpName: _selectedGroup.OwnerCorpName);
                WorkbenchPage.Current?.ShowToast(ok ? $"✓ {msg}" : msg, isError: !ok);
            }
            finally
            {
                OpenInWeComButton.IsEnabled = _selectedGroup is not null;
            }
        }

        private async void SearchMessagesButton_Click(object sender, RoutedEventArgs e)
        {
            var g = _selectedGroup;
            if (g is null || !AppServices.TryBeginModalDialog()) return;
            try
            {
                var reader = AppServices.WeComSync.GetReaderForAccount(g.OwnerAccountId);
                var allMsgs = reader?.ReadConversationMessages(g.ConversationId, 2000) ?? [];
                var items = allMsgs.Select(m => new ChatHistorySearchItem
                {
                    Id = m.MessageId,
                    SenderName = m.IsOutgoing ? "我" : (string.IsNullOrWhiteSpace(m.SenderName) ? m.SenderId : m.SenderName),
                    IsOutgoing = m.IsOutgoing,
                    Content = m.Content ?? string.Empty,
                    ImageUrl = m.Kind == "image" ? (m.LocalFilePath ?? string.Empty) : string.Empty,
                    LocalTime = m.SendTime > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(m.SendTime).ToLocalTime().DateTime
                        : DateTime.MinValue
                });

                var dialog = new ChatHistorySearchDialog(g.DisplayName, items) { XamlRoot = XamlRoot };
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
        private void MemberSearchBox_TextChanged(object sender, TextChangedEventArgs e) => RebuildMembersList();

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            await LoadAllAccountsAsync(forceRefresh: true);
            if (_selectedGroup is not null) LoadGroupMessages(_selectedGroup);
        }

        // ---- Bubble Context Menu & Image Viewer ----

        private async void CopyMessageMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not ChatBubbleItem item) return;
            string status = await ChatPageSharedHelper.CopyBubbleToClipboardAsync(item);
            WorkbenchPage.Current?.ShowToast(status);
        }

        private void BubbleImage_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not ChatBubbleItem item) return;
            if (item.BubbleImageBytes is { Length: > 0 })
            {
                ImageViewerWindow.ShowImage(item.BubbleImageBytes, $"{_selectedGroup?.DisplayName ?? "企微群"} · 图片");
            }
        }

        // ---- Image Attachment & Direct Send ----

        private async void UploadChatImageButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedGroup is null) return;
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".webp");
            picker.FileTypeFilter.Add(".bmp");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, AppServices.MainWindowHandle);

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            var img = await ChatImageHelper.TryLoadFromFileAsync(file.Path);
            if (img is not null) SetPendingChatImage(img);
        }

        private async void SendInputBox_Paste(object sender, TextControlPasteEventArgs e)
        {
            var img = await ChatImageHelper.TryLoadFromClipboardAsync();
            if (img is not null)
            {
                e.Handled = true;
                SetPendingChatImage(img);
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
            if (_selectedGroup is null) return;
            string text = SendInputBox.Text.Trim();
            var pendingImg = _pendingChatImage;
            if (string.IsNullOrWhiteSpace(text) && pendingImg is null) return;

            SendMessageButton.IsEnabled = false;
            SendStatusText.Text = "正在发送...";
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

                var atList = _pendingAtNames.Count > 0 ? _pendingAtNames.ToList() : [];
                var sendRes = await AppServices.ImOutbound.SendAsync(new ImOutboundRequest
                {
                    Platform = ImPlatform.WeCom,
                    IsGroup = true,
                    TargetId = _selectedGroup.ConversationId,
                    SearchKey = _selectedGroup.DisplayName,
                    DisplayName = _selectedGroup.DisplayName,
                    AccountId = _selectedGroup.OwnerAccountId,
                    CorpName = _selectedGroup.OwnerCorpName,
                    Text = text,
                    FilePaths = !string.IsNullOrWhiteSpace(tempFilePath) ? [tempFilePath] : [],
                    AtTargets = atList,
                    AutoSend = true,
                    VerifyWal = true,
                    CallerTag = "UI-WECOM"
                });
                bool ok = sendRes.Success;
                string msg = sendRes.Message;

                SendStatusText.Text = ok ? string.Empty : msg;
                WorkbenchPage.Current?.ShowToast(ok ? $"✓ {msg}" : msg, isError: !ok);
                if (ok)
                {
                    SendInputBox.Text = string.Empty;
                    ClearPendingChatImage();
                    ClearPendingAt();
                    await LoadAllAccountsAsync(forceRefresh: true);
                    if (_selectedGroup is not null) LoadGroupMessages(_selectedGroup);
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
                SendMessageButton.IsEnabled = _selectedGroup is not null;
            }
        }
    }
}
