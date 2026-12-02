using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Client.Controls;
using Client.Dialogs;
using Client.Models;
using Client.Services;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace Client.Pages
{
    public sealed partial class GroupsPage : Page
    {
        private List<GroupDto> _allGroups = [];
        private List<GroupListRow> _filteredGroups = [];
        private readonly Dictionary<long, GroupListRow> _groupRowsById = [];
        private GroupDto? _selectedGroup;
        private readonly HashSet<long> _selectedGroupIds = [];
        private readonly ObservableCollection<ChatBubbleItem> _currentMessages = [];
        private readonly ObservableCollection<GroupMemberListRow> _currentMembers = [];
        private readonly List<GroupMemberListRow> _allCurrentMembers = [];
        private PendingChatImage? _pendingChatImage;
        private CancellationTokenSource? _chatImageHydrationCts;
        private CancellationTokenSource? _groupAvatarHydrationCts;
        private CancellationTokenSource? _memberAvatarHydrationCts;
        private CancellationTokenSource? _voiceTranscribeCts;
        private bool _hasLoadedOnce;
        private long _handledSyncRevision = -1;
        private int _unreadNewMessagesCount;
        private bool _isGroupMultiSelectMode;
        private long _nextOlderMessageCursor;
        private bool _isLoadingOlderMessages;

        public GroupsPage()
        {
            InitializeComponent();
            NavigationCacheMode = NavigationCacheMode.Required;
            MessagesListView.ItemsSource = _currentMessages;
            GroupMembersListView.ItemsSource = _currentMembers;
            _ = ThreePaneResizeController.Attach(
                RootThreePaneGrid,
                LeftPaneColumn, LeftPaneSplitter,
                CenterPaneColumn, RightPaneSplitter,
                RightPaneColumn,
                leftDefault: 268, leftMin: 220, leftMax: 420,
                centerMin: 450,
                rightDefault: 356, rightMin: 290, rightMax: 520);
            _ = ComposerResizeController.Attach(ChatStageGrid, ComposerRow, ComposerSplitter, minHeight: 120);
            Loaded += GroupsPage_Loaded;
            Unloaded += GroupsPage_Unloaded;
        }

        private void GroupsPage_Loaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnSettingsThemeChanged;
            AppServices.WeChat4Sync.SyncCompleted -= OnWeChatSyncCompleted;
            AppServices.WeChat4Sync.AccountsUpdated -= OnWeChatAccountsUpdated;
            AppServices.WeChat4Sync.SessionStatesUpdated -= OnWeChatSessionStatesUpdated;
            AppServices.Settings.ThemeChanged += OnSettingsThemeChanged;
            AppServices.WeChat4Sync.SyncCompleted += OnWeChatSyncCompleted;
            AppServices.WeChat4Sync.AccountsUpdated += OnWeChatAccountsUpdated;
            AppServices.WeChat4Sync.SessionStatesUpdated += OnWeChatSessionStatesUpdated;
            ApplyLiveSessionStatesToGroups();
            ChatPageSharedHelper.AttachScrollNearBottomWatcher(MessagesListView, ClearNewMessagesJumpHint);
        }

        private void GroupsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnSettingsThemeChanged;
            AppServices.WeChat4Sync.SyncCompleted -= OnWeChatSyncCompleted;
            AppServices.WeChat4Sync.AccountsUpdated -= OnWeChatAccountsUpdated;
            AppServices.WeChat4Sync.SessionStatesUpdated -= OnWeChatSessionStatesUpdated;
            _chatImageHydrationCts?.Cancel();
            _chatImageHydrationCts?.Dispose();
            _chatImageHydrationCts = null;
            _groupAvatarHydrationCts?.Cancel();
            _groupAvatarHydrationCts?.Dispose();
            _groupAvatarHydrationCts = null;
            _memberAvatarHydrationCts?.Cancel();
            _memberAvatarHydrationCts?.Dispose();
            _memberAvatarHydrationCts = null;
            _voiceTranscribeCts?.Cancel();
            _voiceTranscribeCts?.Dispose();
            _voiceTranscribeCts = null;
            StopLocalVoiceRecordingUi(cancelAudio: true);
        }

        private void OnWeChatSessionStatesUpdated()
        {
            DispatcherQueue.TryEnqueue(ApplyLiveSessionStatesToGroups);
        }

        private void ApplyLiveSessionStatesToGroups()
        {
            foreach (var g in _allGroups)
            {
                var st = AppServices.WeChat4Sync.GetSessionState(g.OwnerWxid, g.GroupKey);
                g.UnreadCount = st?.UnreadCount ?? 0;
                g.IsPinned = st?.IsPinned ?? false;
                g.IsHidden = st?.IsHidden ?? false;
                if (_groupRowsById.TryGetValue(g.Id, out var row))
                {
                    row.NotifySessionStateChanged();
                }
            }
        }

        private async void OpenGroupInWeChatButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedGroup is null) return;
            var target = _selectedGroup;
            OpenGroupInWeChatButton.IsEnabled = false;
            try
            {
                ShowDetailStatus($"正在电脑微信中定位并打开群聊「{target.DisplayName}」...");
                var (ok, msg) = await AppServices.ImOutbound.OpenConversationAsync(
                    ImPlatform.WeChat, target.DisplayName, target.DisplayName, isGroup: true);
                ShowDetailStatus(ok ? $"✓ {msg}" : msg, isError: !ok);
                if (ok && AppServices.Settings.Current.RpaAutoOcrRead)
                {
                    try
                    {
                        AppServices.WeChatOcrRead.EnqueueAutoRead(new WeChatOcrReadTrigger
                        {
                            SessionUsername = target.GroupKey,
                            DisplayName = target.DisplayName,
                            IsGroup = true,
                            TriggerSource = "ui_open",
                            ScenarioMask = 0b110
                        });
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                ShowDetailStatus($"打开微信群聊失败：{ex.Message}", isError: true);
            }
            finally
            {
                OpenGroupInWeChatButton.IsEnabled = _selectedGroup is not null;
            }
        }

        private void OnWeChatAccountsUpdated()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hasLoadedOnce)
                {
                    ApplyFilter(_selectedGroup?.Id, forceReloadDetail: false);
                }
                if (_selectedGroup is not null)
                {
                    UpdateSelectedGroupUi();
                }
            });
        }

        private void OnWeChatSyncCompleted(Client.Services.WeChat4Db.WeChat4SyncReport report)
        {
            if (report.GroupsCreated == 0 && report.GroupsUpdated == 0 && report.GroupMessagesInserted == 0 && report.AvatarsUploaded == 0)
                return;
            DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    _handledSyncRevision = AppServices.WeChat4Sync.SyncRevision;
                    await RefreshAfterSyncAsync();
                }
                catch { }
            });
        }

        private async Task RefreshAfterSyncAsync()
        {
            await LoadGroupsAsync(_selectedGroup?.Id, preserveCurrentDetail: true);
            if (_selectedGroup is not null)
            {
                await LoadGroupMembersAsync(_selectedGroup);
                await RefreshGroupMessagesIncrementallyAsync(_selectedGroup);
            }
        }

        private void OnSettingsThemeChanged(bool _)
        {
            ApplyLiveSessionStatesToGroups();
            foreach (var g in _filteredGroups) g.NotifyRowVisualsChanged();
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            try
            {
                if (!_hasLoadedOnce)
                {
                    _hasLoadedOnce = true;
                    _handledSyncRevision = AppServices.WeChat4Sync.SyncRevision;
                    long? lastId = AppServices.Settings.Current.LastSelectedGroupId > 0
                        ? AppServices.Settings.Current.LastSelectedGroupId
                        : null;
                    await LoadGroupsAsync(lastId);
                }
                else if (_handledSyncRevision != AppServices.WeChat4Sync.SyncRevision)
                {
                    _handledSyncRevision = AppServices.WeChat4Sync.SyncRevision;
                    await RefreshAfterSyncAsync();
                }
                else
                {
                    StartGroupAvatarHydration(_allGroups);
                }
            }
            catch (Exception ex) { AppServices.Logs.Error("UI", $"加载群组列表异常：{ex.Message}"); }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (GroupsListView is null) return;
            ApplyFilter(_selectedGroup?.Id, forceReloadDetail: false);
        }

        private async Task LoadGroupsAsync(long? selectId = null, bool preserveCurrentDetail = false)
        {
            try
            {
                var prevAvatars = _allGroups
                    .Where(g => g.GetAvatarImage() is not null && !string.IsNullOrWhiteSpace(g.AvatarUrl))
                    .ToDictionary(g => g.Id, g => (g.AvatarUrl, g.GetAvatarImage()!));

                var items = await AppServices.Backend.ListAllGroupsAsync(1000);
                foreach (var item in items)
                {
                    if (prevAvatars.TryGetValue(item.Id, out var cached) &&
                        string.Equals(cached.AvatarUrl, item.AvatarUrl, StringComparison.Ordinal))
                    {
                        item.SetAvatarImage(cached.Item2);
                    }
                }

                _allGroups = items;
                _groupRowsById.Clear();
                foreach (var g in _allGroups)
                {
                    _groupRowsById[g.Id] = new GroupListRow(g);
                }
                ApplyLiveSessionStatesToGroups();
                var validIds = _allGroups.Select(g => g.Id).ToHashSet();
                _selectedGroupIds.RemoveWhere(id => !validIds.Contains(id));
                ApplyFilter(selectId, forceReloadDetail: !preserveCurrentDetail);
                if (preserveCurrentDetail && _selectedGroup is not null)
                {
                    UpdateSelectedGroupUi();
                }
                StartGroupAvatarHydration(_allGroups);
            }
            catch (Exception ex)
            {
                ShowDetailStatus($"拉取群组列表失败：{ex.Message}", isError: true);
            }
        }

        private void StartGroupAvatarHydration(List<GroupDto> groups)
        {
            _groupAvatarHydrationCts?.Cancel();
            _groupAvatarHydrationCts?.Dispose();
            var cts = new CancellationTokenSource();
            _groupAvatarHydrationCts = cts;
            _ = ChatPageSharedHelper.HydrateAvatarsConcurrentlyAsync(
                groups,
                g => g.AvatarUrl,
                g => g.GetAvatarImage() is not null,
                (g, img) =>
                {
                    g.SetAvatarImage(img);
                    if (_groupRowsById.TryGetValue(g.Id, out var row))
                    {
                        row.NotifyAvatarChanged();
                    }
                    if (_selectedGroup?.Id == g.Id)
                    {
                        ApplyDetailGroupAvatarVisual(g);
                    }
                },
                DispatcherQueue,
                cts.Token,
                maxConcurrency: 4,
                logLabel: "群头像");
        }

        private void ApplyDetailGroupAvatarVisual(GroupDto g)
        {
            if (g.GetAvatarImage() is { } avatar)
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

        private void ApplyFilter(long? preferredSelectId = null, bool forceReloadDetail = false)
        {
            string activeWxid = AppServices.WeChat4Sync.ActiveOwnerWxid;
            IEnumerable<GroupDto> baseList = string.IsNullOrWhiteSpace(activeWxid)
                ? _allGroups
                : _allGroups.Where(g =>
                    string.IsNullOrWhiteSpace(g.OwnerWxid) ||
                    string.Equals(g.OwnerWxid, activeWxid, StringComparison.OrdinalIgnoreCase));

            string q = SearchBox.Text.Trim();
            IEnumerable<GroupDto> filtered = string.IsNullOrEmpty(q)
                ? baseList
                : baseList.Where(g =>
                    g.GroupName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    g.MembersText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    g.Note.Contains(q, StringComparison.OrdinalIgnoreCase));

            _filteredGroups = filtered
                .OrderByDescending(g => g.IsPinned)
                .Select(g => _groupRowsById.TryGetValue(g.Id, out var row) ? row : new GroupListRow(g))
                .ToList();

            GroupDto? nextSelected = null;
            if (_filteredGroups.Count > 0)
            {
                if (preferredSelectId.HasValue)
                {
                    nextSelected = _filteredGroups.FirstOrDefault(r => r.Id == preferredSelectId.Value)?.Group;
                }
                nextSelected ??= _selectedGroup is not null
                    ? _filteredGroups.FirstOrDefault(r => r.Id == _selectedGroup.Id)?.Group
                    : null;
                nextSelected ??= _filteredGroups[0].Group;
            }

            bool selectionChanged = _selectedGroup?.Id != nextSelected?.Id;
            _selectedGroup = nextSelected;

            SyncGroupRowStates();
            GroupsListView.ItemsSource = _filteredGroups;
            GroupsListView.Visibility = _filteredGroups.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (_filteredGroups.Count == 0)
            {
                if (!string.IsNullOrEmpty(q))
                {
                    EmptyListTitleText.Text = "未找到匹配群聊";
                    EmptyListSubText.Text = $"没有与「{q}」相关的群聊，请更换关键词重试";
                }
                else
                {
                    EmptyListTitleText.Text = "暂无已导入群聊";
                    EmptyListSubText.Text = "点击上方「+」从本地微信导入群聊，支持消息同步与 AI 自动回复";
                }
            }
            EmptyListHint.Visibility = _filteredGroups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateGroupMultiSelectSummary();

            if (selectionChanged || forceReloadDetail)
            {
                if (nextSelected is not null && _groupRowsById.TryGetValue(nextSelected.Id, out var selRow))
                {
                    GroupsListView.ScrollIntoView(selRow);
                }
                _ = ActivateSelectedGroupAsync(nextSelected);
            }
        }

        private void SyncGroupRowStates()
        {
            foreach (var row in _groupRowsById.Values)
            {
                row.IsSelectionMode = _isGroupMultiSelectMode;
                row.IsChecked = _isGroupMultiSelectMode && _selectedGroupIds.Contains(row.Id);
                row.IsSelectedRow = _selectedGroup?.Id == row.Id;
            }
        }

        private async void GroupsListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            try
            {
                if (e.ClickedItem is not GroupListRow row) return;
                var group = row.Group;

                if (_isGroupMultiSelectMode)
                {
                    if (!_selectedGroupIds.Add(group.Id))
                    {
                        _selectedGroupIds.Remove(group.Id);
                    }
                    row.IsChecked = _selectedGroupIds.Contains(group.Id);
                    UpdateGroupMultiSelectSummary();
                    return;
                }

                if (_selectedGroup?.Id == group.Id) return;
                _selectedGroup = group;
                SyncGroupRowStates();
                await ActivateSelectedGroupAsync(group);
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("UI", $"选择群聊切换异常：{ex.Message}");
            }
        }

        private async Task ActivateSelectedGroupAsync(GroupDto? selected)
        {
            ClearPendingChatImage();
            ClearNewMessagesJumpHint();
            if (MemberSearchBox is not null && !string.IsNullOrEmpty(MemberSearchBox.Text))
            {
                MemberSearchBox.Text = string.Empty;
            }
            UpdateSelectedGroupUi();

            if (selected is not null)
            {
                if (AppServices.Settings.Current.LastSelectedGroupId != selected.Id)
                {
                    AppServices.Settings.Current.LastSelectedGroupId = selected.Id;
                    AppServices.Settings.Save();
                }
                try
                {
                    await LoadGroupMembersAsync(selected);
                    await LoadGroupMessagesAsync(selected);
                }
                catch (Exception ex) { AppServices.Logs.Error("UI", $"加载群成员/群聊记录异常：{ex.Message}"); }
            }
            else
            {
                _allCurrentMembers.Clear();
                _currentMembers.Clear();
                _currentMessages.Clear();
                _nextOlderMessageCursor = 0;
                LoadOlderMessagesBar.Visibility = Visibility.Collapsed;
                EmptyChatTitle.Text = "暂无群聊记录";
                EmptyChatHint.Visibility = Visibility.Visible;
            }
        }

        private void SetGroupMultiSelectMode(bool enabled)
        {
            _isGroupMultiSelectMode = enabled;
            GroupMultiSelectBar.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            MultiSelectGroupsIcon.Foreground = (Brush)Application.Current.Resources[
                enabled ? "BrandPrimaryBrush" : "TextSecondaryBrush"];
            if (!enabled)
            {
                _selectedGroupIds.Clear();
            }
            SyncGroupRowStates();
            UpdateGroupMultiSelectSummary();
        }

        private void UpdateGroupMultiSelectSummary()
        {
            int selectedCount = _filteredGroups.Count(g => _selectedGroupIds.Contains(g.Id));
            SelectedGroupsCountText.Text = $"已选 {selectedCount}";
            DeleteSelectedGroupsButton.IsEnabled = selectedCount > 0;
            DeleteSelectedGroupsButton.Content = selectedCount > 0 ? $"删除({selectedCount})" : "删除";
            SelectAllGroupsButton.Content = _filteredGroups.Count > 0 && selectedCount == _filteredGroups.Count
                ? "全不选"
                : "全选";
        }

        private void MultiSelectGroupsButton_Click(object sender, RoutedEventArgs e) =>
            SetGroupMultiSelectMode(!_isGroupMultiSelectMode);

        private void ExitGroupMultiSelectButton_Click(object sender, RoutedEventArgs e) =>
            SetGroupMultiSelectMode(false);

        private void SelectAllGroupsButton_Click(object sender, RoutedEventArgs e)
        {
            bool selectAll = _filteredGroups.Any(g => !_selectedGroupIds.Contains(g.Id));
            foreach (var g in _filteredGroups)
            {
                if (selectAll) _selectedGroupIds.Add(g.Id);
                else _selectedGroupIds.Remove(g.Id);
            }
            SyncGroupRowStates();
            UpdateGroupMultiSelectSummary();
        }

        private void GroupRowCheckBox_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox cb || cb.DataContext is not GroupListRow row) return;
            if (cb.IsChecked == true) _selectedGroupIds.Add(row.Id);
            else _selectedGroupIds.Remove(row.Id);
            row.IsChecked = cb.IsChecked == true;
            UpdateGroupMultiSelectSummary();
        }

        private void MultiSelectGroupRowMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not GroupListRow row) return;
            if (!_isGroupMultiSelectMode) SetGroupMultiSelectMode(true);
            _selectedGroupIds.Add(row.Id);
            SyncGroupRowStates();
            UpdateGroupMultiSelectSummary();
        }

        private async void DeleteGroupRowMenuItem_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if ((sender as FrameworkElement)?.DataContext is not GroupListRow row) return;
                await ConfirmAndDeleteGroupsAsync([row.Group]);
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("UI", $"删除群聊菜单操作异常：{ex.Message}");
            }
        }

        private async void DeleteSelectedGroupsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var targets = _filteredGroups.Where(r => _selectedGroupIds.Contains(r.Id)).Select(r => r.Group).ToList();
                if (targets.Count == 0) return;
                await ConfirmAndDeleteGroupsAsync(targets);
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("UI", $"批量删除群聊异常：{ex.Message}");
            }
        }

        private void UpdateSelectedGroupUi()
        {
            var g = _selectedGroup;
            bool hasGroup = g is not null;

            SendMessageButton.IsEnabled = hasGroup;
            UploadChatImageButton.IsEnabled = hasGroup;
            SendVoiceButton.IsEnabled = hasGroup;
            OpenGroupInWeChatButton.IsEnabled = hasGroup;
            SearchMessagesButton.IsEnabled = hasGroup;
            DeleteGroupButton.IsEnabled = hasGroup;
            GroupHeaderActionsBar.Visibility = hasGroup ? Visibility.Visible : Visibility.Collapsed;
            EmptyDetailHint.Visibility = hasGroup ? Visibility.Collapsed : Visibility.Visible;
            ProfileTabContainer.Visibility = hasGroup ? Visibility.Visible : Visibility.Collapsed;

            if (g is null)
            {
                ActiveGroupTitle.Text = "未选择群组";
                ActiveGroupMeta.Text = string.Empty;
                return;
            }

            ActiveGroupTitle.Text = g.DisplayTitleWithCount;
            ActiveGroupMeta.Text = string.IsNullOrWhiteSpace(g.Note)
                ? $"成员 {g.MemberCount} 人" + (!string.IsNullOrWhiteSpace(g.MyNickname) ? $" · 我在本群：{g.MyNickname}" : "")
                : g.Note;

            DetailAvatarText.Text = g.AvatarInitial;
            ApplyDetailGroupAvatarVisual(g);
            DetailHeaderNameText.Text = g.DisplayName;
            DetailHeaderCountText.Text = $"成员人数：{(g.MemberCount > 0 ? $"{g.MemberCount} 人" : "未填写")}";
            if (!string.IsNullOrWhiteSpace(g.MyNickname))
            {
                DetailHeaderKeyText.Text = $"我在本群：{g.MyNickname}";
                DetailHeaderKeyText.Visibility = Visibility.Visible;
            }
            else
            {
                DetailHeaderKeyText.Text = string.Empty;
                DetailHeaderKeyText.Visibility = Visibility.Collapsed;
            }
            ViewMembersText.Text = string.IsNullOrWhiteSpace(g.MembersText) ? "暂无已建档成员，待后台自动同步后将展示群成员。" : g.MembersText;

            if (!string.IsNullOrWhiteSpace(g.Announcement))
            {
                ViewGroupAnnouncementText.Text = g.Announcement;
                ViewAnnouncementCard.Visibility = Visibility.Visible;
            }
            else
            {
                ViewAnnouncementCard.Visibility = Visibility.Collapsed;
            }

            if (string.IsNullOrWhiteSpace(g.Note))
            {
                ViewGroupNoteText.Text = string.Empty;
                ViewGroupNoteCard.Visibility = Visibility.Collapsed;
            }
            else
            {
                ViewGroupNoteText.Text = g.Note;
                ViewGroupNoteCard.Visibility = Visibility.Visible;
            }
        }

        private async void DeleteGroupButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_selectedGroup is null) return;
                await ConfirmAndDeleteGroupsAsync([_selectedGroup]);
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("UI", $"删除当前群聊异常：{ex.Message}");
            }
        }

        private async Task ConfirmAndDeleteGroupsAsync(List<GroupDto> targets)
        {
            if (targets.Count == 0 || !AppServices.TryBeginModalDialog()) return;

            try
            {
                bool isBatch = targets.Count > 1;
                var confirm = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    RequestedTheme = AppThemeService.CurrentElementTheme,
                    Title = isBatch ? "确认批量删除群组" : "确认删除群组",
                    Content = isBatch
                        ? $"确定要删除已选中的 {targets.Count} 个群组及其全部群聊记录吗？删除后无法恢复。"
                        : $"确定要删除群组「{targets[0].DisplayName}」及其全部群聊记录吗？删除后无法恢复。",
                    PrimaryButtonText = isBatch ? $"确认删除 ({targets.Count})" : "确认删除",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    PrimaryButtonStyle = (Style)Application.Current.Resources["DangerOutlineButtonStyle"]
                };

                var choice = await confirm.ShowAsync();
                if (choice != ContentDialogResult.Primary) return;

                int deleted = 0;
                int failed = 0;
                string lastError = string.Empty;
                var deletedIds = new HashSet<long>();

                foreach (var target in targets)
                {
                    var res = await AppServices.Backend.DeleteGroupAsync(target.Id);
                    if (res.IsSuccess)
                    {
                        deleted++;
                        deletedIds.Add(target.Id);
                        _selectedGroupIds.Remove(target.Id);
                    }
                    else
                    {
                        failed++;
                        lastError = res.ErrorMessage;
                    }
                }

                if (_isGroupMultiSelectMode && deleted > 0)
                {
                    SetGroupMultiSelectMode(false);
                }

                long? keepId = _selectedGroup is not null && !deletedIds.Contains(_selectedGroup.Id)
                    ? _selectedGroup.Id
                    : null;

                await LoadGroupsAsync(keepId);

                if (_selectedGroup is not null)
                {
                    if (failed == 0)
                    {
                        ShowDetailStatus(isBatch
                            ? $"✓ 已批量删除 {deleted} 个群组。"
                            : $"已删除群组「{targets[0].DisplayName}」。");
                    }
                    else
                    {
                        ShowDetailStatus($"已删除 {deleted} 个群组，{failed} 个失败：{lastError}", isError: true);
                    }
                }
            }
            catch (Exception ex)
            {
                ShowDetailStatus($"删除异常：{ex.Message}", isError: true);
            }
            finally
            {
                AppServices.EndModalDialog();
            }
        }

        private async void AddGroupButton_Click(object sender, RoutedEventArgs e)
        {
            if (!AppServices.TryBeginModalDialog()) return;
            try
            {
                var dialog = new ImportWeChatGroupsDialog(_allGroups)
                {
                    XamlRoot = XamlRoot
                };
                await dialog.ShowAsync();

                if (dialog.CompletedReport is { } report)
                {
                    await LoadGroupsAsync(_selectedGroup?.Id);
                    if (_selectedGroup is not null)
                    {
                        await LoadGroupMessagesAsync(_selectedGroup);
                    }
                    ShowDetailStatus($"✓ 已导入微信群聊：新增 {report.GroupsCreated} 个 / 更新 {report.GroupsUpdated} 个，同步群消息 +{report.GroupMessagesInserted} 条。");
                }
            }
            catch (Exception ex)
            {
                ShowDetailStatus($"打开添加群聊弹窗失败：{ex.Message}", isError: true);
            }
            finally
            {
                AppServices.EndModalDialog();
            }
        }

        // ---- Group Members Loading, Avatar Hydration & Chat Sender Matching ----

        private async Task LoadGroupMembersAsync(GroupDto group)
        {
            var prevAvatars = _allCurrentMembers
                .Where(m => m.GroupId == group.Id && m.AvatarImage is not null && !string.IsNullOrWhiteSpace(m.AvatarUrl))
                .ToDictionary(m => m.Id, m => (m.AvatarUrl, m.AvatarImage!));

            var members = await AppServices.Backend.ListAllGroupMembersAsync(group.Id);
            if (_selectedGroup?.Id != group.Id) return;

            _allCurrentMembers.Clear();
            foreach (var m in members.AsEnumerable().Reverse())
            {
                var row = new GroupMemberListRow(m);
                if (prevAvatars.TryGetValue(m.Id, out var cached) &&
                    string.Equals(cached.AvatarUrl, m.AvatarUrl, StringComparison.Ordinal))
                {
                    row.AvatarImage = cached.Item2;
                }
                _allCurrentMembers.Add(row);
            }

            ApplyMembersFilter();
            if (_allCurrentMembers.Count > 0)
            {
                StartMemberAvatarHydration(_allCurrentMembers.ToList());
            }
        }

        private void MemberSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyMembersFilter();

        private void ApplyMembersFilter()
        {
            _currentMembers.Clear();
            string q = MemberSearchBox?.Text.Trim() ?? string.Empty;
            IEnumerable<GroupMemberListRow> list = _allCurrentMembers;
            if (!string.IsNullOrEmpty(q))
            {
                list = list.Where(r =>
                    r.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Member.GroupNickname.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Member.WechatRemark.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Member.WechatName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Member.WechatAccount.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            foreach (var m in list)
            {
                _currentMembers.Add(m);
            }

            bool hasAny = _allCurrentMembers.Count > 0;
            StructuredMembersHeaderText.Text = string.IsNullOrEmpty(q)
                ? $"群成员 ({_allCurrentMembers.Count})"
                : $"群成员 ({_currentMembers.Count}/{_allCurrentMembers.Count})";
            GroupMembersListView.Visibility = _currentMembers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            MembersTextFallbackCard.Visibility = _currentMembers.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            if (hasAny && _currentMembers.Count == 0 && !string.IsNullOrEmpty(q))
            {
                ViewMembersText.Text = $"未找到包含「{q}」的群成员。";
            }
            else if (!hasAny && _selectedGroup is not null)
            {
                ViewMembersText.Text = string.IsNullOrWhiteSpace(_selectedGroup.MembersText)
                    ? "暂无已建档成员，待后台自动同步后将展示群成员。"
                    : _selectedGroup.MembersText;
            }
        }

        private void StartMemberAvatarHydration(List<GroupMemberListRow> members)
        {
            _memberAvatarHydrationCts?.Cancel();
            _memberAvatarHydrationCts?.Dispose();
            var cts = new CancellationTokenSource();
            _memberAvatarHydrationCts = cts;
            _ = ChatPageSharedHelper.HydrateAvatarsConcurrentlyAsync(
                members,
                m => m.AvatarUrl,
                m => m.AvatarImage is not null,
                (m, img) =>
                {
                    m.AvatarImage = img;
                    ApplyMemberAvatarToMatchingBubbles(m.Member, img);
                },
                DispatcherQueue,
                cts.Token,
                maxConcurrency: 4,
                logLabel: "群成员头像");
        }

        private void ApplyMemberAvatarToMatchingBubbles(GroupMemberDto member, ImageSource avatar)
        {
            foreach (var bubble in _currentMessages)
            {
                if (bubble.IsOutgoing || bubble.SenderAvatar is not null) continue;
                if (IsMemberMatchingSender(member, bubble.SenderName))
                {
                    bubble.SenderAvatar = avatar;
                }
            }
        }

        private GroupMemberDto? MatchGroupMember(string senderName)
        {
            if (string.IsNullOrWhiteSpace(senderName) || _allCurrentMembers.Count == 0) return null;
            string s = senderName.Trim();

            // 1. Exact match
            foreach (var row in _allCurrentMembers)
            {
                var m = row.Member;
                if ((!string.IsNullOrWhiteSpace(m.GroupNickname) && m.GroupNickname.Equals(s, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(m.WechatRemark) && m.WechatRemark.Equals(s, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(m.WechatName) && m.WechatName.Equals(s, StringComparison.OrdinalIgnoreCase)))
                {
                    return m;
                }
            }

            // 2. Normalized / fuzzy prefix match (handles OCR punctuation & truncated ellipsis names)
            foreach (var row in _allCurrentMembers)
            {
                if (IsMemberMatchingSender(row.Member, s)) return row.Member;
            }
            return null;
        }

        private static bool IsMemberMatchingSender(GroupMemberDto m, string senderName)
        {
            string normSender = NormalizeNameForMatch(senderName);
            if (normSender.Length == 0) return false;

            string[] candidates = [m.GroupNickname, m.WechatRemark, m.WechatName];
            foreach (string raw in candidates)
            {
                string norm = NormalizeNameForMatch(raw);
                if (norm.Length == 0) continue;
                if (norm.Equals(normSender, StringComparison.OrdinalIgnoreCase)) return true;
                if (norm.Length >= 2 && normSender.StartsWith(norm, StringComparison.OrdinalIgnoreCase)) return true;
                if (normSender.Length >= 2 && norm.StartsWith(normSender, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static string NormalizeNameForMatch(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var sb = new System.Text.StringBuilder(raw.Length);
            foreach (char ch in raw.Trim())
            {
                if (char.IsLetterOrDigit(ch) || (ch >= 0x4E00 && ch <= 0x9FFF))
                {
                    sb.Append(char.ToLowerInvariant(ch));
                }
            }
            return sb.ToString();
        }

        private async void GroupMembersListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not GroupMemberListRow row || !AppServices.TryBeginModalDialog()) return;
            var m = row.Member;
            try
            {
                var panel = new StackPanel { Width = 360, Spacing = 10 };

                var headerGrid = new Grid { ColumnSpacing = 12 };
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var avatarBox = new Border
                {
                    Width = 54,
                    Height = 54,
                    CornerRadius = new CornerRadius(10),
                    Background = (Brush)Application.Current.Resources["BrandSoftBgBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["BrandSoftBorderBrush"],
                    BorderThickness = new Thickness(1),
                    Child = row.AvatarImage is not null
                        ? (UIElement)new Image { Source = row.AvatarImage, Stretch = Stretch.UniformToFill }
                        : new TextBlock
                        {
                            Text = m.AvatarInitial,
                            FontSize = 20,
                            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                            Foreground = (Brush)Application.Current.Resources["BrandPrimaryBrush"],
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                };
                var nameStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                nameStack.Children.Add(new TextBlock
                {
                    Text = m.DisplayName + (!string.IsNullOrWhiteSpace(m.Gender) ? $"  ({m.Gender})" : ""),
                    FontSize = 15.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
                    TextWrapping = TextWrapping.Wrap
                });
                nameStack.Children.Add(new TextBlock
                {
                    Text = $"微信号：{(string.IsNullOrWhiteSpace(m.WechatAccount) ? "-" : m.WechatAccount)}",
                    FontSize = 12,
                    Foreground = (Brush)Application.Current.Resources["TextMutedBrush"],
                    IsTextSelectionEnabled = true
                });
                Grid.SetColumn(avatarBox, 0);
                Grid.SetColumn(nameStack, 1);
                headerGrid.Children.Add(avatarBox);
                headerGrid.Children.Add(nameStack);
                panel.Children.Add(headerGrid);

                panel.Children.Add(new Border { Height = 1, Background = (Brush)Application.Current.Resources["AppBorderSubtleBrush"] });

                void AddRow(string label, string val)
                {
                    if (string.IsNullOrWhiteSpace(val)) return;
                    var row = new Grid { ColumnSpacing = 10 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var l = new TextBlock { Text = label, FontSize = 12.5, Foreground = (Brush)Application.Current.Resources["TextMutedBrush"] };
                    var v = new TextBlock { Text = val, FontSize = 13, Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"], TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                    Grid.SetColumn(l, 0);
                    Grid.SetColumn(v, 1);
                    row.Children.Add(l);
                    row.Children.Add(v);
                    panel.Children.Add(row);
                }

                AddRow("群昵称", m.GroupNickname);
                AddRow("微信昵称", m.WechatName);
                AddRow("朋友备注", m.WechatRemark);
                AddRow("地区", m.Region);
                AddRow("电话", m.Phone);
                AddRow("个性签名", m.Signature);

                var dlg = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    RequestedTheme = AppThemeService.CurrentElementTheme,
                    Title = "群成员档案",
                    Content = panel,
                    CloseButtonText = "关闭",
                    DefaultButton = ContentDialogButton.Close
                };
                await dlg.ShowAsync();
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("UI", $"查看群成员档案异常：{ex.Message}");
            }
            finally
            {
                AppServices.EndModalDialog();
            }
        }

        private async Task LoadGroupMessagesAsync(GroupDto group)
        {
            _nextOlderMessageCursor = 0;
            _isLoadingOlderMessages = false;
            LoadOlderMessagesBar.Visibility = Visibility.Collapsed;

            var res = await AppServices.Backend.ListGroupMessagesAsync(group.Id, limit: 100);
            if (_selectedGroup?.Id != group.Id) return;

            _currentMessages.Clear();

            if (!res.IsSuccess || res.Data is null)
            {
                EmptyChatTitle.Text = $"加载群消息失败：{res.ErrorMessage}";
                EmptyChatHint.Visibility = Visibility.Visible;
                return;
            }

            _nextOlderMessageCursor = res.Data.NextCursor;
            UpdateLoadOlderMessagesBar();

            foreach (var m in res.Data.Items.AsEnumerable().Reverse())
            {
                _currentMessages.Add(BuildGroupBubbleItem(m));
            }

            StartChatImageHydration(_currentMessages.ToList());
            RefreshMessageListEmptyState(group.DisplayName);
            ClearNewMessagesJumpHint();
            if (_currentMessages.Count > 0)
            {
                MessagesListView.ScrollIntoView(_currentMessages[^1]);
            }
        }

        private async Task RefreshGroupMessagesIncrementallyAsync(GroupDto group)
        {
            if (_currentMessages.Count == 0)
            {
                await LoadGroupMessagesAsync(group);
                return;
            }

            bool wasNearBottom = ChatPageSharedHelper.IsListNearBottom(MessagesListView);
            var res = await AppServices.Backend.ListGroupMessagesAsync(group.Id, limit: 100);
            if (_selectedGroup?.Id != group.Id || !res.IsSuccess || res.Data is null) return;

            var existingById = new Dictionary<long, ChatBubbleItem>();
            long maxExistingServerId = 0;
            foreach (var item in _currentMessages)
            {
                if (item.Id > 0)
                {
                    existingById[item.Id] = item;
                    if (item.Id > maxExistingServerId) maxExistingServerId = item.Id;
                }
            }

            var bubblesToHydrate = new List<ChatBubbleItem>();
            int appendedCount = 0;

            foreach (var m in res.Data.Items.AsEnumerable().Reverse())
            {
                if (existingById.TryGetValue(m.Id, out var existing))
                {
                    if (!string.IsNullOrWhiteSpace(m.Content) && !string.Equals(existing.Content, m.Content, StringComparison.Ordinal))
                    {
                        existing.Content = m.Content;
                    }
                    if (string.IsNullOrWhiteSpace(existing.AudioUrl) && !string.IsNullOrWhiteSpace(m.AudioUrl))
                    {
                        existing.AudioUrl = m.AudioUrl;
                    }
                    if (string.IsNullOrWhiteSpace(existing.ImageUrl) && !string.IsNullOrWhiteSpace(m.ImageUrl))
                    {
                        existing.ImageUrl = m.ImageUrl;
                        bubblesToHydrate.Add(existing);
                    }
                    continue;
                }

                if (m.Id > maxExistingServerId)
                {
                    var bubble = BuildGroupBubbleItem(m);
                    _currentMessages.Add(bubble);
                    if (!string.IsNullOrWhiteSpace(bubble.ImageUrl))
                    {
                        bubblesToHydrate.Add(bubble);
                    }
                    appendedCount++;
                }
            }

            if (bubblesToHydrate.Count > 0)
            {
                _ = ChatPageSharedHelper.HydrateChatBubbleImagesConcurrentlyAsync(
                    bubblesToHydrate,
                    DispatcherQueue,
                    _chatImageHydrationCts?.Token ?? CancellationToken.None,
                    maxConcurrency: 4,
                    logLabel: "群聊图片");
            }

            if (appendedCount > 0)
            {
                RefreshMessageListEmptyState(group.DisplayName);
                if (wasNearBottom)
                {
                    ClearNewMessagesJumpHint();
                    MessagesListView.ScrollIntoView(_currentMessages[^1]);
                }
                else
                {
                    _unreadNewMessagesCount += appendedCount;
                    NewMessagesJumpText.Text = $"有 {_unreadNewMessagesCount} 条新消息";
                    NewMessagesJumpButton.Visibility = Visibility.Visible;
                }
            }
        }

        private void ClearNewMessagesJumpHint()
        {
            _unreadNewMessagesCount = 0;
            if (NewMessagesJumpButton is not null)
            {
                NewMessagesJumpButton.Visibility = Visibility.Collapsed;
            }
        }

        private void NewMessagesJumpButton_Click(object sender, RoutedEventArgs e)
        {
            ClearNewMessagesJumpHint();
            if (_currentMessages.Count > 0)
            {
                MessagesListView.ScrollIntoView(_currentMessages[^1]);
            }
        }

        private ChatBubbleItem BuildGroupBubbleItem(GroupMessageDto m)
        {
            string sender = string.IsNullOrWhiteSpace(m.SenderName) ? "群成员" : m.SenderName;
            var matchedMember = !m.IsOutgoing ? MatchGroupMember(sender) : null;
            string displaySender = matchedMember is not null ? matchedMember.DisplayName : sender;
            return new ChatBubbleItem
            {
                Id = m.Id,
                SenderName = displaySender,
                SenderInitial = displaySender[..1].ToUpperInvariant(),
                SenderAvatar = matchedMember.GetAvatarImage(),
                Content = m.Content,
                ImageUrl = m.ImageUrl,
                AudioUrl = m.AudioUrl,
                VideoUrl = m.VideoUrl,
                TimeLabel = m.TimeLabel,
                IsOutgoing = m.IsOutgoing
            };
        }

        private void UpdateLoadOlderMessagesBar()
        {
            LoadOlderMessagesBar.Visibility = _nextOlderMessageCursor > 0 ? Visibility.Visible : Visibility.Collapsed;
            LoadOlderMessagesButton.IsEnabled = !_isLoadingOlderMessages && _nextOlderMessageCursor > 0;
            LoadOlderMessagesText.Text = _isLoadingOlderMessages ? "正在加载更早记录..." : "查看更早群聊记录";
        }

        private async void LoadOlderMessagesButton_Click(object sender, RoutedEventArgs e)
        {
            var group = _selectedGroup;
            if (group is null || _isLoadingOlderMessages || _nextOlderMessageCursor <= 0) return;

            _isLoadingOlderMessages = true;
            UpdateLoadOlderMessagesBar();
            try
            {
                var anchor = _currentMessages.Count > 0 ? _currentMessages[0] : null;
                var res = await AppServices.Backend.ListGroupMessagesAsync(group.Id, limit: 100, cursor: _nextOlderMessageCursor);
                if (_selectedGroup?.Id != group.Id) return;

                if (res.IsSuccess && res.Data is not null)
                {
                    var existingIds = _currentMessages.Where(x => x.Id > 0).Select(x => x.Id).ToHashSet();
                    var olderBubbles = new List<ChatBubbleItem>();
                    foreach (var m in res.Data.Items.AsEnumerable().Reverse())
                    {
                        if (existingIds.Contains(m.Id)) continue;
                        olderBubbles.Add(BuildGroupBubbleItem(m));
                    }

                    for (int i = 0; i < olderBubbles.Count; i++)
                    {
                        _currentMessages.Insert(i, olderBubbles[i]);
                    }

                    _nextOlderMessageCursor = res.Data.NextCursor;
                    if (olderBubbles.Count > 0)
                    {
                        _ = HydrateChatBubbleImagesAsync(olderBubbles, _chatImageHydrationCts?.Token ?? CancellationToken.None);
                        if (anchor is not null)
                        {
                            MessagesListView.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("UI", $"加载更早群聊记录失败：{ex.Message}");
            }
            finally
            {
                _isLoadingOlderMessages = false;
                UpdateLoadOlderMessagesBar();
            }
        }

        private async void SearchMessagesButton_Click(object sender, RoutedEventArgs e)
        {
            var group = _selectedGroup;
            if (group is null || !AppServices.TryBeginModalDialog()) return;

            long jumpMsgId = 0;
            try
            {
                var dialog = new ChatHistorySearchDialog(
                    isGroup: true,
                    targetId: group.Id,
                    conversationTitle: group.DisplayName)
                {
                    XamlRoot = XamlRoot
                };
                await dialog.ShowAsync();
                jumpMsgId = dialog.SelectedJumpMessageId;
            }
            catch (Exception ex)
            {
                AppServices.Logs.Error("UI", $"打开群聊记录搜索弹窗失败：{ex.Message}");
            }
            finally
            {
                AppServices.EndModalDialog();
            }

            if (jumpMsgId > 0 && _selectedGroup?.Id == group.Id)
            {
                await JumpToGroupMessageAsync(group, jumpMsgId);
            }
        }

        private async Task JumpToGroupMessageAsync(GroupDto group, long targetMessageId)
        {
            var found = _currentMessages.FirstOrDefault(m => m.Id == targetMessageId);
            int guardPages = 0;
            while (found is null && _nextOlderMessageCursor > 0 && guardPages < 35 && _selectedGroup?.Id == group.Id)
            {
                guardPages++;
                var res = await AppServices.Backend.ListGroupMessagesAsync(group.Id, limit: 100, cursor: _nextOlderMessageCursor);
                if (_selectedGroup?.Id != group.Id || !res.IsSuccess || res.Data is null || res.Data.Items.Count == 0)
                {
                    break;
                }

                var existingIds = _currentMessages.Where(x => x.Id > 0).Select(x => x.Id).ToHashSet();
                var olderBubbles = new List<ChatBubbleItem>();
                foreach (var m in res.Data.Items.AsEnumerable().Reverse())
                {
                    if (existingIds.Contains(m.Id)) continue;
                    olderBubbles.Add(BuildGroupBubbleItem(m));
                }
                for (int i = 0; i < olderBubbles.Count; i++)
                {
                    _currentMessages.Insert(i, olderBubbles[i]);
                }
                _nextOlderMessageCursor = res.Data.NextCursor;
                if (olderBubbles.Count > 0)
                {
                    _ = HydrateChatBubbleImagesAsync(olderBubbles, _chatImageHydrationCts?.Token ?? CancellationToken.None);
                }
                found = _currentMessages.FirstOrDefault(m => m.Id == targetMessageId);
            }

            UpdateLoadOlderMessagesBar();
            if (found is not null)
            {
                MessagesListView.ScrollIntoView(found, ScrollIntoViewAlignment.Leading);
                DispatcherQueue.TryEnqueue(() => MessagesListView.ScrollIntoView(found, ScrollIntoViewAlignment.Leading));
            }
        }

        private void StartChatImageHydration(List<ChatBubbleItem> bubbles)
        {
            _chatImageHydrationCts?.Cancel();
            _chatImageHydrationCts?.Dispose();
            var cts = new CancellationTokenSource();
            _chatImageHydrationCts = cts;
            _ = ChatPageSharedHelper.HydrateChatBubbleImagesConcurrentlyAsync(
                bubbles, DispatcherQueue, cts.Token, maxConcurrency: 4, logLabel: "群聊图片");
        }

        private Task HydrateChatBubbleImagesAsync(List<ChatBubbleItem> bubbles, CancellationToken ct) =>
            ChatPageSharedHelper.HydrateChatBubbleImagesConcurrentlyAsync(
                bubbles, DispatcherQueue, ct, maxConcurrency: 4, logLabel: "群聊图片");

        private void RefreshMessageListEmptyState(string groupName)
        {
            bool hasMessages = _currentMessages.Count > 0;
            EmptyChatTitle.Text = $"「{groupName}」暂无群聊记录";
            EmptyChatHint.Visibility = hasMessages ? Visibility.Collapsed : Visibility.Visible;
        }

        private async void ChatBubbleImage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if ((sender as FrameworkElement)?.DataContext is not ChatBubbleItem item) return;
                await ChatPageSharedHelper.OpenBubbleImageViewerAsync(item, _selectedGroup?.DisplayName, "群聊图片");
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("UI", $"打开群聊图片查看器异常：{ex.Message}");
                WorkbenchPage.Current?.ShowToast($"打开图片失败：{ex.Message}", isError: true);
            }
        }

        private void BubbleBorder_ContextRequested(UIElement sender, ContextRequestedEventArgs args) =>
            ChatPageSharedHelper.ShowBubbleContextMenu(
                sender,
                args,
                onTranscribeVoiceAsync: TranscribeVoiceBubbleAsync,
                onStatus: msg =>
                {
                    ComposerHintText.Text = msg;
                    WorkbenchPage.Current?.ShowToast(msg, isError: msg.StartsWith("复制失败", StringComparison.Ordinal));
                });

        private async Task TranscribeVoiceBubbleAsync(ChatBubbleItem item)
        {
            var group = _selectedGroup;
            _voiceTranscribeCts ??= new CancellationTokenSource();
            var ct = _voiceTranscribeCts.Token;
            ComposerHintText.Text = "正在将语音转为文字...";
            WorkbenchPage.Current?.ShowToast("正在将语音转为文字...");
            string resultMsg = await ChatPageSharedHelper.TranscribeVoiceBubbleAsync(
                item,
                group is not null
                    ? async mergedContent =>
                    {
                        var patchRes = await AppServices.Backend.UpdateGroupMessageContentAsync(
                            group.Id, item.Id, mergedContent, CancellationToken.None);
                        return patchRes.IsSuccess
                            ? (true, string.Empty)
                            : (false, patchRes.ErrorMessage);
                    }
                    : null,
                DispatcherQueue,
                ct);
            if (ct.IsCancellationRequested) return;
            if (_selectedGroup?.Id == group?.Id)
            {
                ComposerHintText.Text = resultMsg;
            }
            WorkbenchPage.Current?.ShowToast(resultMsg, isError: !resultMsg.StartsWith("✓", StringComparison.Ordinal));
        }

        private async void MessageInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            try
            {
                if (e.Key != VirtualKey.Enter) return;
                var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
                if ((shiftState & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down) return;

                e.Handled = true;
                await SendCurrentGroupMessageAsync();
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("UI", $"回车发送群消息异常：{ex.Message}");
            }
        }

        private async void SendMessageButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await SendCurrentGroupMessageAsync();
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("UI", $"点击发送群消息异常：{ex.Message}");
            }
        }

        private void SetPendingChatImage(PendingChatImage? image)
        {
            _pendingChatImage = image;
            if (image is not null)
            {
                PendingChatImageThumb.Source = image.Preview;
                PendingChatImageNameText.Text = $"{image.DisplayName}（点击缩略图可放大）";
                PendingChatImageBar.Visibility = Visibility.Visible;
            }
            else
            {
                PendingChatImageThumb.Source = null;
                PendingChatImageBar.Visibility = Visibility.Collapsed;
            }
        }

        private void ClearPendingChatImage() => SetPendingChatImage(null);

        private void ClearPendingChatImage_Click(object sender, RoutedEventArgs e) => ClearPendingChatImage();

        private void PreviewPendingChatImage_Click(object sender, RoutedEventArgs e)
        {
            if (_pendingChatImage is { Bytes.Length: > 0 } img)
            {
                ImageViewerWindow.ShowImage(img.Bytes, img.DisplayName);
            }
        }

        private async void UploadChatImageButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedGroup is null) return;
            string? path = Win32WindowHelper.PickImageFilePath(AppServices.MainWindowHandle);
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var loaded = await ChatImageHelper.TryLoadFromFileAsync(path);
                if (loaded is not null)
                {
                    SetPendingChatImage(loaded);
                    ComposerHintText.Text = $"已附加图片「{loaded.DisplayName}」，按 Enter 或点发送将自动发送到微信群。";
                }
                else
                {
                    ComposerHintText.Text = "读取图片失败，请选择 PNG / JPG / WebP 格式。";
                }
            }
            catch (Exception ex)
            {
                ComposerHintText.Text = $"加载图片异常：{ex.Message}";
            }
        }

        // ---- Native WeChat 4.x Voice Message Sending (Live Mic Record / Audio File) ----

        private DispatcherTimer? _voiceRecordTimer;
        private readonly VoiceWaveformMeter _voiceMeter = new();
        private bool _isFinishingVoiceRecord;

        private void StartMicVoiceRecordMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedGroup is null) return;
            var (ok, err) = AppServices.VirtualAudio.StartMicRecording();
            if (!ok)
            {
                WorkbenchPage.Current?.ShowToast(err, isError: true);
                return;
            }

            _voiceMeter.EnsureInitialized(VoiceWaveBarsPanel);
            _voiceMeter.Reset();
            VoiceRecordingTimerText.Text = "00:00 / 00:55";
            VoiceLoudnessHintText.Text = "请说话...";
            VoiceRecordingBar.Visibility = Visibility.Visible;
            _voiceRecordTimer?.Stop();
            _voiceRecordTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _voiceRecordTimer.Tick += (_, _) =>
            {
                if (!AppServices.VirtualAudio.IsRecordingMic)
                {
                    StopLocalVoiceRecordingUi(cancelAudio: false);
                    return;
                }
                var elapsed = AppServices.VirtualAudio.CurrentRecordingDuration;
                VoiceRecordingTimerText.Text = $"{elapsed:mm\\:ss} / 00:55";
                _voiceMeter.Tick(VoiceWaveBarsPanel, VoiceRecPulseRing, VoiceLoudnessHintText);
                if (elapsed.TotalSeconds >= 55)
                {
                    FinishVoiceRecordButton_Click(this, new RoutedEventArgs());
                }
            };
            _voiceRecordTimer.Start();
        }

        private void CancelVoiceRecordButton_Click(object sender, RoutedEventArgs e)
        {
            StopLocalVoiceRecordingUi(cancelAudio: true);
            ComposerHintText.Text = "已取消录音";
        }

        private async void FinishVoiceRecordButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isFinishingVoiceRecord) return;
            _isFinishingVoiceRecord = true;
            try
            {
                var target = _selectedGroup;
                StopLocalVoiceRecordingUi(cancelAudio: false);
                var (ok, wavPath, durSec, err) = await AppServices.VirtualAudio.StopMicRecordingToTempWavAsync();
                if (!ok || string.IsNullOrWhiteSpace(wavPath) || target is null)
                {
                    WorkbenchPage.Current?.ShowToast(string.IsNullOrWhiteSpace(err) ? "录音失败" : err, isError: true);
                    return;
                }

                try
                {
                    await SendVoiceToGroupAsync(target, wavPath, $"录音 {durSec:F1}s");
                }
                finally
                {
                    try { File.Delete(wavPath); } catch { }
                }
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("VOICE", $"结束群录音并发送异常：{ex.Message}");
                WorkbenchPage.Current?.ShowToast($"发送语音失败：{ex.Message}", isError: true);
            }
            finally
            {
                _isFinishingVoiceRecord = false;
            }
        }

        private async void SendAudioFileVoiceMenuItem_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var target = _selectedGroup;
                if (target is null) return;
                string? path = Win32WindowHelper.PickAudioFilePath(AppServices.MainWindowHandle);
                if (string.IsNullOrWhiteSpace(path)) return;
                await SendVoiceToGroupAsync(target, path, Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("VOICE", $"选择并发送群音频文件异常：{ex.Message}");
                WorkbenchPage.Current?.ShowToast($"发送音频文件失败：{ex.Message}", isError: true);
            }
        }

        private async Task SendVoiceToGroupAsync(GroupDto target, string audioPath, string label)
        {
            SendVoiceButton.IsEnabled = false;
            UploadChatImageButton.IsEnabled = false;
            SendMessageButton.IsEnabled = false;
            ComposerHintText.Text = $"正在向群「{target.DisplayName}」发送微信语音（{label}）...";
            WorkbenchPage.Current?.ShowToast($"正在通过虚拟声卡向群「{target.DisplayName}」发送语音...");
            try
            {
                var res = await AppServices.ImOutbound.SendAsync(new ImOutboundRequest
                {
                    Platform = ImPlatform.WeChat,
                    IsGroup = true,
                    TargetId = target.GroupKey,
                    SearchKey = target.DisplayName,
                    DisplayName = target.DisplayName,
                    VoiceAudioPath = audioPath,
                    AutoSend = true,
                    VerifyWal = false,
                    CallerTag = "UI-VOICE"
                });

                ComposerHintText.Text = res.Success ? "语音已发送，正在同步群消息..." : res.Message;
                WorkbenchPage.Current?.ShowToast(res.Success ? $"✓ {res.Message}" : res.Message, isError: !res.Success);
                if (res.Success)
                {
                    _ = SyncWeChatGroupAfterSendAsync(target.Id, isMediaOrVoice: true);
                }
            }
            catch (Exception ex)
            {
                ComposerHintText.Text = $"语音发送异常：{ex.Message}";
                WorkbenchPage.Current?.ShowToast($"语音发送异常：{ex.Message}", isError: true);
            }
            finally
            {
                bool hasGrp = _selectedGroup is not null;
                SendVoiceButton.IsEnabled = hasGrp;
                UploadChatImageButton.IsEnabled = hasGrp;
                SendMessageButton.IsEnabled = hasGrp;
            }
        }

        private void StopLocalVoiceRecordingUi(bool cancelAudio)
        {
            _voiceRecordTimer?.Stop();
            _voiceRecordTimer = null;
            _voiceMeter.Reset();
            VoiceRecordingBar.Visibility = Visibility.Collapsed;
            if (cancelAudio && AppServices.VirtualAudio.IsRecordingMic)
            {
                AppServices.VirtualAudio.CancelMicRecording();
            }
        }

        private async void MessageInputBox_Paste(object sender, TextControlPasteEventArgs e)
        {
            if (_selectedGroup is null) return;
            try
            {
                var content = Clipboard.GetContent();
                if (content.Contains(StandardDataFormats.Bitmap))
                {
                    e.Handled = true;
                    var loaded = await ChatImageHelper.TryLoadFromClipboardAsync();
                    if (loaded is not null)
                    {
                        SetPendingChatImage(loaded);
                        ComposerHintText.Text = "已从剪贴板附加图片，按 Enter 或点发送将自动发送到微信群。";
                    }
                }
            }
            catch
            {
            }
        }

        private async Task SendCurrentGroupMessageAsync()
        {
            var target = _selectedGroup;
            if (target is null) return;
            string content = MessageInputBox.Text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            var pendingImage = _pendingChatImage;
            if (string.IsNullOrEmpty(content) && pendingImage is null) return;

            SendMessageButton.IsEnabled = false;
            UploadChatImageButton.IsEnabled = false;
            SendVoiceButton.IsEnabled = false;
            ComposerHintText.Text = $"正在通过 OCR 发送至微信群「{target.DisplayName}」...";
            string? tempFilePath = null;
            try
            {
                if (pendingImage is { Bytes.Length: > 0 })
                {
                    string ext = ChatImageHelper.DetectMimeType(pendingImage.Bytes) switch
                    {
                        "image/png" => ".png",
                        "image/gif" => ".gif",
                        "image/webp" => ".webp",
                        _ => ".jpg"
                    };
                    tempFilePath = Path.Combine(Path.GetTempPath(), $"wechat_send_{Guid.NewGuid():N}{ext}");
                    await File.WriteAllBytesAsync(tempFilePath, pendingImage.Bytes);
                }

                var sendRes = await AppServices.ImOutbound.SendAsync(new ImOutboundRequest
                {
                    Platform = ImPlatform.WeChat,
                    IsGroup = true,
                    TargetId = target.GroupKey,
                    SearchKey = target.DisplayName,
                    DisplayName = target.DisplayName,
                    Text = content,
                    FilePaths = !string.IsNullOrWhiteSpace(tempFilePath) ? [tempFilePath] : [],
                    AutoSend = true,
                    VerifyWal = true,
                    CallerTag = "UI-WX-GROUP"
                });

                WorkbenchPage.Current?.ShowToast(sendRes.Success ? $"✓ {sendRes.Message}" : sendRes.Message, isError: !sendRes.Success);
                if (sendRes.Success)
                {
                    MessageInputBox.Text = string.Empty;
                    ClearPendingChatImage();
                    ComposerHintText.Text = "已发送到微信群，正在同步群消息...";
                    _ = SyncWeChatGroupAfterSendAsync(target.Id, isMediaOrVoice: !string.IsNullOrWhiteSpace(tempFilePath));
                }
                else
                {
                    ComposerHintText.Text = sendRes.Message;
                }
            }
            catch (Exception ex)
            {
                ComposerHintText.Text = $"发送异常：{ex.Message}";
                WorkbenchPage.Current?.ShowToast($"发送异常：{ex.Message}", isError: true);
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
                SendVoiceButton.IsEnabled = hasGrp;
            }
        }

        private async Task SyncWeChatGroupAfterSendAsync(long targetGroupId, bool isMediaOrVoice)
        {
            try
            {
                await Task.Delay(isMediaOrVoice ? 900 : 450);
                var (ok, _, report) = await AppServices.WeChat4Sync.SyncImportedTargetsAsync(
                    syncCustomers: false,
                    syncGroups: true,
                    isBackgroundAuto: true);
                if (!ok || (report is not null && report.GroupMessagesInserted == 0))
                {
                    await Task.Delay(1500);
                    await AppServices.WeChat4Sync.SyncImportedTargetsAsync(
                        syncCustomers: false,
                        syncGroups: true,
                        isBackgroundAuto: true);
                }

                await RefreshAfterSyncAsync();
            }
            catch
            {
            }
            finally
            {
                if (_selectedGroup?.Id == targetGroupId)
                {
                    ComposerHintText.Text = string.Empty;
                }
            }
        }

        private static void ShowDetailStatus(string message, bool isError = false)
        {
            WorkbenchPage.Current?.ShowToast(message, isError);
        }
    }
}
