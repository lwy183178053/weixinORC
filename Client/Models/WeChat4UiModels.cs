using System.ComponentModel;
using System.Runtime.CompilerServices;
using Client.Services.WeChat4Db;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Client.Models
{
    public sealed class WeChat4TagOption : INotifyPropertyChanged
    {
        private bool _isSelected;
        private int _selectedCount;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string TagName { get; init; } = string.Empty;
        public bool IsAllBucket { get; init; }
        public bool IsUntaggedBucket { get; init; }
        public int ContactCount { get; init; }
        public int ContactsWithMessagesCount { get; init; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public int SelectedCount
        {
            get => _selectedCount;
            set
            {
                if (_selectedCount != value)
                {
                    _selectedCount = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(SelectedCountText));
                    OnPropertyChanged(nameof(SelectedBadgeVisibility));
                }
            }
        }

        public string SelectedCountText => $"已选 {SelectedCount}";
        public Visibility SelectedBadgeVisibility => SelectedCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        public string DisplayLabel => IsAllBucket
            ? $"全部好友 ({ContactCount})"
            : IsUntaggedBucket
                ? $"未打标签 ({ContactCount})"
                : $"{TagName} ({ContactCount})";

        public string CountBadge => ContactCount.ToString();

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class WeChat4ContactPickItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        private bool _isAlreadyImported;
        private ImageSource? _avatarImage;

        public event PropertyChangedEventHandler? PropertyChanged;

        public WeChat4Contact Contact { get; }

        public WeChat4ContactPickItem(WeChat4Contact contact)
        {
            Contact = contact;
        }

        public string Username => Contact.Username;
        public string Alias => Contact.Alias;
        public string NickName => Contact.NickName;
        public string Tags => Contact.Tags;
        public List<string> TagList => Contact.TagList;
        public bool HasMessages => Contact.HasMessages;
        public string DisplayName => Contact.DisplayName;
        public string AvatarInitial => Contact.AvatarInitial;
        public string SubLine => Contact.SubLine;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsAlreadyImported
        {
            get => _isAlreadyImported;
            set
            {
                if (_isAlreadyImported != value)
                {
                    _isAlreadyImported = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ImportedBadgeVisibility));
                }
            }
        }

        public Visibility ImportedBadgeVisibility => _isAlreadyImported ? Visibility.Visible : Visibility.Collapsed;

        public ImageSource? AvatarImage
        {
            get => _avatarImage;
            set
            {
                if (!ReferenceEquals(_avatarImage, value))
                {
                    _avatarImage = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(AvatarImageVisibility));
                    OnPropertyChanged(nameof(AvatarInitialVisibility));
                }
            }
        }

        public Visibility AvatarImageVisibility => _avatarImage is not null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AvatarInitialVisibility => _avatarImage is null ? Visibility.Visible : Visibility.Collapsed;

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class WeChat4GroupPickItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        private bool _isAlreadyImported;
        private ImageSource? _avatarImage;

        public event PropertyChangedEventHandler? PropertyChanged;

        public WeChat4Group Group { get; }

        public WeChat4GroupPickItem(WeChat4Group group)
        {
            Group = group;
        }

        public string Username => Group.Username;
        public string GroupName => Group.GroupName;
        public bool HasMessages => Group.HasMessages;
        public string DisplayTitle => Group.DisplayTitle;
        public string AvatarInitial => Group.AvatarInitial;
        public string SubLine => Group.SubLine;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsAlreadyImported
        {
            get => _isAlreadyImported;
            set
            {
                if (_isAlreadyImported != value)
                {
                    _isAlreadyImported = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ImportedBadgeVisibility));
                }
            }
        }

        public Visibility ImportedBadgeVisibility => _isAlreadyImported ? Visibility.Visible : Visibility.Collapsed;

        public ImageSource? AvatarImage
        {
            get => _avatarImage;
            set
            {
                if (!ReferenceEquals(_avatarImage, value))
                {
                    _avatarImage = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(AvatarImageVisibility));
                    OnPropertyChanged(nameof(AvatarInitialVisibility));
                }
            }
        }

        public Visibility AvatarImageVisibility => _avatarImage is not null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AvatarInitialVisibility => _avatarImage is null ? Visibility.Visible : Visibility.Collapsed;

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public static class WeChat4ReaderUiExtensions
    {
        public static List<WeChat4TagOption> BuildTagOptions(
            this WeChat4Reader reader,
            ISet<string>? preselectedTags = null,
            bool preselectUntagged = false)
        {
            var tagStats = new Dictionary<string, (int Total, int WithMsgs)>(StringComparer.OrdinalIgnoreCase);
            foreach (var tagName in reader.LabelNames.Values.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                tagStats[tagName] = (0, 0);
            }

            int untaggedTotal = 0, untaggedWithMsgs = 0;
            var friendsSnapshot = reader.GetFriendsSnapshot();
            foreach (var f in friendsSnapshot)
            {
                if (f.TagList.Count == 0)
                {
                    untaggedTotal++;
                    if (f.HasMessages) untaggedWithMsgs++;
                    continue;
                }
                foreach (var t in f.TagList)
                {
                    tagStats.TryGetValue(t, out var cur);
                    tagStats[t] = (cur.Total + 1, cur.WithMsgs + (f.HasMessages ? 1 : 0));
                }
            }

            var options = tagStats
                .OrderByDescending(kv => kv.Value.Total)
                .ThenBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(kv => new WeChat4TagOption
                {
                    TagName = kv.Key,
                    IsUntaggedBucket = false,
                    ContactCount = kv.Value.Total,
                    ContactsWithMessagesCount = kv.Value.WithMsgs,
                    IsSelected = preselectedTags is not null && preselectedTags.Contains(kv.Key)
                })
                .ToList();

            if (untaggedTotal > 0)
            {
                options.Add(new WeChat4TagOption
                {
                    TagName = "未打标签好友",
                    IsUntaggedBucket = true,
                    ContactCount = untaggedTotal,
                    ContactsWithMessagesCount = untaggedWithMsgs,
                    IsSelected = preselectUntagged
                });
            }

            return options;
        }
    }
}
