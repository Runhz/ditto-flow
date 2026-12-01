using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using DittoFlow.Services;

namespace DittoFlow.Models;

public enum ClipKind
{
    Text,
    Code,
    Link,
    Image,
    File,
    Color,
    Snippet
}

public sealed class ClipItem : INotifyPropertyChanged
{
    private bool _isFavorite;
    private bool _isPinned;
    private bool _isMasked = true;
    private BitmapSource? _thumbnail;

    public long Id { get; init; }
    private int _rowNumber;
    public int RowNumber
    {
        get => _rowNumber;
        set
        {
            if (_rowNumber == value) return;
            _rowNumber = value;
            OnPropertyChanged();
        }
    }
    /// <summary>列表里只是前 300 字前缀（见 IsTextTruncated）；需要完整正文时调用仓储的 GetTextAsync。</summary>
    public string Text { get; init; } = string.Empty;
    /// <summary>完整正文长度（字符数）。</summary>
    public int TextLength { get; init; }
    public bool IsTextTruncated => TextLength > Text.Length;
    /// <summary>片段模板的标题；普通记录为空。</summary>
    public string Title { get; init; } = string.Empty;
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public bool IsSnippet => Kind == ClipKind.Snippet;

    private string? _groupHeader;
    /// <summary>日期分组标题（置顶 / 今天 / 昨天 / 更早），只设在每组第一条上，其余为 null。</summary>
    public string? GroupHeader
    {
        get => _groupHeader;
        set
        {
            if (_groupHeader == value) return;
            _groupHeader = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GroupHeaderVisibility));
        }
    }
    public System.Windows.Visibility GroupHeaderVisibility => _groupHeader is null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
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

    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (_isPinned == value) return;
            _isPinned = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PinColor));
            OnPropertyChanged(nameof(PinGlyph));
            OnPropertyChanged(nameof(PinGeometry));
            OnPropertyChanged(nameof(PinVisibility));
            OnPropertyChanged(nameof(PinTooltip));
        }
    }

    public string PinGlyph => _isPinned ? "\uE840" : "\uE718";

    private static readonly System.Windows.Media.Geometry TextStrokeGeometry = FreezeGeometry(
        "M 14 2 L 6 2 A 2 2 0 0 0 4 4 L 4 20 A 2 2 0 0 0 6 22 L 18 22 A 2 2 0 0 0 20 20 L 20 8 Z M 14 2 L 14 8 L 20 8 M 16 13 L 8 13 M 16 17 L 8 17 M 10 9 L 8 9");

    private static readonly System.Windows.Media.Geometry CodeStrokeGeometry = FreezeGeometry(
        "M 18 16 L 22 12 L 18 8 M 6 8 L 2 12 L 6 16 M 14.5 4 L 9.5 20");

    private static readonly System.Windows.Media.Geometry LinkStrokeGeometry = FreezeGeometry(
        "M 10 13 A 5 5 0 0 0 17.54 13.54 L 20.54 10.54 A 5 5 0 0 0 13.47 3.47 L 11.75 5.18 M 14 11 A 5 5 0 0 0 6.46 10.46 L 3.46 13.46 A 5 5 0 0 0 10.53 20.53 L 12.24 18.82");

    private static readonly System.Windows.Media.Geometry ImageStrokeGeometry = FreezeGeometry(
        "M 5 3 L 19 3 A 2 2 0 0 1 21 5 L 21 19 A 2 2 0 0 1 19 21 L 5 21 A 2 2 0 0 1 3 19 L 3 5 A 2 2 0 0 1 5 3 Z M 11 9 A 2 2 0 1 1 7 9 A 2 2 0 1 1 11 9 M 21 15 L 16 10 L 5 21");

    private static readonly System.Windows.Media.Geometry FileStrokeGeometry = FreezeGeometry(
        "M 20 20 A 2 2 0 0 0 22 18 L 22 8 A 2 2 0 0 0 20 6 L 12.07 6 A 2 2 0 0 1 10.41 5.11 L 9.59 3.89 A 2 2 0 0 0 7.93 3 L 4 3 A 2 2 0 0 0 2 5 L 2 18 A 2 2 0 0 0 4 20 Z");

    private static readonly System.Windows.Media.Geometry ColorStrokeGeometry = FreezeGeometry(
        "M 12 2 A 10 10 0 0 0 2 12 C 2 17.5 6.5 22 12 22 C 12.926 22 13.648 21.254 13.648 20.333 C 13.648 19.904 13.485 19.514 13.222 19.222 C 12.968 18.93 12.805 18.54 12.805 18.111 C 12.805 17.19 13.527 16.444 14.444 16.444 L 16.4 16.4 C 19.49 16.4 22 13.89 22 10.8 C 22 5.94 17.52 2 12 2 Z M 8.2 11.5 A 0.7 0.7 0 1 1 6.8 11.5 A 0.7 0.7 0 1 1 8.2 11.5 M 11.2 7.5 A 0.7 0.7 0 1 1 9.8 7.5 A 0.7 0.7 0 1 1 11.2 7.5 M 16.2 8.5 A 0.7 0.7 0 1 1 14.8 8.5 A 0.7 0.7 0 1 1 16.2 8.5");

    private static readonly System.Windows.Media.Geometry SnippetStrokeGeometry = FreezeGeometry(
        "M 10.5 3.5 C 11 9.5 13 11.5 19 12 C 13 12.5 11 14.5 10.5 20.5 C 10 14.5 8 12.5 2 12 C 8 11.5 10 9.5 10.5 3.5 Z M 19 3 L 19 7 M 17 5 L 21 5 M 19 18 L 19 20 M 18 19 L 20 19");

    private static readonly System.Windows.Media.Geometry PinStrokeGeometry = FreezeGeometry(
        "M 12 17 L 12 22 M 9 10.76 A 2 2 0 0 1 7.89 12.55 L 6.11 13.45 A 2 2 0 0 0 5 15.24 L 5 16 A 1 1 0 0 0 6 17 L 18 17 A 1 1 0 0 0 19 16 L 19 15.24 A 2 2 0 0 0 17.89 13.45 L 16.11 12.55 A 2 2 0 0 1 15 10.76 L 15 7 A 1 1 0 0 1 16 6 A 2 2 0 0 0 16 2 L 8 2 A 2 2 0 0 0 8 6 A 1 1 0 0 1 9 7 Z");

    private static System.Windows.Media.Geometry FreezeGeometry(string pathData)
    {
        var geometry = System.Windows.Media.Geometry.Parse(pathData);
        if (geometry.CanFreeze && !geometry.IsFrozen) geometry.Freeze();
        return geometry;
    }

    public System.Windows.Media.Geometry? PinGeometry => PinStrokeGeometry;

    public System.Windows.Media.Geometry? PinOutlineGeometry => PinStrokeGeometry;

    public System.Windows.Media.Geometry? UnpinnedIconGeometry => PinStrokeGeometry;

    public string PinTooltip => _isPinned ? "取消常用置顶" : "设为常用短语置顶 (📌)";

    public System.Windows.Media.Geometry? IconGeometry => Kind switch
    {
        ClipKind.Image => ImageStrokeGeometry,
        ClipKind.File => FileStrokeGeometry,
        ClipKind.Code => CodeStrokeGeometry,
        ClipKind.Link => LinkStrokeGeometry,
        ClipKind.Color => ColorStrokeGeometry,
        ClipKind.Snippet => SnippetStrokeGeometry,
        _ => TextStrokeGeometry
    };

    public string KindKey => Kind switch
    {
        ClipKind.Code => "code",
        ClipKind.Link => "link",
        ClipKind.Image => "image",
        ClipKind.File => "file",
        ClipKind.Color => "color",
        ClipKind.Snippet => "snippet",
        _ => "text"
    };

    public string KindTagText => Kind switch
    {
        ClipKind.Code => "CODE",
        ClipKind.Link => "URL",
        ClipKind.Image => "IMG",
        ClipKind.File => "FILE",
        ClipKind.Color => "COLOR",
        ClipKind.Snippet => "SNIP",
        _ => "TEXT"
    };

    public string? ColorSwatchHex
    {
        get
        {
            if (Kind != ClipKind.Color || string.IsNullOrWhiteSpace(Text)) return null;
            var raw = Text.Trim();
            if (raw.StartsWith('#')) raw = raw[1..];
            else if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) raw = raw[2..];

            if (raw.Length is not (3 or 6 or 8)) return null;
            foreach (var ch in raw)
            {
                if (!char.IsAsciiHexDigit(ch)) return null;
            }

            if (raw.Length == 3)
            {
                return $"#{raw[0]}{raw[0]}{raw[1]}{raw[1]}{raw[2]}{raw[2]}".ToUpperInvariant();
            }

            return "#" + raw.ToUpperInvariant();
        }
    }

    public System.Windows.Visibility ColorSwatchVisibility =>
        ColorSwatchHex is not null ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public System.Windows.Visibility ThumbnailVisibility => Thumbnail != null ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public System.Windows.Visibility IconVisibility => Thumbnail == null ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public string SourceApp { get; set; } = "Ditto 历史";

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ThumbnailVisibility));
            OnPropertyChanged(nameof(IconVisibility));
        }
    }

    private int? _viewportQuickKey;

    public int? ViewportQuickKey
    {
        get => _viewportQuickKey;
        set
        {
            if (_viewportQuickKey == value) return;
            _viewportQuickKey = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(QuickKeyText));
            OnPropertyChanged(nameof(QuickKeyVisibility));
        }
    }

    // 只有 1~9 能作为快捷编号（Ctrl+数字键选中），其余行不显示编号，避免出现 28、29 这类按不出来的数字
    public string QuickKeyText => ViewportQuickKey is >= 1 and <= 9
        ? ViewportQuickKey.Value.ToString()
        : string.Empty;

    public System.Windows.Visibility QuickKeyVisibility => !string.IsNullOrEmpty(QuickKeyText)
        ? System.Windows.Visibility.Visible
        : System.Windows.Visibility.Collapsed;

    public bool IsSensitive
    {
        get
        {
            if (Kind != ClipKind.Text || string.IsNullOrWhiteSpace(Text)) return false;
            var trimmed = Text.Trim();
            if (trimmed.StartsWith("sk-", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("ghp_", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("ey", StringComparison.OrdinalIgnoreCase) && trimmed.Contains('.')
                || trimmed.Contains("password=", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("passwd=", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("token=", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("api_key", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (trimmed.Length == 18 && trimmed[..17].All(char.IsDigit) && (char.IsDigit(trimmed[17]) || trimmed[17] is 'X' or 'x'))
            {
                return true;
            }
            if (trimmed.Length is >= 16 and <= 19 && trimmed.All(char.IsDigit))
            {
                return true;
            }
            return false;
        }
    }

    public bool IsMasked
    {
        get => _isMasked && IsSensitive;
        set
        {
            if (_isMasked == value) return;
            _isMasked = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayText));
            OnPropertyChanged(nameof(MaskDisplayText));
        }
    }

    public string MaskDisplayText => DisplayText;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string DisplayText
    {
        get
        {
            if (IsSensitive && _isMasked)
            {
                return "••••••••  (隐私敏感信息已自动脱敏，按 Space 预览查看)";
            }

            if (IsSnippet && !string.IsNullOrWhiteSpace(Title)) return Title;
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
            return normalized.Length > 150 || IsTextTruncated ? normalized[..Math.Min(150, normalized.Length)] + "…" : normalized;
        }
    }

    public string DetailText => Kind switch
    {
        ClipKind.Image => ImageWidth > 0 ? $"图像 • {ImageWidth} × {ImageHeight}" : "图像 • 保留原格式",
        ClipKind.File => "文件",
        ClipKind.Code => $"代码 • {TextLength} 字符",
        ClipKind.Link => "网页链接",
        ClipKind.Color => "颜色值",
        ClipKind.Snippet => SnippetDetail,
        _ => $"文本 • {TextLength} 字符"
    };

    public bool IsTextKind => Kind == ClipKind.Text || Kind == ClipKind.Code;

    public bool IsTransformable => Kind is not ClipKind.Image and not ClipKind.File;

    private string SnippetDetail
    {
        get
        {
            var preview = Text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (!string.IsNullOrWhiteSpace(Title) && preview.Length > 0) return "片段 • " + (preview.Length > 60 ? preview[..60] + "…" : preview);
            return SnippetExpander.HasVariables(Text) ? "片段模板 • 含变量" : "片段模板";
        }
    }

    /// <summary>缩略图加载后回填原图尺寸（旧记录没有预存尺寸时）。</summary>
    public void SetImageSize(int width, int height)
    {
        if (width <= 0 || (ImageWidth == width && ImageHeight == height)) return;
        ImageWidth = width;
        ImageHeight = height;
        OnPropertyChanged(nameof(DetailText));
    }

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

    public System.Windows.Media.Brush PinColor => _isPinned
        ? System.Windows.Application.Current?.Resources["AccentBrush"] as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DodgerBlue
        : System.Windows.Application.Current?.Resources["TextSecondaryBrush"] as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.SlateGray;

    public System.Windows.Visibility PinVisibility => _isPinned ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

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

    public void RefreshRelativeTime() => OnPropertyChanged(nameof(RelativeTime));

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public readonly record struct ClipCursor(long CreatedAtUnixMilliseconds, long Id, bool IsPinned = false);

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
    string ContentHash,
    ClipThumbnail? Thumbnail = null);

/// <summary>预生成的列表缩略图（小 PNG）与原图尺寸。</summary>
public sealed record ClipThumbnail(int SourceWidth, int SourceHeight, byte[] Data);
