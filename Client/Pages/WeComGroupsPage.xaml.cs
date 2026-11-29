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
        private readonly Dictionary<string, ImageSource> _groupAvatarCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ImageSource> _memberAvatarCache = new(StringComparer.OrdinalIgnoreCase);

        private List<WeComAccountSnapshot> _accounts = [];
        private WeComGroup? _selectedGroup;
        private PendingChatImage? _pendingChatImage;
        private CancellationTokenSource? _groupAvatarCts;
        private CancellationTokenSource? _memberAvatarCts;
        private bool _isMultiSelectMode;
        private bool _isLoading;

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
                SyncSelectedGroupAutoReplyUi();
            }
        }

        private void WeComGroupsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.WeComSync.AccountsUpdated -= OnWeComAccountsUpdated;
            AppServices.WeComSync.ImportedSelectionChanged -= OnImportedSelectionChanged;
            AppServices.GroupAutoReply.WeComGroupAutoReplyToggled -= OnWeComAutoReplyToggled;
            _groupAvatarCts?.Cancel();
            _groupAvatarCts?.Dispose();
            _groupAvatarCts = null;
            _memberAvatarCts?.Cancel();
            _memberAvatarCts?.Dispose();
            _memberAvatarCts = null;
        }

        private void OnThemeChanged(bool _)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                foreach (var row in _rows) row.NotifyVisualsChanged();
                SyncSelectedGroupAutoReplyUi();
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
                    _groupAvatarCache.TryGetValue(itemKey, out var cachedGroupAvatar);
                    var row = new WeComSidebarRow
                    {
                        IsCorpHeader = false,
                        ItemKey = itemKey,
                        CorpKey = corpKey,
                        CorpName = acc.CorpName,
                        Group = g,
                        IsActive = isSelected,
                        IsMultiSelectMode = _isMultiSelectMode,
                        IsChecked = _checkedItemKeys.Contains(itemKey),
                        AutoReplyEnabled = AppServices.GroupAutoReply.IsWeComGroupEnabled(acc.AccountId, g.ConversationId),
                        AvatarImage = cachedGroupAvatar
                    };
                    if (isSelected) activeRow = row;
                    _rows.Add(row);
                }
            }

            if (_rows.Count == 0)
            {
                if (!string.IsNullOrEmpty(q))
                {
                    EmptySidebarTitleText.Text = "未找到匹配企微群";
                    EmptySidebarText.Text = $"没有与「{q}」相关的群聊或企业，请更换关键词重试";
                }
                else
                {
                    EmptySidebarTitleText.Text = "暂无已导入企微群聊";
                    EmptySidebarText.Text = "点击上方「+」按企业勾选导入群聊，支持多企业切换与 AI 自动回复";
                }
            }
            EmptySidebarHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (_selectedGroup is not null)
            {
                string selKey = WeComSyncService.MakeGroupKey(_selectedGroup.OwnerAccountId, _selectedGroup.ConversationId);
                if (!importedKeys.Contains(selKey))
                {
                    ClearSelectedGroup();
                }
                else
                {
                    SyncSelectedGroupAutoReplyUi();
                }
            }

            if (activeRow is null && _selectedGroup is null)
            {
                var first = _rows.FirstOrDefault(r => !r.IsCorpHeader && r.Group is not null);
                if (first?.Group is not null) SelectGroup(first);
            }

            UpdateMultiSelectBarState();
            HydrateGroupRowAvatars();
        }

        private void HydrateGroupRowAvatars()
        {
            _groupAvatarCts?.Cancel();
            _groupAvatarCts?.Dispose();
            var cts = new CancellationTokenSource();
            _groupAvatarCts = cts;

            var targets = _rows.Where(r => !r.IsCorpHeader && r.Group is not null && r.AvatarImage is null).ToList();
            if (targets.Count == 0) return;

            _ = Task.Run(async () =>
            {
                using var gate = new SemaphoreSlim(4, 4);
                var tasks = targets.Select(async row =>
                {
                    await gate.WaitAsync(cts.Token);
                    try
                    {
                        if (cts.IsCancellationRequested || row.Group is null) return;
                        var reader = AppServices.WeComSync.GetReaderForAccount(row.Group.OwnerAccountId);
                        if (reader is null) return;

                        byte[]? bytes = await reader.TryGetGroupAvatarOrCollageBytesAsync(row.Group, cts.Token);
                        if (bytes is null || bytes.Length == 0 || cts.IsCancellationRequested) return;

                        DispatcherQueue.TryEnqueue(async () =>
                        {
                            if (cts.IsCancellationRequested || row.Group is null) return;
                            try
                            {
                                var bmp = await AvatarImageService.BytesToBitmapImageAsync(bytes);
                                if (bmp is null || cts.IsCancellationRequested) return;
                                _groupAvatarCache[row.ItemKey] = bmp;
                                row.AvatarImage = bmp;
                                if (_selectedGroup is not null &&
                                    string.Equals(_selectedGroup.OwnerAccountId, row.Group.OwnerAccountId, StringComparison.OrdinalIgnoreCase) &&
                                    string.Equals(_selectedGroup.ConversationId, row.Group.ConversationId, StringComparison.OrdinalIgnoreCase))
                                {
                                    ApplyDetailGroupAvatarVisual(bmp);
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

        private void ApplyDetailGroupAvatarVisual(ImageSource? avatar)
        {
            if (avatar is not null)
            {
                DetailAvatarImage.Source = avatar;
                DetailAvatarImage.Visibility = Visibility.Visible;
                DetailAvatarText.Visibility = Visibility.Collapsed;
            }
            else
            {
                DetailAvatarImage.Source = null;
                DetailAvatarImage.Visibility = Visibility.Collapsed;
                DetailAvatarText.Visibility = Visibility.Visible;
            }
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
            AutoReplyToggleButton.IsEnabled = false;
            DeleteGroupButton.IsEnabled = false;
            GroupHeaderActionsBar.Visibility = Visibility.Collapsed;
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
            ActiveGroupMeta.Text = $"{g.Members.Count} 人";
            ActiveGroupMeta.Visibility = Visibility.Visible;

            SendMessageButton.IsEnabled = true;
            UploadChatImageButton.IsEnabled = true;
            OpenInWeComButton.IsEnabled = true;
            SearchMessagesButton.IsEnabled = true;
            AutoReplyToggleButton.IsEnabled = true;
            DeleteGroupButton.IsEnabled = true;
            GroupHeaderActionsBar.Visibility = Visibility.Visible;

            EmptyDetailHint.Visibility = Visibility.Collapsed;
            DetailContentScroll.Visibility = Visibility.Visible;

            DetailAvatarText.Text = g.DisplayName.Length > 0 ? g.DisplayName[..1].ToUpperInvariant() : "群";
            ApplyDetailGroupAvatarVisual(row.AvatarImage ?? (_groupAvatarCache.TryGetValue(row.ItemKey, out var cachedAv) ? cachedAv : null));
            ProfileGroupNameText.Text = g.DisplayName;
            ProfileOwnerCorpText.Text = $"归属企业：{g.OwnerCorpName}";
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

            SyncSelectedGroupAutoReplyUi();
            RebuildMembersList();
            LoadGroupMessages(g);
        }

        private void SyncSelectedGroupAutoReplyUi()
        {
            foreach (var r in _rows)
            {
                if (!r.IsCorpHeader && r.Group is not null)
                {
                    r.AutoReplyEnabled = AppServices.GroupAutoReply.IsWeComGroupEnabled(
                        r.Group.OwnerAccountId, r.Group.ConversationId);
                }
            }

            if (_selectedGroup is null)
            {
                UpdateAutoReplyToggleVisual(false);
                return;
            }

            bool enabled = AppServices.GroupAutoReply.IsWeComGroupEnabled(
                _selectedGroup.OwnerAccountId, _selectedGroup.ConversationId);
            UpdateAutoReplyToggleVisual(enabled);
        }

        private void UpdateAutoReplyToggleVisual(bool enabled)
        {
            if (AutoReplyToggleButton is null) return;
            if (enabled)
            {
                AutoReplyToggleButton.Background = (Brush)Application.Current.Resources["SuccessBgBrush"];
                AutoReplyToggleButton.BorderBrush = (Brush)Application.Current.Resources["SuccessTextBrush"];
                AutoReplyToggleDot.Fill = (Brush)Application.Current.Resources["SuccessTextBrush"];
                AutoReplyToggleText.Foreground = (Brush)Application.Current.Resources["SuccessTextBrush"];
                AutoReplyToggleText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                AutoReplyToggleText.Text = "AI回复 开";
                ToolTipService.SetToolTip(AutoReplyToggleButton, "已开启本群 @我 AI 自动回复（点击关闭）");
            }
            else
            {
                AutoReplyToggleButton.Background = (Brush)Application.Current.Resources["ButtonBgBrush"];
                AutoReplyToggleButton.BorderBrush = (Brush)Application.Current.Resources["ButtonBorderBrush"];
                AutoReplyToggleDot.Fill = (Brush)Application.Current.Resources["TextMutedBrush"];
                AutoReplyToggleText.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
                AutoReplyToggleText.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
                AutoReplyToggleText.Text = "AI回复 关";
                ToolTipService.SetToolTip(AutoReplyToggleButton, "点击开启：开启后，群内有人 @我 时将自动切换企业并由本地 Agent 回复");
            }
        }

        private void OnWeComAutoReplyToggled(string key, bool enabled)
        {
            DispatcherQueue.TryEnqueue(SyncSelectedGroupAutoReplyUi);
        }

        private void AutoReplyToggleButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedGroup is null) return;
            bool cur = AppServices.GroupAutoReply.IsWeComGroupEnabled(
                _selectedGroup.OwnerAccountId, _selectedGroup.ConversationId);
            bool next = !cur;
            AppServices.GroupAutoReply.SetWeComGroupAutoReply(
                _selectedGroup.OwnerAccountId,
                _selectedGroup.ConversationId,
                _selectedGroup.DisplayName,
                next);
            SyncSelectedGroupAutoReplyUi();
            WorkbenchPage.Current?.ShowToast(next
                ? $"✓ 已开启企微群「{_selectedGroup.DisplayName}」AI 自动回复"
                : $"已关闭企微群「{_selectedGroup.DisplayName}」AI 自动回复");
        }

        private async void DeleteGroupButton_Click(object sender, RoutedEventArgs e)
        {
            var g = _selectedGroup;
            if (g is null || !AppServices.TryBeginModalDialog()) return;
            try
            {
                var confirm = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    RequestedTheme = AppServices.Settings.CurrentElementTheme,
                    Title = "确认移除企微群",
                    Content = $"确定要将企微群「{g.DisplayName}」（{g.OwnerCorpName}）从工作台列表移除吗？移除后将同时关闭该群的 AI 自动回复（不会删除企业微信原始数据）。",
                    PrimaryButtonText = "确认移除",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    PrimaryButtonStyle = (Style)Application.Current.Resources["DangerOutlineButtonStyle"]
                };

                var choice = await confirm.ShowAsync();
                if (choice != ContentDialogResult.Primary) return;

                string key = WeComSyncService.MakeGroupKey(g.OwnerAccountId, g.ConversationId);
                AppServices.WeComSync.RemoveImportedGroupKeys(new[] { key });
                RebuildRows();
                WorkbenchPage.Current?.ShowToast($"✓ 已移除企微群「{g.DisplayName}」");
            }
            catch (Exception ex)
            {
                WorkbenchPage.Current?.ShowToast($"移除企微群失败：{ex.Message}", isError: true);
            }
            finally
            {
                AppServices.EndModalDialog();
            }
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
                string mCacheKey = $"{_selectedGroup.OwnerAccountId}|{m.UserId}";
                _memberAvatarCache.TryGetValue(mCacheKey, out var cachedMemberImg);
                _members.Add(new WeComGroupMemberRow
                {
                    UserId = m.UserId,
                    DisplayName = m.DisplayName,
                    RoleText = isOwner ? "群主" : (m.IsAdmin ? "管理员" : string.Empty),
                    AvatarUrl = m.AvatarUrl,
                    AvatarImage = cachedMemberImg
                });
            }

            HydrateMemberAvatars(_selectedGroup);
        }

        private void HydrateMemberAvatars(WeComGroup group)
        {
            _memberAvatarCts?.Cancel();
            _memberAvatarCts?.Dispose();
            var cts = new CancellationTokenSource();
            _memberAvatarCts = cts;

            var reader = AppServices.WeComSync.GetReaderForAccount(group.OwnerAccountId);
            if (reader is null) return;

            var targets = _members.Where(m => m.AvatarImage is null).ToList();
            if (targets.Count == 0) return;

            string accountId = group.OwnerAccountId;
            string convId = group.ConversationId;

            _ = Task.Run(async () =>
            {
                using var gate = new SemaphoreSlim(4, 4);
                var tasks = targets.Select(async member =>
                {
                    await gate.WaitAsync(cts.Token);
                    try
                    {
                        if (cts.IsCancellationRequested) return;
                        byte[]? bytes = await reader.TryGetUserAvatarBytesAsync(member.UserId, member.AvatarUrl, null, cts.Token);
                        if (bytes is null || bytes.Length == 0 || cts.IsCancellationRequested) return;

                        DispatcherQueue.TryEnqueue(async () =>
                        {
                            if (cts.IsCancellationRequested) return;
                            try
                            {
                                var bmp = await AvatarImageService.BytesToBitmapImageAsync(bytes);
                                if (bmp is null || cts.IsCancellationRequested) return;
                                _memberAvatarCache[$"{accountId}|{member.UserId}"] = bmp;
                                member.AvatarImage = bmp;

                                if (_selectedGroup is not null &&
                                    string.Equals(_selectedGroup.ConversationId, convId, StringComparison.OrdinalIgnoreCase))
                                {
                                    foreach (var b in _messages)
                                    {
                                        if (!b.IsOutgoing && b.SenderAvatar is null &&
                                            string.Equals(b.SenderName, member.DisplayName, StringComparison.OrdinalIgnoreCase))
                                        {
                                            b.SenderAvatar = bmp;
                                        }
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
                ImageSource? senderAvatar = null;
                if (!m.IsOutgoing && !string.IsNullOrWhiteSpace(m.SenderId))
                {
                    _memberAvatarCache.TryGetValue($"{g.OwnerAccountId}|{m.SenderId}", out senderAvatar);
                }
                var item = new ChatBubbleItem
                {
                    Id = m.MessageId,
                    IsOutgoing = m.IsOutgoing,
                    SenderName = sender,
                    SenderInitial = sender.Length > 0 ? sender[..1].ToUpperInvariant() : "员",
                    SenderAvatar = senderAvatar,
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
                    if (string.IsNullOrWhiteSpace(item.Content) || item.Content == "[语音]")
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

        // ---- Bubble Context Menu & Image Viewer ----

        private void BubbleBorder_ContextRequested(UIElement sender, ContextRequestedEventArgs args) =>
            ChatPageSharedHelper.ShowBubbleContextMenu(
                sender,
                args,
                onTranscribeVoiceAsync: async item =>
                {
                    WorkbenchPage.Current?.ShowToast("正在将语音转为文字...");
                    string resultMsg = await ChatPageSharedHelper.TranscribeVoiceBubbleAsync(item, persistMergedContentAsync: null);
                    WorkbenchPage.Current?.ShowToast(resultMsg, isError: !resultMsg.StartsWith("✓", StringComparison.Ordinal));
                },
                onStatus: msg => WorkbenchPage.Current?.ShowToast(msg, isError: msg.StartsWith("复制失败", StringComparison.Ordinal)));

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
            string? path = Win32WindowHelper.PickImageFilePath(AppServices.MainWindowHandle);
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var img = await ChatImageHelper.TryLoadFromFileAsync(path);
                if (img is not null)
                {
                    SetPendingChatImage(img);
                    SendStatusText.Text = $"已附加图片「{img.DisplayName}」，按 Enter 或点发送将自动发送到企微群。";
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
            var target = _selectedGroup;
            if (target is null) return;
            string text = SendInputBox.Text.Trim();
            var pendingImg = _pendingChatImage;
            if (string.IsNullOrWhiteSpace(text) && pendingImg is null) return;

            SendMessageButton.IsEnabled = false;
            UploadChatImageButton.IsEnabled = false;
            SendStatusText.Text = $"正在通过 OCR 发送至企微群「{target.DisplayName}」...";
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
                    TargetId = target.ConversationId,
                    SearchKey = target.DisplayName,
                    DisplayName = target.DisplayName,
                    AccountId = target.OwnerAccountId,
                    CorpName = target.OwnerCorpName,
                    Text = text,
                    FilePaths = !string.IsNullOrWhiteSpace(tempFilePath) ? [tempFilePath] : [],
                    AtTargets = atList,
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
                    ClearPendingAt();
                    SendStatusText.Text = "已发送到企微群，正在同步群消息...";
                    await Task.Delay(!string.IsNullOrWhiteSpace(tempFilePath) ? 800 : 350);
                    await LoadAllAccountsAsync(forceRefresh: true);
                    if (_selectedGroup is not null) LoadGroupMessages(_selectedGroup);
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
                bool hasGrp = _selectedGroup is not null;
                SendMessageButton.IsEnabled = hasGrp;
                UploadChatImageButton.IsEnabled = hasGrp;
            }
        }
    }
}
