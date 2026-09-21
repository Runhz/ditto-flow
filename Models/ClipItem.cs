using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace DittoFlow.Models;

public enum ClipKind
{
    Text,
    Code,
    Link,
    Image,
    File,
    Color
}

public sealed class ClipItem : INotifyPropertyChanged
{
    private bool _isFavorite;
    private BitmapImage? _thumbnail;

    public long Id { get; init; }
    public long Crc { get; init; }
    public int RowNumber { get; set; }
    public string Text { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
    public ClipKind Kind { get; init; }
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite == value) return;
            _isFavorite = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FavoriteColor));
        }
    }
    public string SourceApp { get; set; } = "Ditto 历史";
    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string DisplayText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Text))
            {
                return Kind switch
                {
                    ClipKind.Image => "PNG 图像",
                    ClipKind.File => "文件",
                    _ => "无文本预览"
                };
            }

            var normalized = Text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
            return normalized.Length > 150 ? normalized[..150] + "…" : normalized;
        }
    }

    public string DetailText => Kind switch
    {
        ClipKind.Image => "图像 · 保留原格式",
        ClipKind.File => "文件路径 · 可直接粘贴到资源管理器",
        ClipKind.Code => "代码片段",
        ClipKind.Link => "网页链接",
        ClipKind.Color => "颜色值",
        _ => "文本"
    };

    public bool IsTransformable => Kind is not ClipKind.Image and not ClipKind.File;

    public string IconGlyph => Kind switch
    {
        ClipKind.Image => "\uEB9F",
        ClipKind.File => "\uE8A5",
        ClipKind.Code => "\uE943",
        ClipKind.Link => "\uE71B",
        ClipKind.Color => "\uE790",
        _ => "\uE8D2"
    };

    public string AccentHex => Kind switch
    {
        ClipKind.Image => "#31A8FF",
        ClipKind.File => "#F4B73F",
        ClipKind.Code => "#39D98A",
        ClipKind.Link => "#32C8D4",
        ClipKind.Color => "#B987FF",
        _ => "#31A8FF"
    };

    public string FavoriteColor => IsFavorite ? AccentHex : "#70879A";

    public string RelativeTime
    {
        get
        {
            var delta = DateTimeOffset.Now - CreatedAt;
            if (delta.TotalSeconds < 45) return "刚刚";
            if (delta.TotalMinutes < 60) return $"{Math.Max(1, (int)delta.TotalMinutes)} 分钟前";
            if (delta.TotalHours < 24) return $"{(int)delta.TotalHours} 小时前";
            if (delta.TotalDays < 7) return $"{(int)delta.TotalDays} 天前";
            return CreatedAt.LocalDateTime.ToString("M 月 d 日");
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public readonly record struct ClipCursor(long CreatedAtUnixMilliseconds, long Id);

public sealed record ClipPage(
    IReadOnlyList<ClipItem> Items,
    ClipCursor? NextCursor,
    int TotalCount);

public readonly record struct ClipWriteResult(long Id, bool IsNew);

public sealed record ClipboardFormatData(string Format, byte[] Data);

public sealed record ClipboardSnapshot(
    string Text,
    ClipKind Kind,
    string SourceApp,
    IReadOnlyList<ClipboardFormatData> Formats,
    DateTimeOffset CreatedAt,
    string ContentHash);
