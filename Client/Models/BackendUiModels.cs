using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Client.Models
{
    public static class UiAvatarRegistry
    {
        private static readonly ConditionalWeakTable<object, ImageSource> Avatars = new();

        public static ImageSource? GetAvatarImage(this CustomerDto? dto) =>
            dto is not null && Avatars.TryGetValue(dto, out var img) ? img : null;

        public static void SetAvatarImage(this CustomerDto dto, ImageSource? img)
        {
            if (img is null) Avatars.Remove(dto);
            else Avatars.AddOrUpdate(dto, img);
        }

        public static ImageSource? GetAvatarImage(this WeChatAccountDto? dto) =>
            dto is not null && Avatars.TryGetValue(dto, out var img) ? img : null;

        public static void SetAvatarImage(this WeChatAccountDto dto, ImageSource? img)
        {
            if (img is null) Avatars.Remove(dto);
            else Avatars.AddOrUpdate(dto, img);
        }

        public static ImageSource? GetAvatarImage(this GroupDto? dto) =>
            dto is not null && Avatars.TryGetValue(dto, out var img) ? img : null;

        public static void SetAvatarImage(this GroupDto dto, ImageSource? img)
        {
            if (img is null) Avatars.Remove(dto);
            else Avatars.AddOrUpdate(dto, img);
        }

        public static ImageSource? GetAvatarImage(this GroupMemberDto? dto) =>
            dto is not null && Avatars.TryGetValue(dto, out var img) ? img : null;

        public static void SetAvatarImage(this GroupMemberDto dto, ImageSource? img)
        {
            if (img is null) Avatars.Remove(dto);
            else Avatars.AddOrUpdate(dto, img);
        }
    }

    public sealed class GroupListRow : INotifyPropertyChanged
    {
        private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);

        private bool _isSelectionMode;
        private bool _isChecked;
        private bool _isSelectedRow;

        public event PropertyChangedEventHandler? PropertyChanged;

        public GroupDto Group { get; }

        public GroupListRow(GroupDto group)
        {
            Group = group;
        }

        public long Id => Group.Id;
        public string DisplayName => Group.DisplayName;
        public string DisplayTitleWithCount => Group.DisplayTitleWithCount;
        public string AvatarInitial => Group.AvatarInitial;
        public string PreviewLine => Group.PreviewLine;
        public string TimeShort => Group.TimeShort;

        public ImageSource? AvatarImage
        {
            get => Group.GetAvatarImage();
            set
            {
                if (!ReferenceEquals(Group.GetAvatarImage(), value))
                {
                    Group.SetAvatarImage(value);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(AvatarImageVisibility));
                    OnPropertyChanged(nameof(AvatarInitialVisibility));
                }
            }
        }

        public Visibility AvatarImageVisibility => AvatarImage is not null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AvatarInitialVisibility => AvatarImage is null ? Visibility.Visible : Visibility.Collapsed;

        public string UnreadBadgeText => Group.UnreadBadgeText;
        public Visibility UnreadBadgeVisibility => Group.UnreadCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility PinnedBadgeVisibility => Group.IsPinned ? Visibility.Visible : Visibility.Collapsed;

        public bool IsSelectionMode
        {
            get => _isSelectionMode;
            set
            {
                if (_isSelectionMode != value)
                {
                    _isSelectionMode = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CheckVisibility));
                }
            }
        }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked != value)
                {
                    _isChecked = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsSelectedRow
        {
            get => _isSelectedRow;
            set
            {
                if (_isSelectedRow != value)
                {
                    _isSelectedRow = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(RowBackground));
                    OnPropertyChanged(nameof(RowBorderBrush));
                }
            }
        }

        public Visibility CheckVisibility => _isSelectionMode ? Visibility.Visible : Visibility.Collapsed;

        public Brush RowBackground => _isSelectedRow
            ? (Brush)Application.Current.Resources["BrandSoftBgBrush"]
            : TransparentBrush;

        public Brush RowBorderBrush => _isSelectedRow
            ? (Brush)Application.Current.Resources["BrandSoftBorderBrush"]
            : TransparentBrush;

        public void NotifyRowVisualsChanged()
        {
            OnPropertyChanged(nameof(RowBackground));
            OnPropertyChanged(nameof(RowBorderBrush));
        }

        public void NotifySessionStateChanged()
        {
            OnPropertyChanged(nameof(UnreadBadgeText));
            OnPropertyChanged(nameof(UnreadBadgeVisibility));
            OnPropertyChanged(nameof(PinnedBadgeVisibility));
        }

        public void NotifyAvatarChanged()
        {
            OnPropertyChanged(nameof(AvatarImage));
            OnPropertyChanged(nameof(AvatarImageVisibility));
            OnPropertyChanged(nameof(AvatarInitialVisibility));
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class GroupMemberListRow : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public GroupMemberDto Member { get; }

        public GroupMemberListRow(GroupMemberDto member)
        {
            Member = member;
        }

        public long Id => Member.Id;
        public long GroupId => Member.GroupId;
        public string AvatarUrl => Member.AvatarUrl;
        public string DisplayName => Member.DisplayName;
        public string AvatarInitial => Member.AvatarInitial;
        public string Subtitle => Member.Subtitle;

        public ImageSource? AvatarImage
        {
            get => Member.GetAvatarImage();
            set
            {
                if (!ReferenceEquals(Member.GetAvatarImage(), value))
                {
                    Member.SetAvatarImage(value);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(AvatarImageVisibility));
                    OnPropertyChanged(nameof(AvatarInitialVisibility));
                }
            }
        }

        public Visibility AvatarImageVisibility => AvatarImage is not null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AvatarInitialVisibility => AvatarImage is null ? Visibility.Visible : Visibility.Collapsed;

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
