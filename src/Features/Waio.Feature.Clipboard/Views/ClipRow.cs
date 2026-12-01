using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Waio.Feature.Clipboard.Domain;

namespace Waio.Feature.Clipboard.Views;

/// <summary>
/// 列表里的一行(视图模型)。列表整体重建,所以文字类属性只读;
/// 图片缩略图和文件图标是异步加载完才填上的,需要变更通知。
/// </summary>
internal sealed class ClipRow : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;
    private ImageSource? _fileIcon;
    private bool _selected;
    private bool _hovered;

    public ClipRow(ClipItem item, int? quickSlot, DateTimeOffset now)
    {
        Item = item;
        SlotText = quickSlot?.ToString() ?? "";
        SlotVisibility = quickSlot is null ? Visibility.Collapsed : Visibility.Visible;
        KindGlyph = item.Kind switch
        {
            ClipKind.Image => "\uE91B",
            ClipKind.Files => FileIconInfo.FallbackGlyph(item.FirstFile),
            _ => "\uE8E4", // 几行文字
        };
        Summary = item.Summary;
        var time = RelativeTime.Format(item.LastUsedAt, now);
        Meta = string.IsNullOrEmpty(item.SourceApp) ? time : $"{item.SourceApp} · {time}";
        PinVisibility = item.IsPinned ? Visibility.Visible : Visibility.Collapsed;
        PinText = item.IsPinned ? "取消固定" : "固定";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ClipItem Item { get; }

    public bool HasImage => Item.HasImage;

    /// <summary>文件条目且本身不带图片缩略图时,显示对应文件类型的系统图标。</summary>
    public bool NeedsFileIcon => Item.Kind == ClipKind.Files && !Item.HasImage;

    /// <summary>Ctrl+数字的快速粘贴编号;没有则为空。</summary>
    public string SlotText { get; }

    public Visibility SlotVisibility { get; }

    public string KindGlyph { get; }

    public string Summary { get; }

    /// <summary>"来源程序 · 几分钟前"。</summary>
    public string Meta { get; }

    public Visibility PinVisibility { get; }

    public string PinText { get; }

    /// <summary>图片缩略图(28×28 圆角裁切);加载前或非图片为 null。</summary>
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (!ReferenceEquals(_thumbnail, value))
            {
                _thumbnail = value;
                Raise(nameof(Thumbnail));
                Raise(nameof(ThumbnailVisibility));
                Raise(nameof(BadgeVisibility));
            }
        }
    }

    /// <summary>文件类型系统图标(24×24 居中,无灰底);加载前或非文件为 null。</summary>
    public ImageSource? FileIcon
    {
        get => _fileIcon;
        set
        {
            if (!ReferenceEquals(_fileIcon, value))
            {
                _fileIcon = value;
                Raise(nameof(FileIcon));
                Raise(nameof(FileIconVisibility));
                Raise(nameof(BadgeVisibility));
            }
        }
    }

    public Visibility BadgeVisibility => _thumbnail is null && _fileIcon is null ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ThumbnailVisibility => _thumbnail is not null ? Visibility.Visible : Visibility.Collapsed;

    public Visibility FileIconVisibility => _fileIcon is not null && _thumbnail is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>键盘选中(高亮底色)。</summary>
    public bool IsSelected
    {
        get => _selected;
        set => SetFlag(ref _selected, value, nameof(SelectedVisibility));
    }

    /// <summary>鼠标悬停(更淡的底色)。</summary>
    public bool IsHovered
    {
        get => _hovered;
        set => SetFlag(ref _hovered, value, nameof(HoverVisibility));
    }

    public Visibility SelectedVisibility => _selected ? Visibility.Visible : Visibility.Collapsed;

    public Visibility HoverVisibility => _hovered && !_selected ? Visibility.Visible : Visibility.Collapsed;

    private void Raise(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private void SetFlag(ref bool field, bool value, string changed)
    {
        if (field != value)
        {
            field = value;
            Raise(changed);
            Raise(nameof(HoverVisibility));
        }
    }
}
