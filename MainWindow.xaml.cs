using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DittoFlow.Models;
using DittoFlow.Services;
using Forms = System.Windows.Forms;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListViewItem = System.Windows.Controls.ListViewItem;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBox = System.Windows.Controls.TextBox;
using MessageBox = System.Windows.MessageBox;
using MediaColor = System.Windows.Media.Color;
using MediaColorConverter = System.Windows.Media.ColorConverter;

namespace DittoFlow;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private const int HotkeyId = 0xD177;
    private const int PageSize = 100;
    private sealed record HotkeyOption(string Id, string Label, uint Modifiers, uint Key);
    private static readonly IReadOnlyDictionary<string, HotkeyOption> HotkeyOptions = new Dictionary<string, HotkeyOption>(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl_b"] = new("ctrl_b", "Ctrl + B", NativeMethods.ModControl, NativeMethods.VkB),
        ["ctrl_shift_v"] = new("ctrl_shift_v", "Ctrl + Shift + V", NativeMethods.ModControl | NativeMethods.ModShift, NativeMethods.VkV),
        ["alt_space"] = new("alt_space", "Alt + Space", NativeMethods.ModAlt, NativeMethods.VkSpace),
        ["ctrl_backtick"] = new("ctrl_backtick", "Ctrl + `", NativeMethods.ModControl, NativeMethods.VkOem3)
    };
    private readonly bool _keepVisibleForQa;
    private readonly ClipRepository _repository;
    private readonly ClipboardMonitor _monitor;
    private readonly ClipboardWriter _writer;
    private readonly DittoMigrationService _migration;
    private readonly AppSettings _settings;
    private HwndSource? _windowSource;
    private Forms.NotifyIcon? _notifyIcon;
    private CancellationTokenSource? _searchCancellation;
    private ScrollViewer? _clipScrollViewer;
    private IntPtr _foregroundHook;
    private NativeMethods.WinEventProc? _foregroundHookProc; // 持有引用，防止回调委托被 GC 回收
    private OcrService? _ocr;
    private IntPtr _windowHandle;
    private IntPtr _previousForeground;
    private bool _runtimeInitialized;
    private bool _isExiting;
    private bool _isPinnedOnTop;
    private bool _suppressSearchRefresh;
    private bool _suppressFilterChange;
    private bool _suppressSettingsChange;
    private bool _settingsControlsReady;
    private bool _isLoading;
    private bool _hasDeferredNewest;
    private int _loadRequestVersion;
    private int _historyRevision;
    private int _totalCount;
    private ClipCursor? _nextCursor;
    private string? _loadedSearch;
    private string? _loadedFilter;
    private string _searchText = string.Empty;
    private string _filter = "all";
    private string _sectionTitle = "最近记录";
    private string _resultSummary = "读取中…";
    private string _hotkeyLabel = "Ctrl + B";
    private string _hotkeyStatusText = "从当前应用打开面板";
    private string? _activeHotkeyId;
    private double _rowHeight = 56;
    private ClipItem? _selectedItem;
    private ClipItem? _currentPreviewItem;
    private DispatcherTimer? _toastTimer;
    private DateTimeOffset _lastShownAt = DateTimeOffset.MinValue;
    private readonly PasteQueueManager _pasteQueue;
    private PasteQueueHud? _pasteHud;
    private string? _detectedQrText;
    private Func<string>? _currentQuickFormatAction;

    public MainWindow(bool keepVisibleForQa)
    {
        _keepVisibleForQa = keepVisibleForQa;
        _repository = new ClipRepository();
        _monitor = new ClipboardMonitor();
        _writer = new ClipboardWriter(_repository, _monitor);
        // 面板已隐藏，用托盘气泡提示，而不是悄无声息地失败
        _writer.PasteFailed += message => Dispatcher.BeginInvoke(() =>
            _notifyIcon?.ShowBalloonTip(3000, "Ditto Flow", message, Forms.ToolTipIcon.Warning));
        _migration = new DittoMigrationService(_repository);
        _settings = new AppSettings();
        _pasteQueue = new PasteQueueManager(_writer, Dispatcher);
        _pasteQueue.StepChanged += (cur, total, item) =>
        {
            EnsurePasteHud().ShowStep(cur, total, item.DisplayText);
            ShowToast($"连粘流水线: ({cur}/{total}) 已就绪", "\uE8A5");
        };
        _pasteQueue.Completed += (total) =>
        {
            EnsurePasteHud().ShowCompleted(total);
            ShowToast($"连粘流水线已全部完成 (共 {total} 项)", "\uE73E");
        };
        _pasteQueue.Cancelled += () =>
        {
            EnsurePasteHud().ShowCancelled();
            ShowToast("连粘流水线已取消", "\uE711");
        };

        Commands =
        [
            new("显示全部", "清除筛选", "\uE8A9", "all"),
            new("只看文本", "type:text", "\uE8D2", "text"),
            new("只看图片", "type:image", "\uEB9F", "image"),
            new("只看文件", "type:file", "\uE8A5", "file"),
            new("只看常用", "is:pinned", "\uE718", "pinned"),
            new("只看收藏", "is:favorite", "\uE718", "favorite"),
            new("片段模板", "{日期} {剪贴板} 变量", "\uE70B", "snippet"),
            new("新建片段", "保存常用模板", "\uE710", "new-snippet"),
            new("暂停 / 恢复记录", "Ctrl+Space", "\uE83D", "recording"),
            new("刷新列表", "重新读取本地历史", "\uE72C", "refresh")
        ];
        InitializeComponent();
        DataContext = this;
        ApplyAppearanceSettings();
        InitializeThemeTimer();
        SynchronizeSettingsControls();
        _settingsControlsReady = true;
    }

    private PasteQueueHud EnsurePasteHud() => _pasteHud ??= new PasteQueueHud();

    public ObservableCollection<ClipItem> Items { get; } = [];
    public ObservableCollection<CommandItem> Commands { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public string SearchText { get => _searchText; set { if (_searchText == value) return; _searchText = value; OnPropertyChanged(); } }
    public string SectionTitle { get => _sectionTitle; private set { _sectionTitle = value; OnPropertyChanged(); } }
    public string ResultSummary { get => _resultSummary; private set { _resultSummary = value; OnPropertyChanged(); } }
    public string HotkeyLabel { get => _hotkeyLabel; private set { _hotkeyLabel = value; OnPropertyChanged(); } }
    public string HotkeyStatusText { get => _hotkeyStatusText; private set { _hotkeyStatusText = value; OnPropertyChanged(); } }
    public double RowHeight { get => _rowHeight; private set { _rowHeight = value; OnPropertyChanged(); } }
    public string DatabasePath => _repository.DatabasePath;
    public int HistoryLimit => _settings.HistoryLimit;
    public bool StartWithWindows
    {
        get => _settings.StartWithWindows;
        set { if (_settings.StartWithWindows == value) return; _settings.StartWithWindows = value; OnPropertyChanged(); }
    }
    public string ThemeTooltip => _settings.ThemeMode switch
    {
        "light" => "当前：浅色模式 (点击切换为夜间深色)",
        "dark" => "当前：夜间深色模式 (点击切换为自动模式)",
        _ => $"当前：自动模式 ({(_isDarkModeApplied ? "夜间深色" : "日间浅色")} · 随19:00~07:00/系统自适应)"
    };
    public string ThemeIconGlyph => _settings.ThemeMode switch
    {
        "light" => "\uE706",
        "dark" => "\uE708",
        _ => "\uE774"
    };
    public System.Windows.Media.Geometry? ThemeGeometry => _settings.ThemeMode switch
    {
        "light" => System.Windows.Application.Current?.Resources["IconSunGeometry"] as System.Windows.Media.Geometry,
        "dark" => System.Windows.Application.Current?.Resources["IconMoonGeometry"] as System.Windows.Media.Geometry,
        _ => System.Windows.Application.Current?.Resources["IconGlobeGeometry"] as System.Windows.Media.Geometry
    };
    public string RecordingText => _monitor.IsPaused ? "已暂停记录" : "暂停记录";
    public string RecordingIcon => _monitor.IsPaused ? "\uE768" : "\uE83D";
    public System.Windows.Media.Brush RecordingColor => _monitor.IsPaused
        ? new SolidColorBrush((MediaColor)MediaColorConverter.ConvertFromString("#FF453A"))
        : System.Windows.Application.Current.Resources["AccentBrush"] as System.Windows.Media.Brush
          ?? new SolidColorBrush((MediaColor)MediaColorConverter.ConvertFromString("#0088FF"));
    public ClipItem? SelectedItem
    {
        get => _selectedItem;
        set { if (ReferenceEquals(_selectedItem, value)) return; _selectedItem = value; OnPropertyChanged(); }
    }
    public string AppVersionText
    {
        get
        {
            var version = typeof(MainWindow).Assembly.GetName().Version;
            return version is not null
                ? $"Ditto Flow {version.Major}.{version.Minor}.{version.Build} · 本机离线"
                : "Ditto Flow 2.4.2 · 本机离线";
        }
    }

    public void InitializeRuntime()
    {
        if (_runtimeInitialized) return;
        var helper = new WindowInteropHelper(this);
        _windowHandle = helper.EnsureHandle();
        _writer.OwnerWindow = _windowHandle;
        _windowSource = HwndSource.FromHwnd(_windowHandle);
        if (_windowSource?.CompositionTarget is { } compositionTarget)
            compositionTarget.BackgroundColor = Colors.Transparent;
        NativeMethods.SetWindowMatteAndCorners(_windowHandle, _isDarkModeApplied);
        _windowSource?.AddHook(WindowMessageHook);
        NativeMethods.AddClipboardFormatListener(_windowHandle);
        RegisterInitialHotkey();
        // 前台窗口切换由系统事件推送，取代每 250ms 轮询一次 GetForegroundWindow
        _foregroundHookProc = OnForegroundChanged;
        _foregroundHook = NativeMethods.SetWinEventHook(
            NativeMethods.EventSystemForeground, NativeMethods.EventSystemForeground, IntPtr.Zero, _foregroundHookProc,
            0, 0, NativeMethods.WineventOutOfContext | NativeMethods.WineventSkipOwnProcess);
        var initialForeground = NativeMethods.GetForegroundWindow();
        if (IsPasteTarget(initialForeground)) _previousForeground = initialForeground;
        InitializeTrayIcon();
        _runtimeInitialized = true;
        _ = InitializeDataAsync();
        _ = Task.Run(() => CleanTempImageCache(TimeSpan.FromHours(12)));
    }

    // “复制为文件”/拖拽导出的截图会落到 %TEMP%，可能含敏感内容：启动时清理过期文件，退出时清理拖拽缓存
    private static void CleanTempImageCache(TimeSpan maxAge)
    {
        foreach (var folder in new[] { "Cache", "DragCache" })
        {
            try
            {
                var dir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "DittoFlow", folder));
                if (!dir.Exists) continue;
                foreach (var file in dir.EnumerateFiles("*.png"))
                {
                    try { if (DateTime.UtcNow - file.LastWriteTimeUtc >= maxAge) file.Delete(); } catch { }
                }
            }
            catch { }
        }
    }

    private async Task InitializeDataAsync()
    {
        try
        {
            // 旧库大量空闲页：首次运行先备份再压缩（只发生一次，之后由 auto_vacuum 增量回收）
            var compact = await _repository.CompactIfNeededAsync();
            if (compact.Compacted) App.LogDebug($"Compacted history.db {compact.BytesBefore} -> {compact.BytesAfter}");
        }
        catch (Exception exception) { App.LogDebug($"Compact failed: {exception.Message}"); }
        try
        {
            ResultSummary = "正在迁移历史…";
            await _migration.MigrateOnceAsync(_settings.HistoryLimit);
        }
        catch (Exception exception)
        {
            Debug.WriteLine(exception);
            ResultSummary = "历史迁移失败，新记录仍可使用";
        }
        await LoadFirstPageAsync(false);
        if (!IsVisible) TrimWorkingSet();
        _ = Task.Run(async () =>
        {
            try
            {
                await _repository.TrimAsync(_settings.HistoryLimit);
                var filled = await _repository.BackfillPinyinAsync();
                if (filled > 0)
                {
                    App.LogDebug($"Pinyin backfilled for {filled} clips");
                    _ = Dispatcher.BeginInvoke(() => { if (!IsVisible) ScheduleIdleTrim(); });
                }
            }
            catch (Exception exception) { App.LogDebug($"Background maintenance failed: {exception.Message}"); }
        });
        EnsureOcr()?.Schedule(TimeSpan.FromSeconds(20));
    }

    /// <summary>设置里关闭识别或系统不支持时返回 null。</summary>
    private OcrService? EnsureOcr()
    {
        if (!_settings.OcrEnabled) return null;
        if (_ocr is null)
        {
            _ocr = new OcrService(_repository);
            _ocr.Recognized += (id, text) => Dispatcher.BeginInvoke(() =>
            {
                if (_currentPreviewItem?.Id == id && PreviewPanel.Visibility == Visibility.Visible) ShowOcrText(text);
            });
            // 识别时逐张读入原图，结束后按隐藏空闲策略整理一次，避免大数组长期占着内存
            _ocr.BatchCompleted += () => Dispatcher.BeginInvoke(() => { if (!IsVisible) ScheduleIdleTrim(); });
        }
        return _ocr.IsAvailable ? _ocr : null;
    }

    public async void ShowPanel(IntPtr requestedForeground = default)
    {
        // 快捷键唤出时前台就是要粘贴的程序；从托盘图标/开始菜单唤出时前台是任务栏等外壳窗口，
        // 这时沿用前台事件记录的上一个真实程序，避免把内容“粘贴”到任务栏上
        var foreground = requestedForeground != IntPtr.Zero ? requestedForeground : NativeMethods.GetForegroundWindow();
        if (IsPasteTarget(foreground)) _previousForeground = foreground;
        _lastShownAt = DateTimeOffset.UtcNow;
        _idleTrimTimer?.Stop();
        CheckAutoTheme();
        _themeAutoCheckTimer?.Start();
        PositionBottomCenter();
        App.LogDebug($"ShowPanel: Left={Left}, Top={Top}, Width={ActualWidth}, Height={ActualHeight}, Topmost={Topmost}, IsVisible={IsVisible}");
        Topmost = true;
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        Activate();
        if (_windowHandle != IntPtr.Zero)
        {
            NativeMethods.SetForegroundWindow(_windowHandle);
        }

        if (!_keepVisibleForQa && !Environment.GetCommandLineArgs().Contains("--qa", StringComparer.OrdinalIgnoreCase))
        {
            var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(220)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            var slideUp = new System.Windows.Media.Animation.DoubleAnimation(24.0, 0.0, new Duration(TimeSpan.FromMilliseconds(260)))
            {
                EasingFunction = new System.Windows.Media.Animation.BackEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Amplitude = 0.28 }
            };
            var scale = new System.Windows.Media.Animation.DoubleAnimation(0.92, 1.0, new Duration(TimeSpan.FromMilliseconds(260)))
            {
                EasingFunction = new System.Windows.Media.Animation.BackEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Amplitude = 0.28 }
            };

            RootGlass.BeginAnimation(UIElement.OpacityProperty, fadeIn);
            WindowTranslate.BeginAnimation(TranslateTransform.YProperty, slideUp);
            WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
            WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        }

        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
        _pendingRowEntrance = !_keepVisibleForQa;
        // 历史没有变化且列表就是当前查询的结果时，不再每次唤出都整页重查数据库，只刷新相对时间
        if (!_hasDeferredNewest && !_isLoading && Items.Count > 0 && Items.Count <= PageSize
            && string.Equals(_loadedSearch, CurrentQuery(), StringComparison.Ordinal)
            && string.Equals(_loadedFilter, _filter, StringComparison.Ordinal))
        {
            foreach (var item in Items) item.RefreshRelativeTime();
            AssignGroupHeaders(); // 跨过零点后“今天”要变成“昨天”
            SelectedItem ??= Items.FirstOrDefault();
            if (SelectedItem is not null) ClipList.ScrollIntoView(SelectedItem);
            if (_pendingRowEntrance) { _pendingRowEntrance = false; AnimateRowsEntrance(); }
            return;
        }
        await LoadFirstPageAsync(true);
    }

    public void SetQaSearch(string value)
    {
        SearchText = value;
        SearchBox.Text = value;
        SearchBox.CaretIndex = value.Length;
    }

    public void SetPreviewTheme(string mode)
    {
        _settings.ThemeMode = mode;
        ApplyAppearanceSettings();
    }

    public async Task RenderPreviewAsync(string outputPath, bool showSettings, string settingsPage = "general", bool showQuickLook = false, bool showQr = false, string? switchFilter = null, bool showSnippetEditor = false)
    {
        RootGlass.BeginAnimation(UIElement.OpacityProperty, null);
        WindowTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RootGlass.Opacity = 1.0;
        WindowTranslate.Y = 0;
        WindowScale.ScaleX = 1.0;
        WindowScale.ScaleY = 1.0;
        await LoadFirstPageAsync(false);
        if (switchFilter is not null)
        {
            // 走真实的点击路径：滑块动画 + 行错峰入场，用于离屏验证动画结束后的最终状态
            await Dispatcher.Yield(DispatcherPriority.Background);
            var chip = FilterBar.Children.OfType<RadioButton>().FirstOrDefault(candidate => Equals(candidate.Tag, switchFilter));
            if (chip is not null) chip.IsChecked = true;
            await Task.Delay(300);
        }
        SettingsPanel.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        if (showSettings)
        {
            SettingsPanel.Opacity = 1.0;
            SettingsSheetTranslate.Y = 0;
            SettingsSheetScale.ScaleX = 1.0;
            SettingsSheetScale.ScaleY = 1.0;
            SynchronizeSettingsControls();
            SelectSettingsPage(settingsPage, animate: false);
        }
        else if (showSnippetEditor)
        {
            var snippet = Items.FirstOrDefault(item => item.IsSnippet);
            OpenSnippetEditor(snippet, animate: false);
            if (snippet is null)
            {
                SnippetTitleBox.Text = "周报开头";
                SnippetBodyBox.Text = "{日期} {星期} 工作周报\n本周完成：{剪贴板}";
            }
        }
        else if (showQuickLook && Items.Count > 0)
        {
            await ShowPreviewAnimated(Items[0]);
            PreviewPanel.BeginAnimation(UIElement.OpacityProperty, null);
            PreviewSheetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            PreviewSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PreviewSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            PreviewPanel.Opacity = 1.0;
            PreviewSheetTranslate.Y = 0;
            PreviewSheetScale.ScaleX = 1.0;
            PreviewSheetScale.ScaleY = 1.0;
            if (showQr)
            {
                ToggleQrOverlayButton_Click(this, new RoutedEventArgs());
            }
        }
        UpdateLayout();
        await Task.Delay(900); // 等待行操作按钮错峰弹出动画 (最长约 700ms) 结束后再截图
        await Dispatcher.Yield(DispatcherPriority.Render);
        var dpi = VisualTreeHelper.GetDpi(this);
        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX)),
            Math.Max(1, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY)),
            dpi.PixelsPerInchX,
            dpi.PixelsPerInchY,
            PixelFormats.Pbgra32);
        bitmap.Render(this);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        await using var stream = File.Create(outputPath);
        encoder.Save(stream);
    }

    public void AllowPreviewExit() => _isExiting = true;

    private async Task LoadFirstPageAsync(bool preserveSelection)
    {
        var requestVersion = ++_loadRequestVersion;
        var historyRevision = _historyRevision;
        var query = CurrentQuery();
        var filter = _filter;
        var selectedId = preserveSelection ? SelectedItem?.Id : null;
        _isLoading = true;
        ResultSummary = "读取中…";
        try
        {
            var page = await _repository.GetClipsAsync(query, filter, null, PageSize, _searchCancellation?.Token ?? default);
            if (requestVersion != _loadRequestVersion) return;
            StopScrollTicker();
            _targetScrollOffset = -1;
            Items.Clear();
            foreach (var item in page.Items) { item.RowNumber = Items.Count + 1; Items.Add(item); }
            _nextCursor = page.NextCursor;
            _totalCount = page.TotalCount;
            _loadedSearch = query;
            _loadedFilter = filter;
            _hasDeferredNewest = _historyRevision != historyRevision;
            SelectedItem = selectedId is null ? Items.FirstOrDefault() : Items.FirstOrDefault(item => item.Id == selectedId) ?? Items.FirstOrDefault();
            UpdateResultState();
            if (_pendingRowEntrance) { _pendingRowEntrance = false; AnimateRowsEntrance(); }
            await LoadVisibleThumbnailsAsync();
            if (_hasDeferredNewest && IsVisible && (_clipScrollViewer?.VerticalOffset ?? 0) <= 1)
                _ = Dispatcher.BeginInvoke(new Action(() => _ = LoadFirstPageAsync(true)), DispatcherPriority.Background);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (requestVersion == _loadRequestVersion) { ResultSummary = "读取失败"; EmptyState.Visibility = Visibility.Visible; }
            Debug.WriteLine(exception);
        }
        finally { if (requestVersion == _loadRequestVersion) _isLoading = false; }
    }

    private async Task LoadNextPageAsync()
    {
        if (_isLoading || _nextCursor is null) return;
        _isLoading = true;
        var cursor = _nextCursor;
        var requestVersion = _loadRequestVersion;
        try
        {
            var page = await _repository.GetClipsAsync(CurrentQuery(), _filter, cursor, PageSize);
            if (requestVersion != _loadRequestVersion) return;
            foreach (var item in page.Items) { item.RowNumber = Items.Count + 1; Items.Add(item); }
            _nextCursor = page.NextCursor;
            if (page.TotalCount >= 0) _totalCount = page.TotalCount;
            UpdateResultState();
            await LoadVisibleThumbnailsAsync();
        }
        catch (Exception exception) { Debug.WriteLine(exception); }
        finally { _isLoading = false; }
    }

    private async Task EnsureCurrentResultsAsync()
    {
        var query = CurrentQuery();
        if (string.Equals(_loadedSearch, query, StringComparison.Ordinal) && string.Equals(_loadedFilter, _filter, StringComparison.Ordinal)) return;
        _searchCancellation?.Cancel();
        _searchCancellation = null;
        await LoadFirstPageAsync(false);
    }

    private string CurrentQuery() => SearchBox.Text.StartsWith('>') ? string.Empty : SearchBox.Text;

    private void UpdateResultState()
    {
        AssignGroupHeaders();
        NewSnippetButton.Visibility = _filter == "snippet" ? Visibility.Visible : Visibility.Collapsed;
        ResultSummary = _nextCursor is null ? $"{_totalCount} 项" : $"已显示 {Items.Count} / {_totalCount} 项";
        var showEmpty = Items.Count == 0 && CommandPanel.Visibility != Visibility.Visible;
        var wasEmptyVisible = EmptyState.Visibility == Visibility.Visible;
        EmptyState.Visibility = showEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (showEmpty && !wasEmptyVisible) AnimateEmptyState();
    }

    /// <summary>按“置顶 / 今天 / 昨天 / 更早”分组：只在每组第一行显示组标题。常用、片段筛选下全是同一类，不显示。</summary>
    private void AssignGroupHeaders()
    {
        var grouped = _filter is not ("pinned" or "snippet");
        var today = DateTime.Today;
        string? previous = null;
        foreach (var item in Items)
        {
            string? group = null;
            if (grouped)
            {
                var day = item.CreatedAt.LocalDateTime.Date;
                group = item.IsPinned ? "置顶" : day == today ? "今天" : day == today.AddDays(-1) ? "昨天" : "更早";
            }
            item.GroupHeader = group is not null && group != previous ? group : null;
            previous = group;
        }
    }

    // 空状态出现时：整体淡入上浮，图标弹性放大
    private void AnimateEmptyState()
    {
        var ease = new System.Windows.Media.Animation.BackEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Amplitude = 0.5 };
        EmptyState.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(240))));
        EmptyStateTranslate.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(12, 0, new Duration(TimeSpan.FromMilliseconds(360))) { EasingFunction = ease });
        var iconEase = new System.Windows.Media.Animation.ElasticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Oscillations = 1, Springiness = 4 };
        EmptyIconScale.BeginAnimation(ScaleTransform.ScaleXProperty, new System.Windows.Media.Animation.DoubleAnimation(0.5, 1, new Duration(TimeSpan.FromMilliseconds(560))) { EasingFunction = iconEase });
        EmptyIconScale.BeginAnimation(ScaleTransform.ScaleYProperty, new System.Windows.Media.Animation.DoubleAnimation(0.5, 1, new Duration(TimeSpan.FromMilliseconds(560))) { EasingFunction = iconEase });
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == NativeMethods.WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            App.LogDebug("WindowMessageHook: WmHotkey received, calling ShowPanel()");
            ShowPanel();
            handled = true;
        }
        else if (message == NativeMethods.WmClipboardUpdate)
        {
            var source = GetForegroundAppInfo();
            _ = HandleClipboardUpdateAsync(source.Label, source.ProcessName);
        }
        return IntPtr.Zero;
    }

    private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint threadId, uint time)
    {
        if (IsVisible || !IsPasteTarget(hwnd)) return;
        _previousForeground = hwnd;
    }

    // 任务栏、托盘溢出区、开始菜单/搜索、Alt+Tab 切换器：只是途经的外壳窗口，不能作为粘贴目标
    private static readonly HashSet<string> ShellWindowClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland",
        "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow", "MultitaskingViewFrame", "ForegroundStaging"
    };

    private bool IsPasteTarget(IntPtr window)
    {
        if (window == IntPtr.Zero || !NativeMethods.IsWindow(window) || !NativeMethods.IsWindowVisible(window)) return false;
        var root = NativeMethods.GetAncestor(window, NativeMethods.GaRoot);
        if (root != IntPtr.Zero) window = root;
        if (window == _windowHandle) return false;
        NativeMethods.GetWindowThreadProcessId(window, out var processId);
        if (processId == Environment.ProcessId) return false;
        return !ShellWindowClasses.Contains(NativeMethods.GetWindowClassName(window));
    }

    private static string ProcessNameOf(IntPtr window)
    {
        try
        {
            if (window == IntPtr.Zero) return string.Empty;
            NativeMethods.GetWindowThreadProcessId(window, out var processId);
            if (processId == 0 || processId == Environment.ProcessId) return string.Empty;
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch { return string.Empty; }
    }

    /// <summary>目标程序的粘贴规则（设置里的“纯文本 / 去首尾空白”程序列表）。</summary>
    private PasteRule CurrentPasteRule() => _settings.ResolvePasteRule(ProcessNameOf(_previousForeground));

    /// <summary>列表只存 300 字前缀；粘贴、转换、预览前取完整正文。</summary>
    private async Task<string> GetFullTextAsync(ClipItem item) =>
        item.IsTextTruncated ? await _repository.GetTextAsync(item.Id) : item.Text;

    private async Task HandleClipboardUpdateAsync(string source, string processName)
    {
        try
        {
            if (_settings.IsProcessExcluded(processName, source)) return;
            var snapshot = await _monitor.CaptureAsync(source);
            if (snapshot is null) return;
            var write = await _repository.AddSnapshotAsync(snapshot, _settings.HistoryLimit);
            _historyRevision++;
            _hasDeferredNewest = true;
            if (write.IsNew && snapshot.Kind == ClipKind.Image) EnsureOcr()?.Schedule(TimeSpan.FromSeconds(4));
            if (!IsVisible) return;
            if (_isLoading) return;
            if (_filter != "all" || !string.IsNullOrWhiteSpace(CurrentQuery())) { _hasDeferredNewest = true; return; }
            EnsureScrollViewer();
            if ((_clipScrollViewer?.VerticalOffset ?? 0) > 8)
            {
                _hasDeferredNewest = true;
                ResultSummary = "有新记录 · 回到顶部后显示";
                return;
            }
            var item = await _repository.GetClipAsync(write.Id);
            if (item is null) return;
            var existing = Items.FirstOrDefault(candidate => candidate.Id == item.Id);
            if (existing is not null) Items.Remove(existing);
            var currentRevision = _historyRevision;
            _hasDeferredNewest = false;
            Items.Insert(0, item);
            RenumberItems();
            if (write.IsNew) _totalCount++;
            if (Items.Count > PageSize && _nextCursor is not null) Items.RemoveAt(Items.Count - 1);
            UpdateResultState();
            if (item.Kind == ClipKind.Image) await LoadThumbnailAsync(item);
            if (_historyRevision != currentRevision) _hasDeferredNewest = true;
        }
        catch (Exception exception) { Debug.WriteLine(exception); }
    }

    private async void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchText = SearchBox.Text;
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        var commandMode = SearchBox.Text.StartsWith('>');
        if (commandMode && CommandPanel.Visibility != Visibility.Visible)
        {
            CommandPanel.Visibility = Visibility.Visible;
            var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(140)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            var slide = new System.Windows.Media.Animation.DoubleAnimation(-8.0, 0.0, new Duration(TimeSpan.FromMilliseconds(140)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            CommandPanel.BeginAnimation(UIElement.OpacityProperty, fadeIn);
            CommandPanelTranslate.BeginAnimation(TranslateTransform.YProperty, slide);
        }
        else if (!commandMode)
        {
            CommandPanel.Visibility = Visibility.Collapsed;
        }
        EmptyState.Visibility = Visibility.Collapsed;
        if (_suppressSearchRefresh) return;
        _searchCancellation?.Cancel();
        // 置空已取消的 CTS，否则命令模式里执行的筛选/刷新会拿到已取消的 token 而静默失败
        if (commandMode) { _searchCancellation = null; CommandList.SelectedIndex = 0; return; }
        SelectedItem = null;
        _searchCancellation = new CancellationTokenSource();
        try { await Task.Delay(140, _searchCancellation.Token); await LoadFirstPageAsync(false); }
        catch (OperationCanceledException) { }
    }

    private void SearchBox_FocusChanged(object sender, RoutedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;
    }
    private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private async void FilterChip_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressFilterChange || !IsLoaded || sender is not RadioButton { Tag: string filter }) return;
        _filter = filter;
        SectionTitle = FilterTitle(filter);
        MoveFilterIndicator(animate: true);
        _pendingRowEntrance = true;
        await LoadFirstPageAsync(false);
    }

    private void FilterBar_SizeChanged(object sender, SizeChangedEventArgs e) => MoveFilterIndicator(animate: false);

    // 把强调色滑块移动到当前选中的分类芯片下方；animate=false 用于首次布局/尺寸变化时直接对齐
    private void MoveFilterIndicator(bool animate)
    {
        var chip = FilterBar.Children.OfType<RadioButton>().FirstOrDefault(candidate => candidate.IsChecked == true);
        if (chip is null || chip.ActualWidth <= 0) return;
        var x = chip.TransformToAncestor(FilterBar).Transform(new System.Windows.Point(0, 0)).X;
        if (!animate)
        {
            FilterIndicatorTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            FilterIndicator.BeginAnimation(WidthProperty, null);
            FilterIndicatorTranslate.X = x;
            FilterIndicator.Width = chip.ActualWidth;
            return;
        }
        var ease = new System.Windows.Media.Animation.BackEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Amplitude = 0.32 };
        var duration = new Duration(TimeSpan.FromMilliseconds(340));
        FilterIndicatorTranslate.BeginAnimation(TranslateTransform.XProperty, new System.Windows.Media.Animation.DoubleAnimation(x, duration) { EasingFunction = ease });
        FilterIndicator.BeginAnimation(WidthProperty, new System.Windows.Media.Animation.DoubleAnimation(chip.ActualWidth, duration) { EasingFunction = ease });
    }

    private bool _pendingRowEntrance;

    // 列表重新载入后，可见的行依次淡入上浮（错峰 28ms），只作用于当前已生成的行容器，开销很小
    private void AnimateRowsEntrance()
    {
        if (!IsVisible || Items.Count == 0) return;
        ClipList.UpdateLayout();
        var order = 0;
        for (var index = 0; index < Items.Count && order < 12; index++)
        {
            if (ClipList.ItemContainerGenerator.ContainerFromIndex(index) is not ListViewItem row || !row.IsVisible) continue;
            var delay = TimeSpan.FromMilliseconds(28 * order++);
            var fade = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames();
            fade.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteDoubleKeyFrame(0, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.Zero)));
            fade.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteDoubleKeyFrame(0, System.Windows.Media.Animation.KeyTime.FromTimeSpan(delay)));
            fade.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(1, System.Windows.Media.Animation.KeyTime.FromTimeSpan(delay + TimeSpan.FromMilliseconds(220)),
                new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }));
            var rise = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames();
            rise.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteDoubleKeyFrame(14, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.Zero)));
            rise.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteDoubleKeyFrame(14, System.Windows.Media.Animation.KeyTime.FromTimeSpan(delay)));
            rise.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(0, System.Windows.Media.Animation.KeyTime.FromTimeSpan(delay + TimeSpan.FromMilliseconds(320)),
                new System.Windows.Media.Animation.BackEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Amplitude = 0.4 }));
            var translate = new TranslateTransform();
            row.RenderTransform = translate;
            row.BeginAnimation(UIElement.OpacityProperty, fade);
            translate.BeginAnimation(TranslateTransform.YProperty, rise);
        }
    }

    private async void PasteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ClipItem item })
        {
            if (!ClipList.SelectedItems.Contains(item))
            {
                SelectedItem = item;
            }
        }
        await PasteSelectedAsync();
    }
    private async void PasteSelectedMenu_Click(object sender, RoutedEventArgs e) => await PasteSelectedAsync();
    private async void PastePlainTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ClipItem item })
        {
            if (!ClipList.SelectedItems.Contains(item))
            {
                SelectedItem = item;
            }
        }
        await PastePlainTextAsync();
    }
    private async void PastePlainTextMenu_Click(object sender, RoutedEventArgs e) => await PastePlainTextAsync();
    private async void CleanFormatButton_Click(object sender, RoutedEventArgs e) => await PasteTransformedAsync(TextTransforms.CleanWhitespace);
    private async void MergeWhitespaceButton_Click(object sender, RoutedEventArgs e) => await PasteTransformedAsync(TextTransforms.MergeWhitespace);
    private async void ToggleCaseButton_Click(object sender, RoutedEventArgs e) => await PasteTransformedAsync(TextTransforms.ToggleCase);

    private async Task PasteSelectedAsync()
    {
        var selectedItems = ClipList.SelectedItems.Cast<ClipItem>().ToList();
        var rule = CurrentPasteRule();
        if (selectedItems.Count > 1)
        {
            // 按列表从上到下的顺序
            var ordered = Items.Where(it => selectedItems.Contains(it)).ToList();
            if (ordered.Count == 0) ordered = selectedItems;

            HidePanel();
            try
            {
                // 全部是文件：合并成一个多文件列表粘贴
                if (ordered.All(it => it.Kind == ClipKind.File))
                {
                    var filePaths = new List<string>();
                    foreach (var f in ordered) filePaths.AddRange(await _repository.GetFilePathsAsync(f.Id));
                    if (filePaths.Count > 0)
                    {
                        await _writer.PasteFilesAsync(filePaths, _previousForeground);
                        return;
                    }
                }

                // 其余情况：按换行合并正文（片段先展开变量）
                var texts = new List<string>();
                foreach (var item in ordered)
                {
                    var text = item.IsSnippet ? await _writer.ExpandSnippetAsync(item.Id) : await GetFullTextAsync(item);
                    if (!string.IsNullOrEmpty(text)) texts.Add(text);
                }
                if (texts.Count > 0)
                {
                    var merged = string.Join(Environment.NewLine, texts);
                    if (rule.HasFlag(PasteRule.Trim)) merged = merged.Trim();
                    await _writer.PasteTextAsync(merged, _previousForeground);
                }
            }
            catch (Exception exception)
            {
                Debug.WriteLine(exception);
            }
            return;
        }

        var selected = SelectedItem ?? selectedItems.FirstOrDefault();
        if (selected is null) return;
        HidePanel();
        try { await _writer.PasteItemAsync(selected, _previousForeground, rule); }
        catch (Exception exception) { Debug.WriteLine(exception); }
    }

    private async Task PasteTransformedAsync(Func<string, string> transform)
    {
        var selected = SelectedItem;
        if (selected is null || !selected.IsTransformable || string.IsNullOrWhiteSpace(selected.Text)) return;
        HidePanel();
        try { await _writer.PasteTextAsync(transform(await GetFullTextAsync(selected)), _previousForeground); }
        catch (Exception exception) { Debug.WriteLine(exception); }
    }

    private async Task PastePlainTextAsync()
    {
        var selected = SelectedItem;
        if (selected is null || !selected.IsTransformable || string.IsNullOrEmpty(selected.Text)) return;
        HidePanel();
        try
        {
            var text = selected.IsSnippet ? await _writer.ExpandSnippetAsync(selected.Id) : await GetFullTextAsync(selected);
            if (CurrentPasteRule().HasFlag(PasteRule.Trim)) text = text.Trim();
            await _writer.PasteTextAsync(text, _previousForeground);
        }
        catch (Exception exception) { Debug.WriteLine(exception); }
    }

    private async void FavoriteButton_Click(object sender, RoutedEventArgs e) { if (sender is Button { Tag: ClipItem item }) await ToggleFavoriteAsync(item); }
    private async Task ToggleFavoriteAsync(ClipItem item)
    {
        item.IsFavorite = !item.IsFavorite;
        await _repository.SetFavoriteAsync(item.Id, item.IsFavorite);
        if (_filter == "favorite" && !item.IsFavorite) await LoadFirstPageAsync(false);
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T parent) return parent;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (button.DataContext is ClipItem clip)
        {
            SelectedItem = clip;
            if (!ClipList.SelectedItems.Contains(clip))
            {
                ClipList.SelectedItems.Clear();
                ClipList.SelectedItems.Add(clip);
            }
        }
        var menu = (ContextMenu)Resources["SharedClipContextMenu"];
        var transformable = SelectedItem?.IsTransformable == true;
        foreach (var item in menu.Items.OfType<MenuItem>().Where(item => Equals(item.Tag, "Transform")))
            item.IsEnabled = transformable;
        button.ContextMenu = menu;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = false;
        menu.IsOpen = true;
    }

    private void ClipList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(ClipList, source) is ListViewItem item)
        {
            if (!item.IsSelected)
            {
                ClipList.SelectedItem = item.DataContext;
            }
        }
        var menu = (ContextMenu)Resources["SharedClipContextMenu"];
        var transformable = SelectedItem?.IsTransformable == true;
        foreach (var mi in menu.Items.OfType<MenuItem>().Where(it => Equals(it.Tag, "Transform")))
            mi.IsEnabled = transformable;
    }

    private async void CopyAsFileMenu_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is null) return;
        var success = await _writer.CopyAsFileAsync(SelectedItem.Id);
        if (success)
        {
            ShowToast("已按文件形式复制到剪贴板", "\uE8A5");
        }
    }

    private async void QuickKeyBadge_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ClipItem item })
        {
            SelectedItem = item;
            await CopySelectedAsync();
            ShowToast($"已复制快捷项 [{item.QuickKeyText}]");
        }
    }

    private System.Windows.Point _dragStartPoint;
    private bool _isDragging;
    private bool _dragPendingOnSelectedItem;
    private ListViewItem? _dragPendingItem;
    private ModifierKeys _dragPendingModifier;

    private void ClipList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        _dragPendingOnSelectedItem = false;
        _dragPendingItem = null;

        if (e.OriginalSource is DependencyObject source)
        {
            // 如果用户点击的是按钮、可交互徽章或已有右键菜单的元素，绝不拦截拖拽，允许原生 Click 事件顺利派发
            if (FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(source) != null ||
                (source is FrameworkElement fe && (fe.Cursor == System.Windows.Input.Cursors.Hand || fe.ContextMenu != null)))
            {
                return;
            }

            if (ItemsControl.ContainerFromElement(ClipList, source) is ListViewItem item && item.IsSelected)
            {
                // 如果用户按住的是已经选中的条目行体，拦截默认按下取消选择的行为，以等待后续可能的拖拽
                _dragPendingOnSelectedItem = true;
                _dragPendingItem = item;
                _dragPendingModifier = Keyboard.Modifiers;
                e.Handled = true;
            }
        }
    }

    private void ClipList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragPendingOnSelectedItem && _dragPendingItem is not null)
        {
            var item = _dragPendingItem;
            _dragPendingOnSelectedItem = false;
            _dragPendingItem = null;

            if (_dragPendingModifier.HasFlag(ModifierKeys.Control))
            {
                // Ctrl+点击未发生拖拽：切换该项的选中状态
                item.IsSelected = !item.IsSelected;
            }
            else if (!_dragPendingModifier.HasFlag(ModifierKeys.Shift))
            {
                // 普通点击未发生拖拽：变为只选中这一项
                ClipList.SelectedItems.Clear();
                item.IsSelected = true;
                SelectedItem = item.DataContext as ClipItem;
            }
        }
    }

    private async void ClipList_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _isDragging) return;

        System.Windows.Point currentPoint = e.GetPosition(null);
        Vector diff = _dragStartPoint - currentPoint;

        if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            _dragPendingOnSelectedItem = false;
            _dragPendingItem = null;

            if (e.OriginalSource is not DependencyObject source) return;
            var container = ItemsControl.ContainerFromElement(ClipList, source) as ListViewItem;

            var itemsToDrag = new List<ClipItem>();
            if (ClipList.SelectedItems.Count > 1)
            {
                // 按视觉列表从上至下保持顺序
                itemsToDrag.AddRange(Items.Where(it => ClipList.SelectedItems.Contains(it)));
                if (itemsToDrag.Count == 0) itemsToDrag.AddRange(ClipList.SelectedItems.Cast<ClipItem>());
            }
            else if (container?.DataContext is ClipItem singleItem)
            {
                itemsToDrag.Add(singleItem);
            }
            else if (SelectedItem is not null)
            {
                itemsToDrag.Add(SelectedItem);
            }

            if (itemsToDrag.Count == 0) return;

            _isDragging = true;
            try
            {
                var dataObject = new System.Windows.DataObject();
                var filePaths = new List<string>();
                var texts = new List<string>();

                foreach (var item in itemsToDrag)
                {
                    if (item.Kind == ClipKind.File)
                    {
                        // 多文件记录的正文是换行拼接的路径，必须取真实路径列表逐个校验
                        foreach (var path in await _repository.GetFilePathsAsync(item.Id))
                        {
                            if (File.Exists(path) || Directory.Exists(path)) filePaths.Add(path);
                        }
                        continue;
                    }
                    if (item.Kind == ClipKind.Image)
                    {
                        var cacheDir = Path.Combine(Path.GetTempPath(), "DittoFlow", "DragCache");
                        Directory.CreateDirectory(cacheDir);
                        var tempFile = Path.Combine(cacheDir, $"drag_{item.Id}.png");
                        if (!File.Exists(tempFile))
                        {
                            var imgData = await _repository.GetImageDataAsync(item.Id);
                            if (imgData is not null)
                            {
                                var pngBytes = imgData.Format == "CF_DIB" ? ImageCodec.CreatePngFromDib(imgData.Data) : imgData.Data;
                                if (pngBytes.Length > 0) await File.WriteAllBytesAsync(tempFile, pngBytes);
                            }
                        }
                        if (File.Exists(tempFile)) filePaths.Add(tempFile);
                        continue;
                    }

                    var text = item.IsSnippet ? await _writer.ExpandSnippetAsync(item.Id) : await GetFullTextAsync(item);
                    if (!string.IsNullOrEmpty(text)) texts.Add(text);
                }

                // 读库期间用户已松开鼠标：不再发起拖放
                if (Mouse.LeftButton != MouseButtonState.Pressed) return;

                // 1. 文件/图片支持拖入资源管理器或聊天窗口
                if (filePaths.Count > 0)
                {
                    var fileCollection = new System.Collections.Specialized.StringCollection();
                    fileCollection.AddRange(filePaths.ToArray());
                    dataObject.SetFileDropList(fileCollection);
                }

                // 2. 文本支持拖入任何文本输入框 (换行拼接)
                if (texts.Count > 0)
                {
                    var combinedText = string.Join(Environment.NewLine, texts);
                    dataObject.SetData(System.Windows.DataFormats.UnicodeText, combinedText);
                    dataObject.SetData(System.Windows.DataFormats.Text, combinedText);
                    dataObject.SetData(System.Windows.DataFormats.StringFormat, combinedText);
                }

                var effect = System.Windows.DragDrop.DoDragDrop(ClipList, dataObject, System.Windows.DragDropEffects.Copy | System.Windows.DragDropEffects.Move);
                if (effect != System.Windows.DragDropEffects.None)
                {
                    HidePanel();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Drag drop error: {ex.Message}");
            }
            finally
            {
                _isDragging = false;
            }
        }
    }

    private async void FavoriteSelectedMenu_Click(object sender, RoutedEventArgs e) { if (SelectedItem is not null) await ToggleFavoriteAsync(SelectedItem); }

    private async void PinClipButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ClipItem item }) await TogglePinItemAsync(item);
    }

    private async void PinSelectedMenu_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not null) await TogglePinItemAsync(SelectedItem);
    }

    private async Task TogglePinItemAsync(ClipItem item)
    {
        item.IsPinned = !item.IsPinned;
        await _repository.SetPinnedAsync(item.Id, item.IsPinned);
        ShowToast(item.IsPinned ? "📌 已设为常用短语置顶" : "已取消常用置顶");
        await LoadFirstPageAsync(true);
    }

    private async void PreviewClipButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ClipItem item })
        {
            SelectedItem = item;
            await ShowPreviewAnimated(item);
        }
    }

    private async void CopyClipButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ClipItem item)
        {
            SelectedItem = item;
        }
        await CopySelectedAsync();
    }

    private async void PreviewSelectedMenu_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not null) await ShowPreviewAnimated(SelectedItem);
    }

    private void QuickKeyPill_Click(object sender, RoutedEventArgs e)
    {
        ShowToast("💡 按键盘数字键 1~9 即可秒速粘贴对应编号的项目", "\uE765");
    }

    private async void PreviewPill_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not null) await ShowPreviewAnimated(SelectedItem);
    }

    private async void PastePill_Click(object sender, RoutedEventArgs e)
    {
        await PasteSelectedAsync();
    }

    private async void CopyPill_Click(object sender, RoutedEventArgs e)
    {
        if (ClipList.SelectedItems.Count > 1) await BatchMergeSelectedAsync();
        else if (SelectedItem is not null) await CopySelectedAsync();
    }

    private async void FavoritePill_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not null) await TogglePinItemAsync(SelectedItem);
    }

    private async void RefreshSummary_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var spin = new System.Windows.Media.Animation.DoubleAnimation(0.0, 360.0, new Duration(TimeSpan.FromMilliseconds(450)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        RefreshIconRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
        await LoadFirstPageAsync(true);
        ShowToast("✨ 列表已刷新", "\uE72C");
    }

    private async void MergeSelectedMenu_Click(object sender, RoutedEventArgs e) => await BatchMergeSelectedAsync();

    private async void StartPasteQueue_Click(object sender, RoutedEventArgs e)
    {
        var selected = ClipList.SelectedItems.OfType<ClipItem>().OrderBy(x => x.RowNumber).ToList();
        if (selected.Count == 0 && SelectedItem is not null)
        {
            selected.Add(SelectedItem);
        }
        if (selected.Count == 0)
        {
            ShowToast("请选择要加入连粘队列的记录");
            return;
        }
        HidePanel();
        await _pasteQueue.StartQueueAsync(selected);
    }

    private async void MergeFormatMenu_Click(object sender, RoutedEventArgs e)
    {
        var sources = ClipList.SelectedItems.OfType<ClipItem>().OrderBy(x => x.RowNumber).ToList();
        if (sources.Count == 0 && SelectedItem is not null) sources.Add(SelectedItem);
        if (sources.Count == 0) return;
        var selected = new List<string>();
        foreach (var source in sources) selected.Add(await GetFullTextAsync(source));

        string tag = (sender as MenuItem)?.Tag as string ?? "DoubleLine";
        string merged = tag switch
        {
            "SingleLine" => TextTransforms.MergeSingleLine(selected),
            "Comma" => TextTransforms.MergeComma(selected),
            "Space" => TextTransforms.MergeSpace(selected),
            "SqlIn" => TextTransforms.MergeSqlIn(selected),
            "MarkdownList" => TextTransforms.ToMarkdownList(string.Join("\n", selected)),
            "NumberedList" => TextTransforms.ToNumberedList(string.Join("\n", selected)),
            _ => TextTransforms.MergeTexts(selected)
        };

        await _writer.CopyTextAsync(merged);
        string label = tag switch
        {
            "SingleLine" => "紧凑单换行",
            "Comma" => "逗号分隔",
            "Space" => "空格分隔",
            "SqlIn" => "SQL IN 格式",
            "MarkdownList" => "Markdown 列表",
            "NumberedList" => "有序数字列表",
            _ => "默认换行"
        };
        ShowToast($"✨ 已按 [{label}] 合并复制 {selected.Count} 条记录");
    }

    private async void FormatToolMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || SelectedItem is null) return;
        var text = await GetFullTextAsync(SelectedItem);
        if (string.IsNullOrEmpty(text)) return;

        string result = tag switch
        {
            "UrlEncode" => TextTransforms.UrlEncode(text),
            "UrlDecode" => TextTransforms.UrlDecode(text),
            "Base64Encode" => TextTransforms.Base64Encode(text),
            "Base64Decode" => TextTransforms.Base64Decode(text),
            "TimestampToDate" => TextTransforms.TimestampToDate(text),
            "DateToTimestamp" => TextTransforms.DateToTimestamp(text),
            "ToMarkdownList" => TextTransforms.ToMarkdownList(text),
            "ToNumberedList" => TextTransforms.ToNumberedList(text),
            _ => text
        };

        await _writer.CopyTextAsync(result);
        ShowToast("已转换格式并复制到剪贴板");
    }

    private void SourceAppBadge_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipItem item } && !string.IsNullOrWhiteSpace(item.SourceApp))
        {
            e.Handled = true;
            var clean = item.SourceApp.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
            SearchBox.Text = $"@{clean} ";
            SearchBox.Focus();
            SearchBox.CaretIndex = SearchBox.Text.Length;
        }
    }

    private void ToggleQrOverlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (QrCodeOverlay.Visibility == Visibility.Visible)
        {
            QrCodeOverlay.Visibility = Visibility.Collapsed;
            return;
        }
        var text = PreviewTextBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        var qr = QrCodeService.GenerateQrCode(text, 220);
        if (qr is not null)
        {
            GeneratedQrImage.Source = qr;
            QrCodeOverlay.Visibility = Visibility.Visible;
        }
    }

    private void CloseQrOverlayButton_Click(object sender, RoutedEventArgs e) =>
        QrCodeOverlay.Visibility = Visibility.Collapsed;

    private async void CopyQrCodeTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_detectedQrText))
        {
            await _writer.CopyTextAsync(_detectedQrText);
            ShowToast("已复制二维码内容");
        }
    }

    private void OpenQrCodeUrlButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_detectedQrText))
        {
            try
            {
                Process.Start(new ProcessStartInfo(_detectedQrText) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ShowToast("打开链接失败");
                Debug.WriteLine(ex);
            }
        }
    }

    private async void FormatActionQuickBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentQuickFormatAction is not null)
        {
            var result = _currentQuickFormatAction();
            if (!string.IsNullOrWhiteSpace(result))
            {
                PreviewTextBox.Text = result;
                await _writer.CopyTextAsync(result);
                ShowToast("已转换并复制到剪贴板");
            }
        }
    }

    private async Task BatchMergeSelectedAsync()
    {
        var selectedItems = ClipList.SelectedItems.Cast<ClipItem>().ToList();
        if (selectedItems.Count == 0) return;
        if (selectedItems.Count == 1)
        {
            await CopySelectedAsync();
            return;
        }
        var texts = new List<string>();
        foreach (var item in Items.Where(selectedItems.Contains)) texts.Add(await GetFullTextAsync(item));
        var merged = TextTransforms.MergeTexts(texts);
        await _writer.CopyTextAsync(merged);
        ShowToast($"✨ 已合并复制 {selectedItems.Count} 条记录");
    }

    private async Task CopySelectedAsync()
    {
        var selected = SelectedItem;
        if (selected is null) return;
        await _writer.CopyItemAsync(selected);
        ShowToast(selected.IsSnippet ? "已展开片段并复制" : "已复制到剪贴板");
    }

    private void ClosePreviewButton_Click(object sender, RoutedEventArgs e) => ClosePreviewAnimated();

    private void ClosePreviewAnimated()
    {
        if (PreviewPanel.Visibility != Visibility.Visible) return;
        var fadeOut = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.0, new Duration(TimeSpan.FromMilliseconds(140)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        var slideDown = new System.Windows.Media.Animation.DoubleAnimation(0.0, 10.0, new Duration(TimeSpan.FromMilliseconds(140)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        fadeOut.Completed += (_, _) =>
        {
            PreviewPanel.Visibility = Visibility.Collapsed;
            PreviewPanel.BeginAnimation(UIElement.OpacityProperty, null);
            PreviewSheetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            PreviewSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PreviewSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            PreviewPanel.Opacity = 1.0;
            PreviewSheetTranslate.Y = 0;
            PreviewSheetScale.ScaleX = 1.0;
            PreviewSheetScale.ScaleY = 1.0;
            LargeImagePreview.Source = null;
            QrCodeOverlay.Visibility = Visibility.Collapsed;
            QrCodeDetectedBanner.Visibility = Visibility.Collapsed;
            FormatActionBanner.Visibility = Visibility.Collapsed;
            GeneratedQrImage.Source = null;
            _detectedQrText = null;
            _currentQuickFormatAction = null;
        };
        PreviewPanel.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        PreviewSheetTranslate.BeginAnimation(TranslateTransform.YProperty, slideDown);
    }

    private async Task ShowPreviewAnimated(ClipItem item)
    {
        _currentPreviewItem = item;
        _detectedQrText = null;
        _currentQuickFormatAction = null;
        QrCodeOverlay.Visibility = Visibility.Collapsed;
        GeneratedQrImage.Source = null;
        PreviewTitle.Text = item.Kind == ClipKind.Image ? "图像原图预览" : "文本与智能分析";
        PreviewMetaText.Text = $"{item.SourceApp} · {item.RelativeTime}";

        if (item.Kind == ClipKind.Image)
        {
            ImagePreviewContainer.Visibility = Visibility.Visible;
            TextPreviewContainer.Visibility = Visibility.Collapsed;
            ImageSaveAsButton.Visibility = Visibility.Visible;
            CopyDIBButton.Visibility = Visibility.Visible;
            CopyFormattedTextButton.Visibility = Visibility.Collapsed;
            CopyPlainTextButton.Visibility = Visibility.Collapsed;
            ToggleQrOverlayButton.Visibility = Visibility.Collapsed;
            QrCodeDetectedBanner.Visibility = Visibility.Collapsed;
            ShowOcrText(null);
            _ = LoadOcrTextAsync(item);

            var imgData = await _repository.GetImageDataAsync(item.Id);
            if (imgData is not null)
            {
                var isDib = imgData.Format == "CF_DIB";
                // 预览区约 520px 宽：按 DPI 限制解码尺寸，超大截图不再整张常驻内存
                var previewPixels = (int)Math.Ceiling(540 * VisualTreeHelper.GetDpi(this).DpiScaleX);
                var bmp = await Task.Run(() => ImageCodec.DecodePreview(imgData.Data, isDib, previewPixels));
                if (_currentPreviewItem?.Id != item.Id) return;
                LargeImagePreview.Source = bmp;
                var (w, h) = await Task.Run(() => ImageCodec.GetImageDimensions(imgData.Data, isDib));
                if (_currentPreviewItem?.Id != item.Id) return;
                var sizeStr = ImageCodec.FormatFileSize(imgData.Data.Length);
                ImageDetailInfo.Text = $"{w} × {h} · {sizeStr}";

                // 二维码识别在后台进行：缩到最宽 1600px 足够识别屏幕截图里的码，避免 4K 图全尺寸解码占用上百 MB
                if (bmp is not null)
                {
                    _ = Task.Run(() => QrCodeService.DecodeFromBitmap(ImageCodec.DecodePreview(imgData.Data, isDib, 1600))).ContinueWith(t =>
                    {
                        if (t.IsCompletedSuccessfully && !string.IsNullOrWhiteSpace(t.Result) && _currentPreviewItem?.Id == item.Id)
                        {
                            Dispatcher.Invoke(() =>
                            {
                                _detectedQrText = t.Result;
                                QrCodeDetectedText.Text = t.Result;
                                QrCodeDetectedBanner.Visibility = Visibility.Visible;
                                bool isUrl = t.Result.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.Result.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                                OpenQrCodeUrlButton.Visibility = isUrl ? Visibility.Visible : Visibility.Collapsed;
                            });
                        }
                    });
                }
            }
        }
        else
        {
            ImagePreviewContainer.Visibility = Visibility.Collapsed;
            TextPreviewContainer.Visibility = Visibility.Visible;
            ImageSaveAsButton.Visibility = Visibility.Collapsed;
            CopyDIBButton.Visibility = Visibility.Collapsed;
            CopyFormattedTextButton.Visibility = Visibility.Visible;
            CopyPlainTextButton.Visibility = Visibility.Visible;
            ToggleQrOverlayButton.Visibility = Visibility.Visible;
            QrCodeDetectedBanner.Visibility = Visibility.Collapsed;

            item.IsMasked = false;
            var fullText = await GetFullTextAsync(item);
            if (_currentPreviewItem?.Id != item.Id) return;
            PreviewTextBox.Text = fullText;

            // Smart Format inspection
            if (TextTransforms.IsJson(fullText))
            {
                JsonBanner.Visibility = Visibility.Visible;
                FormatActionBanner.Visibility = Visibility.Collapsed;
            }
            else if (TextTransforms.IsBase64(fullText))
            {
                JsonBanner.Visibility = Visibility.Collapsed;
                FormatActionBanner.Visibility = Visibility.Visible;
                FormatActionHint.Text = "🔐 检测到 Base64 编码数据";
                FormatActionQuickText.Text = "Base64 解码并复制";
                _currentQuickFormatAction = () => TextTransforms.Base64Decode(fullText);
            }
            else if (TextTransforms.IsUrlEncoded(fullText))
            {
                JsonBanner.Visibility = Visibility.Collapsed;
                FormatActionBanner.Visibility = Visibility.Visible;
                FormatActionHint.Text = "🔗 检测到 URL 编码字符 (%xx)";
                FormatActionQuickText.Text = "URL 解码并复制";
                _currentQuickFormatAction = () => TextTransforms.UrlDecode(fullText);
            }
            else if (TextTransforms.IsUnixTimestamp(fullText, out _, out _))
            {
                var dateStr = TextTransforms.TimestampToDate(fullText);
                JsonBanner.Visibility = Visibility.Collapsed;
                FormatActionBanner.Visibility = Visibility.Visible;
                FormatActionHint.Text = $"⏰ Unix 时间戳 ➔ {dateStr}";
                FormatActionQuickText.Text = "复制本地日期时间";
                _currentQuickFormatAction = () => dateStr;
            }
            else
            {
                JsonBanner.Visibility = Visibility.Collapsed;
                FormatActionBanner.Visibility = Visibility.Collapsed;
            }

            _selectedTokenChips.Clear();
            UpdateTokenSelectionBar();
            WordChipsPanel.Children.Clear();
            var tokens = SmartTokenizer.Tokenize(fullText);
            if (tokens.Count > 0)
            {
                TokenizerContainer.Visibility = Visibility.Visible;
                foreach (var token in tokens)
                {
                    var tb = new TextBlock
                    {
                        Text = token,
                        FontSize = 11.5,
                        VerticalAlignment = System.Windows.VerticalAlignment.Center,
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Center
                    };
                    var chip = new Border
                    {
                        CornerRadius = new CornerRadius(7),
                        Padding = new Thickness(8, 3, 8, 3),
                        Margin = new Thickness(3, 2, 3, 2),
                        Cursor = System.Windows.Input.Cursors.Hand,
                        Tag = token,
                        ToolTip = $"点击或按住划选: {token}",
                        Child = tb
                    };
                    SetChipSelected(chip, false);
                    WordChipsPanel.Children.Add(chip);
                }
            }
            else
            {
                TokenizerContainer.Visibility = Visibility.Collapsed;
            }
        }

        PreviewPanel.Visibility = Visibility.Visible;
        var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(180)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        PreviewPanel.BeginAnimation(UIElement.OpacityProperty, fadeIn);

        var slideUp = new System.Windows.Media.Animation.DoubleAnimation(16.0, 0.0, new Duration(TimeSpan.FromMilliseconds(220)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        PreviewSheetTranslate.BeginAnimation(TranslateTransform.YProperty, slideUp);

        var scale = new System.Windows.Media.Animation.DoubleAnimation(0.96, 1.0, new Duration(TimeSpan.FromMilliseconds(220)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        PreviewSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        PreviewSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private long? _editingSnippetId;

    private void NewSnippetButton_Click(object sender, RoutedEventArgs e) => OpenSnippetEditor(null);

    /// <summary>右键：片段 → 编辑；普通文本 → 以其正文新建片段。</summary>
    private async void SnippetMenu_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item is null) { OpenSnippetEditor(null); return; }
        if (item.IsSnippet) { OpenSnippetEditor(item); return; }
        if (item.Kind is ClipKind.Image or ClipKind.File) { ShowToast("图片和文件不能存为片段模板"); return; }
        OpenSnippetEditor(null);
        SnippetBodyBox.Text = await GetFullTextAsync(item);
        SnippetBodyBox.CaretIndex = SnippetBodyBox.Text.Length;
    }

    private void OpenSnippetEditor(ClipItem? snippet, bool animate = true)
    {
        _editingSnippetId = snippet?.Id;
        SnippetEditorTitle.Text = snippet is null ? "新建片段模板" : "编辑片段模板";
        DeleteSnippetButton.Visibility = snippet is null ? Visibility.Collapsed : Visibility.Visible;
        SnippetTitleBox.Text = snippet?.Title ?? string.Empty;
        SnippetBodyBox.Text = snippet?.Text ?? string.Empty;
        if (snippet is { IsTextTruncated: true })
        {
            var id = snippet.Id;
            _ = _repository.GetTextAsync(id).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && _editingSnippetId == id) SnippetBodyBox.Text = t.Result;
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        BuildSnippetVariableChips();
        UpdateSnippetEditorState();
        SnippetEditorPanel.Visibility = Visibility.Visible;
        if (animate)
        {
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
            SnippetEditorPanel.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(180))) { EasingFunction = ease });
            SnippetSheetTranslate.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(16.0, 0.0, new Duration(TimeSpan.FromMilliseconds(220))) { EasingFunction = ease });
            var scale = new System.Windows.Media.Animation.DoubleAnimation(0.96, 1.0, new Duration(TimeSpan.FromMilliseconds(220))) { EasingFunction = ease };
            SnippetSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
            SnippetSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        }
        else
        {
            SnippetEditorPanel.BeginAnimation(UIElement.OpacityProperty, null);
            SnippetEditorPanel.Opacity = 1.0;
        }
        Dispatcher.BeginInvoke(() => (snippet is null ? SnippetBodyBox : SnippetTitleBox).Focus(), DispatcherPriority.Input);
    }

    private void BuildSnippetVariableChips()
    {
        if (SnippetVariablePanel.Children.Count > 0) return;
        foreach (var (token, description) in SnippetExpander.Variables)
        {
            var chip = new Button
            {
                Content = token,
                Tag = token,
                ToolTip = description,
                Style = (Style)FindResource("GlassButton"),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 6, 6),
                FontSize = 10.5
            };
            System.Windows.Automation.AutomationProperties.SetName(chip, $"插入变量 {token}");
            chip.Click += (_, _) => InsertSnippetVariable(token);
            SnippetVariablePanel.Children.Add(chip);
        }
    }

    private void InsertSnippetVariable(string token)
    {
        var caret = SnippetBodyBox.SelectionStart;
        SnippetBodyBox.SelectedText = token;
        SnippetBodyBox.SelectionLength = 0;
        SnippetBodyBox.CaretIndex = caret + token.Length;
        SnippetBodyBox.Focus();
    }

    private void SnippetEditor_TextChanged(object sender, TextChangedEventArgs e) => UpdateSnippetEditorState();

    private void UpdateSnippetEditorState()
    {
        if (SnippetBodyBox is null || SnippetTitleBox is null) return;
        SnippetTitlePlaceholder.Visibility = SnippetTitleBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SnippetBodyPlaceholder.Visibility = SnippetBodyBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveSnippetButton.IsEnabled = !string.IsNullOrWhiteSpace(SnippetBodyBox.Text);
        // 预览不读真实剪贴板（避免编辑时反复访问剪贴板），用占位文字代替
        var preview = SnippetExpander.Expand(SnippetBodyBox.Text, DateTime.Now, () => "〈剪贴板内容〉")
            .Replace("\r\n", " ⏎ ").Replace("\n", " ⏎ ");
        SnippetPreviewText.Text = preview.Length == 0 ? "展开预览：" : "展开预览：" + preview;
    }

    private void CloseSnippetEditor_Click(object sender, RoutedEventArgs e) => CloseSnippetEditor();

    private void CloseSnippetEditor()
    {
        if (SnippetEditorPanel.Visibility != Visibility.Visible) return;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.0, new Duration(TimeSpan.FromMilliseconds(140)));
        fade.Completed += (_, _) =>
        {
            SnippetEditorPanel.Visibility = Visibility.Collapsed;
            SnippetEditorPanel.BeginAnimation(UIElement.OpacityProperty, null);
            SnippetEditorPanel.Opacity = 1.0;
        };
        SnippetEditorPanel.BeginAnimation(UIElement.OpacityProperty, fade);
        SnippetSheetTranslate.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(0.0, 10.0, new Duration(TimeSpan.FromMilliseconds(140))));
        SearchBox.Focus();
    }

    private async void SaveSnippetButton_Click(object sender, RoutedEventArgs e) => await SaveSnippetAsync();

    private async Task SaveSnippetAsync()
    {
        var body = SnippetBodyBox.Text;
        if (string.IsNullOrWhiteSpace(body)) return;
        var isNew = _editingSnippetId is null;
        try
        {
            var id = await _repository.SaveSnippetAsync(_editingSnippetId, SnippetTitleBox.Text.Trim(), body);
            _editingSnippetId = id;
            _historyRevision++;
            CloseSnippetEditor();
            ShowToast(isNew ? "✨ 已保存为片段模板" : "片段模板已更新");
            if (_filter != "snippet")
            {
                _filter = "snippet";
                SectionTitle = FilterTitle(_filter);
                SelectFilterChip(_filter);
            }
            await LoadFirstPageAsync(false);
            SelectedItem = Items.FirstOrDefault(item => item.Id == id) ?? SelectedItem;
        }
        catch (Exception exception)
        {
            App.LogDebug($"Save snippet failed: {exception}");
            ShowToast("片段保存失败", "\uE783");
        }
    }

    private async void DeleteSnippetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editingSnippetId is not { } id) return;
        await _repository.DeleteAsync(id);
        _editingSnippetId = null;
        _historyRevision++;
        CloseSnippetEditor();
        ShowToast("已删除片段模板");
        await LoadFirstPageAsync(false);
    }

    private async Task LoadOcrTextAsync(ClipItem item)
    {
        try
        {
            var text = await _repository.GetOcrTextAsync(item.Id);
            if (_currentPreviewItem?.Id != item.Id) return;
            if (!string.IsNullOrWhiteSpace(text)) ShowOcrText(text);
            else if (text is null && _settings.OcrEnabled) EnsureOcr()?.Schedule(TimeSpan.FromMilliseconds(200));
        }
        catch (Exception exception) { Debug.WriteLine(exception); }
    }

    /// <summary>图片预览下方的“识别文字”区；null 或空白时隐藏。</summary>
    private void ShowOcrText(string? text)
    {
        var hasText = !string.IsNullOrWhiteSpace(text);
        OcrTextPanel.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        OcrTextBox.Text = hasText ? text : string.Empty;
    }

    private async void CopyOcrTextButton_Click(object sender, RoutedEventArgs e)
    {
        var text = OcrTextBox.SelectionLength > 0 ? OcrTextBox.SelectedText : OcrTextBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        await _writer.CopyTextAsync(text);
        ShowToast("已复制识别出的文字");
    }

    private readonly List<Border> _selectedTokenChips = [];
    private bool _isBrushingTokens;
    private System.Windows.Point _brushStartPoint;
    private Border? _brushStartChip;
    private bool _hasBrushMoved;

    private void SetChipSelected(Border chip, bool selected)
    {
        if (chip.Child is TextBlock tb)
        {
            if (selected)
            {
                chip.Background = System.Windows.Application.Current.FindResource("AccentBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DodgerBlue;
                chip.BorderBrush = System.Windows.Application.Current.FindResource("AccentBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DodgerBlue;
                chip.BorderThickness = new Thickness(1);
                tb.Foreground = System.Windows.Media.Brushes.White;
                tb.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                chip.Background = System.Windows.Application.Current.FindResource("NumberBadgeBrush") as System.Windows.Media.Brush ?? System.Windows.Application.Current.FindResource("SurfaceBrush") as System.Windows.Media.Brush;
                chip.BorderBrush = System.Windows.Application.Current.FindResource("BorderBrush") as System.Windows.Media.Brush;
                chip.BorderThickness = new Thickness(1);
                tb.Foreground = System.Windows.Application.Current.FindResource("TextPrimaryBrush") as System.Windows.Media.Brush;
                tb.FontWeight = FontWeights.Normal;
            }
        }
    }

    private Border? FindChipAtPoint(System.Windows.Point pt)
    {
        foreach (UIElement child in WordChipsPanel.Children)
        {
            if (child is Border chip)
            {
                var transform = chip.TransformToAncestor(WordChipsPanel);
                var bounds = transform.TransformBounds(new System.Windows.Rect(0, 0, chip.ActualWidth, chip.ActualHeight));
                if (bounds.Contains(pt)) return chip;
            }
        }
        return null;
    }

    private void UpdateTokenSelectionBar()
    {
        if (_selectedTokenChips.Count > 0)
        {
            TokenActionBar.Visibility = Visibility.Visible;
            TokenSelectedCountText.Text = $"已划选 {_selectedTokenChips.Count} 个词语";
            var tokens = _selectedTokenChips.Select(c => c.Tag as string).Where(s => !string.IsNullOrEmpty(s));
            TokenSelectedPreviewText.Text = string.Join(" ", tokens);
        }
        else
        {
            TokenActionBar.Visibility = Visibility.Collapsed;
            TokenSelectedPreviewText.Text = string.Empty;
        }
    }

    private void ClearTokenSelection()
    {
        foreach (var chip in _selectedTokenChips)
        {
            SetChipSelected(chip, false);
        }
        _selectedTokenChips.Clear();
        UpdateTokenSelectionBar();
    }

    private void TokenizerContainer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d)
        {
            var clickedChip = FindVisualParent<Border>(d);
            if (clickedChip != null && WordChipsPanel.Children.Contains(clickedChip))
            {
                return;
            }
            if (FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(d) != null)
            {
                return;
            }
        }
        ClearTokenSelection();
    }

    private void WordChipsPanel_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        ClearTokenSelection();
    }

    private void WordChipsPanel_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(WordChipsPanel);
        var hitChip = FindChipAtPoint(pt);

        // 双击词块：直接复制该词，不改变划选状态
        if (e.ClickCount >= 2 && hitChip?.Tag is string token)
        {
            _isBrushingTokens = false;
            _ = CopyTokenAsync(token);
            e.Handled = true;
            return;
        }

        _brushStartPoint = pt;
        _brushStartChip = hitChip;
        _hasBrushMoved = false;
        _brushAdditive = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        // 普通按下 = 开始一次全新的选取（与文本选取一致）；按住 Ctrl 则在已有选取上追加/反选
        if (!_brushAdditive) ClearTokenSelection();
        _brushBaseSelection.Clear();
        _brushBaseSelection.AddRange(_selectedTokenChips);

        if (hitChip != null)
        {
            if (_brushAdditive && _brushBaseSelection.Contains(hitChip))
            {
                _brushBaseSelection.Remove(hitChip);
                _selectedTokenChips.Remove(hitChip);
                SetChipSelected(hitChip, false);
                _brushStartChip = null; // Ctrl 点击已选词 = 反选，不作为划选起点
            }
            else
            {
                AddChipToSelection(hitChip);
            }
            UpdateTokenSelectionBar();
        }

        _isBrushingTokens = true;
        WordChipsPanel.CaptureMouse();
        e.Handled = true;
    }

    private void WordChipsPanel_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isBrushingTokens) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndTokenBrush();
            return;
        }
        var pt = e.GetPosition(WordChipsPanel);

        if (!_hasBrushMoved)
        {
            if (Math.Abs(pt.X - _brushStartPoint.X) <= 4 && Math.Abs(pt.Y - _brushStartPoint.Y) <= 4) return;
            _hasBrushMoved = true;
        }

        var currentChip = FindChipAtPoint(pt);
        if (currentChip == null) return;
        // 从空白处开始划：以第一个划到的词作为起点
        _brushStartChip ??= currentChip;

        int idxStart = WordChipsPanel.Children.IndexOf(_brushStartChip);
        int idxCurrent = WordChipsPanel.Children.IndexOf(currentChip);
        if (idxStart < 0 || idxCurrent < 0) return;

        // 选取结果 = 按下前的基础选取 ∪ [起点, 当前] 连续区间；往回划时区间收缩，多出的词自动取消
        var range = new HashSet<Border>();
        for (int i = Math.Min(idxStart, idxCurrent); i <= Math.Max(idxStart, idxCurrent); i++)
        {
            if (WordChipsPanel.Children[i] is Border chip) range.Add(chip);
        }

        foreach (var chip in _selectedTokenChips.ToList())
        {
            if (!range.Contains(chip) && !_brushBaseSelection.Contains(chip))
            {
                _selectedTokenChips.Remove(chip);
                SetChipSelected(chip, false);
            }
        }
        foreach (UIElement child in WordChipsPanel.Children)
        {
            if (child is Border chip && range.Contains(chip)) AddChipToSelection(chip);
        }
        UpdateTokenSelectionBar();
    }

    private void WordChipsPanel_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isBrushingTokens) return;
        EndTokenBrush();
        e.Handled = true;
    }

    private readonly List<Border> _brushBaseSelection = [];
    private bool _brushAdditive;

    private void AddChipToSelection(Border chip)
    {
        if (_selectedTokenChips.Contains(chip)) return;
        _selectedTokenChips.Add(chip);
        SetChipSelected(chip, true);
    }

    private void EndTokenBrush()
    {
        _isBrushingTokens = false; // 先置位，避免 ReleaseMouseCapture 触发 LostMouseCapture 重入
        _hasBrushMoved = false;
        _brushStartChip = null;
        _brushBaseSelection.Clear();
        if (WordChipsPanel.IsMouseCaptured) WordChipsPanel.ReleaseMouseCapture();
        // 保持选取顺序与原文顺序一致，便于合并复制
        var ordered = WordChipsPanel.Children.OfType<Border>().Where(_selectedTokenChips.Contains).ToList();
        _selectedTokenChips.Clear();
        _selectedTokenChips.AddRange(ordered);
        UpdateTokenSelectionBar();
    }

    private async Task CopyTokenAsync(string token)
    {
        await _writer.CopyTextAsync(token);
        ShowToast($"已复制词块: {token}");
    }

    private void WordChipsPanel_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // 拖划中途窗口失焦 / 弹窗抢走捕获时，干净结束本次划选
        if (_isBrushingTokens) EndTokenBrush();
    }

    private void WordChipsPanel_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isBrushingTokens && e.LeftButton != MouseButtonState.Pressed) EndTokenBrush();
    }

    private void SelectAllTokensButton_Click(object sender, RoutedEventArgs e)
    {
        _selectedTokenChips.Clear();
        foreach (UIElement child in WordChipsPanel.Children)
        {
            if (child is Border chip)
            {
                _selectedTokenChips.Add(chip);
                SetChipSelected(chip, true);
            }
        }
        UpdateTokenSelectionBar();
    }

    private void ClearTokenSelectionButton_Click(object sender, RoutedEventArgs e) => ClearTokenSelection();

    private async void CopySelectedTokensButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedTokenChips.Count == 0) return;
        var joined = string.Join(" ", _selectedTokenChips.Select(c => c.Tag as string).Where(s => !string.IsNullOrEmpty(s)));
        await _writer.CopyTextAsync(joined);
        ShowToast($"✨ 已合并复制 {_selectedTokenChips.Count} 个词语");
    }

    private async void PasteSelectedTokensButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedTokenChips.Count == 0) return;
        var joined = string.Join(" ", _selectedTokenChips.Select(c => c.Tag as string).Where(s => !string.IsNullOrEmpty(s)));
        await _writer.CopyTextAsync(joined);
        ClosePreviewAnimated();
        HidePanel();
        await _writer.PasteTextAsync(joined, _previousForeground);
    }

    private async void FormatJsonButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPreviewItem is not null)
        {
            var formatted = TextTransforms.FormatJson(PreviewTextBox.Text);
            PreviewTextBox.Text = formatted;
            await _writer.CopyTextAsync(formatted);
            ShowToast("✨ JSON 已美化排版并复制");
        }
    }

    private async void SaveAsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPreviewItem is not null && _currentPreviewItem.Kind == ClipKind.Image)
        {
            var imgData = await _repository.GetImageDataAsync(_currentPreviewItem.Id);
            if (imgData is not null)
            {
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    Filter = "PNG 图像 (*.png)|*.png|所有文件 (*.*)|*.*",
                    FileName = $"image_{DateTime.Now:yyyyMMdd_HHmmss}.png"
                };
                if (dialog.ShowDialog(this) == true)
                {
                    var pngBytes = imgData.Format == "CF_DIB" ? ImageCodec.CreatePngFromDib(imgData.Data) : imgData.Data;
                    await File.WriteAllBytesAsync(dialog.FileName, pngBytes);
                    ShowToast("已保存图片至本地");
                }
            }
        }
    }

    private async void CopyDIBButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPreviewItem is not null)
        {
            await _writer.CopyClipAsync(_currentPreviewItem.Id);
            ShowToast("已复制原图 (Win32 DIB 高保真)");
        }
    }

    private async void CopyFormattedTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPreviewItem is not null)
        {
            await _writer.CopyItemAsync(_currentPreviewItem);
            ShowToast("已复制原格式数据");
        }
    }

    private async void CopyPlainTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPreviewItem is not null)
        {
            await _writer.CopyTextAsync(PreviewTextBox.Text);
            ShowToast("已复制为纯文本");
        }
    }

    private async void PreviewPasteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPreviewItem is not null)
        {
            ClosePreviewAnimated();
            SelectedItem = _currentPreviewItem;
            await PasteSelectedAsync();
        }
    }

    private int _toastVersion;

    private void ShowToast(string message, string icon = "\uE73E")
    {
        var version = ++_toastVersion;
        ToastText.Text = message;
        ToastIcon.Text = icon;
        var wasVisible = ToastBorder.Visibility == Visibility.Visible;
        ToastBorder.Visibility = Visibility.Visible;
        // 弹出：从下方 10px、0.86 倍弹性放大淡入；已显示时只做一次轻微“跳动”提示内容更新
        var pop = new System.Windows.Media.Animation.BackEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Amplitude = 0.55 };
        var from = wasVisible ? 0.95 : 0.86;
        ToastBorder.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1.0, new Duration(TimeSpan.FromMilliseconds(160))));
        ToastScale.BeginAnimation(ScaleTransform.ScaleXProperty, new System.Windows.Media.Animation.DoubleAnimation(from, 1.0, new Duration(TimeSpan.FromMilliseconds(320))) { EasingFunction = pop });
        ToastScale.BeginAnimation(ScaleTransform.ScaleYProperty, new System.Windows.Media.Animation.DoubleAnimation(from, 1.0, new Duration(TimeSpan.FromMilliseconds(320))) { EasingFunction = pop });
        ToastTranslate.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(wasVisible ? 0 : 10, 0, new Duration(TimeSpan.FromMilliseconds(320))) { EasingFunction = pop });

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            var fade = new System.Windows.Media.Animation.DoubleAnimation(0.0, new Duration(TimeSpan.FromMilliseconds(220)));
            // 新 toast 在淡出期间出现时，旧淡出的 Completed 不能把新 toast 收起
            fade.Completed += (_, _) => { if (version == _toastVersion) ToastBorder.Visibility = Visibility.Collapsed; };
            ToastBorder.BeginAnimation(UIElement.OpacityProperty, fade);
            ToastTranslate.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(6, new Duration(TimeSpan.FromMilliseconds(220)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn }
            });
        };
        _toastTimer.Start();
    }

    private async void DeleteSelectedMenu_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private bool _isDeleting;

    private async Task DeleteSelectedAsync()
    {
        var selected = SelectedItem;
        if (selected is null || _isDeleting) return;
        _isDeleting = true;
        try
        {
            var index = Items.IndexOf(selected);
            await _repository.DeleteAsync(selected.Id);
            await AnimateRowRemovalAsync(selected);
            Items.Remove(selected);
            _totalCount = Math.Max(0, _totalCount - 1);
            RenumberItems();
            SelectedItem = Items.Count == 0 ? null : Items[Math.Clamp(index, 0, Items.Count - 1)];
            UpdateResultState();
        }
        finally { _isDeleting = false; }
    }

    // 删除时行先向右滑出并淡出，再从列表移除；结束后复位容器，避免回收复用时残留透明状态
    private Task AnimateRowRemovalAsync(ClipItem item)
    {
        if (!IsVisible || ClipList.ItemContainerGenerator.ContainerFromItem(item) is not ListViewItem row) return Task.CompletedTask;
        var completion = new TaskCompletionSource();
        var duration = new Duration(TimeSpan.FromMilliseconds(170));
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn };
        var translate = new TranslateTransform();
        row.RenderTransform = translate;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(0, duration) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            row.BeginAnimation(UIElement.OpacityProperty, null);
            row.Opacity = 1;
            row.RenderTransform = Transform.Identity;
            completion.TrySetResult();
        };
        translate.BeginAnimation(TranslateTransform.XProperty, new System.Windows.Media.Animation.DoubleAnimation(48, duration) { EasingFunction = ease });
        row.BeginAnimation(UIElement.OpacityProperty, fade);
        return completion.Task;
    }

    private async void ClipList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(ClipList, source) is not ListViewItem { DataContext: ClipItem item }) return;
        SelectedItem = item;
        await PasteSelectedAsync();
    }

    private double _targetScrollOffset = -1;
    private bool _isScrollTickerRunning;
    private readonly HashSet<long> _loadingThumbnails = [];

    private void ClipList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        EnsureScrollViewer();
        if (_clipScrollViewer is null) return;

        e.Handled = true;

        double currentOffset = _clipScrollViewer.VerticalOffset;
        if (_targetScrollOffset < 0 || Math.Abs(_targetScrollOffset - currentOffset) > 300)
        {
            _targetScrollOffset = currentOffset;
        }

        double delta = (e.Delta / 120.0) * 110.0;
        _targetScrollOffset = Math.Clamp(_targetScrollOffset - delta, 0, _clipScrollViewer.ScrollableHeight);

        if (!_isScrollTickerRunning)
        {
            _isScrollTickerRunning = true;
            CompositionTarget.Rendering += SmoothScrollTicker;
        }
    }

    private void SmoothScrollTicker(object? sender, EventArgs e)
    {
        if (_clipScrollViewer is null)
        {
            StopScrollTicker();
            return;
        }

        // 列表在滚动途中变短（筛选/搜索/删除/重载）时目标可能永远到不了，这里每帧重新夹取，避免 Rendering 回调常驻
        _targetScrollOffset = Math.Clamp(_targetScrollOffset, 0, _clipScrollViewer.ScrollableHeight);
        double current = _clipScrollViewer.VerticalOffset;
        double diff = _targetScrollOffset - current;

        if (Math.Abs(diff) < 0.6)
        {
            _clipScrollViewer.ScrollToVerticalOffset(_targetScrollOffset);
            StopScrollTicker();
        }
        else
        {
            _clipScrollViewer.ScrollToVerticalOffset(current + diff * 0.28);
        }
    }

    private void StopScrollTicker()
    {
        if (_isScrollTickerRunning)
        {
            _isScrollTickerRunning = false;
            CompositionTarget.Rendering -= SmoothScrollTicker;
        }
    }

    private async void ClipList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _clipScrollViewer ??= e.OriginalSource as ScrollViewer;
        if (Math.Abs(e.VerticalChange) > 0.1 && !_isScrollTickerRunning)
        {
            _targetScrollOffset = e.VerticalOffset;
        }
        UpdateViewportQuickKeys();
        if (e.VerticalOffset <= 1 && _hasDeferredNewest && !_isLoading) await LoadFirstPageAsync(true);
        else if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 100) await LoadNextPageAsync();
        await LoadVisibleThumbnailsAsync();
    }

    private async Task LoadVisibleThumbnailsAsync()
    {
        List<ClipItem> candidates;
        lock (_loadingThumbnails)
        {
            candidates = Items.Where(item => item.Kind == ClipKind.Image && item.Thumbnail is null && !_loadingThumbnails.Contains(item.Id))
                              .Take(25)
                              .ToList();
            foreach (var c in candidates) _loadingThumbnails.Add(c.Id);
        }
        if (candidates.Count == 0) return;

        foreach (var item in candidates)
        {
            try
            {
                var thumb = await DecodeThumbnailOffThreadAsync(item);
                if (thumb is not null) item.Thumbnail = thumb;
            }
            catch (Exception exception)
            {
                Debug.WriteLine(exception);
            }
            finally
            {
                lock (_loadingThumbnails)
                {
                    _loadingThumbnails.Remove(item.Id);
                }
            }
        }
    }

    private async Task LoadThumbnailAsync(ClipItem item)
    {
        var thumb = await DecodeThumbnailOffThreadAsync(item);
        if (thumb is not null) item.Thumbnail = thumb;
    }

    /// <summary>
    /// 优先读取采集时存下的 96px 小图（几 KB）；旧记录没有时才读原图解码一次，并把小图写回库，下次直接命中。
    /// 读库和解码都在线程池，只把已 Freeze 的位图交回 UI 线程。
    /// </summary>
    private Task<BitmapSource?> DecodeThumbnailOffThreadAsync(ClipItem item)
    {
        var clipId = item.Id;
        return Task.Run(async () =>
        {
            var stored = await _repository.GetThumbnailAsync(clipId).ConfigureAwait(false);
            if (stored is not null)
            {
                var small = ImageCodec.DecodeThumbnail(stored.Data, false, ImageCodec.ThumbnailMaxSide);
                if (small is not null)
                {
                    _ = Dispatcher.BeginInvoke(() => item.SetImageSize(stored.SourceWidth, stored.SourceHeight));
                    return small;
                }
            }

            var image = await _repository.GetImageDataAsync(clipId).ConfigureAwait(false);
            if (image is null) return null;
            var created = ImageCodec.CreateThumbnail(image.Data, image.Format == "CF_DIB");
            if (created is null) return null;
            await _repository.SaveThumbnailAsync(clipId, created).ConfigureAwait(false);
            _ = Dispatcher.BeginInvoke(() => item.SetImageSize(created.SourceWidth, created.SourceHeight));
            return ImageCodec.DecodeThumbnail(created.Data, false, ImageCodec.ThumbnailMaxSide);
        });
    }

    private async void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (SnippetEditorPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape) { CloseSnippetEditor(); e.Handled = true; }
            else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; await SaveSnippetAsync(); }
            return; // 编辑器里的回车、Ctrl+C 等交给文本框
        }
        if (e.Key == Key.Escape)
        {
            if (QrCodeOverlay.Visibility == Visibility.Visible) { QrCodeOverlay.Visibility = Visibility.Collapsed; }
            else if (PreviewPanel.Visibility == Visibility.Visible) { ClosePreviewAnimated(); }
            else if (SettingsPanel.Visibility == Visibility.Visible) { CloseSettingsAnimated(); }
            else HidePanel(force: true);
            e.Handled = true; return;
        }
        if (PreviewPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Enter)
            {
                PreviewPasteButton_Click(this, null!);
                e.Handled = true;
            }
            return;
        }
        if (SettingsPanel.Visibility == Visibility.Visible) return;
        if (CommandPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Down) { CommandList.SelectedIndex = Math.Min(CommandList.SelectedIndex + 1, Commands.Count - 1); CommandList.ScrollIntoView(CommandList.SelectedItem); e.Handled = true; return; }
            if (e.Key == Key.Up) { CommandList.SelectedIndex = Math.Max(CommandList.SelectedIndex - 1, 0); CommandList.ScrollIntoView(CommandList.SelectedItem); e.Handled = true; return; }
            if (e.Key == Key.Enter && CommandList.SelectedItem is CommandItem command) { e.Handled = true; await RunCommandAsync(command); return; }
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Q)
        {
            StartPasteQueue_Click(this, new RoutedEventArgs());
            e.Handled = true; return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Space) { ToggleRecording(); e.Handled = true; return; }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter)
        {
            e.Handled = true; await EnsureCurrentResultsAsync(); await PastePlainTextAsync(); return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.P)
        {
            e.Handled = true; await EnsureCurrentResultsAsync(); if (SelectedItem is not null) await ToggleFavoriteAsync(SelectedItem); return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.T)
        {
            e.Handled = true; await EnsureCurrentResultsAsync(); if (SelectedItem is not null) await TogglePinItemAsync(SelectedItem); return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.C)
        {
            e.Handled = true;
            await EnsureCurrentResultsAsync();
            if (ClipList.SelectedItems.Count > 1) await BatchMergeSelectedAsync();
            else if (SelectedItem is not null) await CopySelectedAsync();
            return;
        }
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (e.Key == Key.C) { e.Handled = true; await EnsureCurrentResultsAsync(); CopyAsFileMenu_Click(this, null!); return; }
            if (e.Key == Key.F) { e.Handled = true; await EnsureCurrentResultsAsync(); await PasteTransformedAsync(TextTransforms.CleanWhitespace); return; }
            if (e.Key == Key.M)
            {
                e.Handled = true;
                await EnsureCurrentResultsAsync();
                if (ClipList.SelectedItems.Count > 1) await BatchMergeSelectedAsync();
                else await PasteTransformedAsync(TextTransforms.MergeWhitespace);
                return;
            }
            if (e.Key == Key.U) { e.Handled = true; await EnsureCurrentResultsAsync(); await PasteTransformedAsync(TextTransforms.ToggleCase); return; }
        }
        if (e.Key == Key.F5 || (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.R))
        {
            e.Handled = true;
            await LoadFirstPageAsync(true);
            ShowToast("✨ 列表已刷新", "\uE72C");
            return;
        }
        // Ctrl + 数字键：只选中对应条目（不粘贴、不关面板），看清内容后再决定；数字键单独按仍是直接粘贴
        if (Keyboard.Modifiers == ModifierKeys.Control && string.IsNullOrEmpty(SearchBox.Text) && TryResolveQuickKey(e.Key, out var selectKey))
        {
            e.Handled = true;
            await EnsureCurrentResultsAsync();
            if (ResolveQuickKeyItem(Items, selectKey) is { } selectTarget)
            {
                SelectedItem = selectTarget;
                ClipList.ScrollIntoView(selectTarget);
            }
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Delete && string.IsNullOrEmpty(SearchBox.Text)) { e.Handled = true; await DeleteSelectedAsync(); return; }
        if (e.Key == Key.Space && string.IsNullOrEmpty(SearchBox.Text) && SelectedItem is not null)
        {
            // 必须在第一个 await 之前标记已处理：await 真正让出后路由已结束，空格会漏进搜索框
            e.Handled = true;
            await EnsureCurrentResultsAsync();
            if (SelectedItem is not null) await ShowPreviewAnimated(SelectedItem);
            return;
        }
        if (e.Key == Key.Enter) { e.Handled = true; await EnsureCurrentResultsAsync(); await PasteSelectedAsync(); return; }
        if (e.Key is Key.Down or Key.Up)
        {
            e.Handled = true;
            await EnsureCurrentResultsAsync();
            ClipList.SelectedIndex = e.Key == Key.Down ? Math.Min(ClipList.SelectedIndex + 1, Items.Count - 1) : Math.Max(ClipList.SelectedIndex - 1, 0);
            if (ClipList.SelectedItem is not null) ClipList.ScrollIntoView(ClipList.SelectedItem);
            return;
        }
        if (e.Key is Key.PageDown or Key.PageUp)
        {
            e.Handled = true;
            await EnsureCurrentResultsAsync();
            int pageSize = 8;
            int newIndex = e.Key == Key.PageDown ? Math.Min(ClipList.SelectedIndex + pageSize, Items.Count - 1) : Math.Max(ClipList.SelectedIndex - pageSize, 0);
            ClipList.SelectedIndex = newIndex;
            if (ClipList.SelectedItem is not null) ClipList.ScrollIntoView(ClipList.SelectedItem);
            return;
        }
        if (string.IsNullOrEmpty(SearchBox.Text) && TryResolveQuickKey(e.Key, out var keyNum))
        {
            e.Handled = true;
            await EnsureCurrentResultsAsync();
            if (ResolveQuickKeyItem(Items, keyNum) is { } targetItem)
            {
                SelectedItem = targetItem;
                await PasteSelectedAsync();
            }
        }
    }

    /// <summary>数字键 1~9（主键盘或小键盘）映射成快捷编号；其他按键返回 false。</summary>
    internal static bool TryResolveQuickKey(System.Windows.Input.Key key, out int keyNumber)
    {
        keyNumber = key switch
        {
            >= Key.D1 and <= Key.D9 => key - Key.D1 + 1,
            >= Key.NumPad1 and <= Key.NumPad9 => key - Key.NumPad1 + 1,
            _ => 0
        };
        return keyNumber is >= 1 and <= 9;
    }

    /// <summary>按当前可见区块的编号取条目；编号对不上时退回列表位置，取不到返回 null。</summary>
    internal static ClipItem? ResolveQuickKeyItem(IReadOnlyList<ClipItem> items, int keyNumber)
    {
        var byBadge = items.FirstOrDefault(item => item.ViewportQuickKey == keyNumber);
        if (byBadge is not null) return byBadge;
        var fallbackIndex = keyNumber - 1;
        return fallbackIndex >= 0 && fallbackIndex < items.Count ? items[fallbackIndex] : null;
    }

    private async Task RunCommandAsync(CommandItem command)
    {
        switch (command.Key)
        {
            case "recording": ToggleRecording(); ClearCommandMode(); break;
            case "refresh": ClearCommandMode(); await LoadFirstPageAsync(true); break;
            case "new-snippet": ClearCommandMode(); OpenSnippetEditor(null); break;
            default:
                _filter = command.Key;
                SectionTitle = FilterTitle(command.Key);
                SelectFilterChip(command.Key);
                ClearCommandMode();
                _pendingRowEntrance = true;
                await LoadFirstPageAsync(false);
                break;
        }
    }

    private void ClearCommandMode()
    {
        _suppressSearchRefresh = true; SearchText = string.Empty; SearchBox.Clear(); _suppressSearchRefresh = false;
        CommandPanel.Visibility = Visibility.Collapsed; SearchBox.Focus();
    }

    private void RecordingButton_Click(object sender, RoutedEventArgs e) => ToggleRecording();
    private void ToggleRecording()
    {
        _monitor.TogglePaused();
        OnPropertyChanged(nameof(RecordingText)); OnPropertyChanged(nameof(RecordingIcon)); OnPropertyChanged(nameof(RecordingColor));
        UpdateTrayText();
    }
    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsPanel.Visibility == Visibility.Visible)
        {
            CloseSettingsAnimated();
            return;
        }
        ShowSettingsAnimated();
    }
    private void CloseSettingsButton_Click(object sender, RoutedEventArgs e) => CloseSettingsAnimated();
    private async void RefreshHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        CloseSettingsAnimated();
        await LoadFirstPageAsync(true);
    }
    private async void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            "将删除全部未收藏的剪贴板历史。收藏内容会保留，此操作无法撤销。",
            "清空非收藏历史",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;
        await _repository.ClearUnfavoritedAsync();
        CloseSettingsAnimated();
        await LoadFirstPageAsync(false);
    }
    private void HistoryLimit_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ComboBox box) return;
        box.SelectedItem = box.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => Convert.ToString(item.Tag) == _settings.HistoryLimit.ToString());
    }
    private void HistoryLimit_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { IsLoaded: true, SelectedItem: ComboBoxItem item }
            && int.TryParse(Convert.ToString(item.Tag), out var limit))
        {
            _settings.HistoryLimit = limit; OnPropertyChanged(nameof(HistoryLimit)); _ = _repository.TrimAsync(limit);
        }
    }
    private void SettingsTab_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsChange || !IsLoaded || sender is not RadioButton { Tag: string page }) return;
        SelectSettingsPage(page, animate: true);
    }
    private void AccentTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsChange || sender is not ComboBox { IsLoaded: true, SelectedItem: ComboBoxItem item }) return;
        _settings.AccentTheme = Convert.ToString(item.Tag) ?? "blue";
        ApplyAppearanceSettings();
    }
    private void ThemeMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsChange || sender is not ComboBox { IsLoaded: true, SelectedItem: ComboBoxItem item }) return;
        _settings.ThemeMode = Convert.ToString(item.Tag) ?? "auto";
        ApplyAppearanceSettings();
    }

    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_settings.ThemeMode)
        {
            case "auto":
                _settings.ThemeMode = "light";
                ShowToast("已切换为：浅色模式 ☀️", "\uE706");
                break;
            case "light":
                _settings.ThemeMode = "dark";
                ShowToast("已切换为：夜间深色模式 🌙", "\uE708");
                break;
            default:
                _settings.ThemeMode = "auto";
                ShowToast("已切换为：自动模式 🌐 (按时区日夜/系统设置自适应)", "\uE774");
                break;
        }
        ApplyAppearanceSettings();
        SynchronizeSettingsControls();
    }

    private void PinWindowButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinnedOnTop = !_isPinnedOnTop;
        UpdatePinWindowState();
        if (_isPinnedOnTop)
        {
            ShowToast("📌 已开启常驻置顶 (失去焦点不隐藏)", "\uE840");
        }
        else
        {
            ShowToast("已取消常驻置顶");
        }
    }

    private void UpdatePinWindowState()
    {
        if (PinWindowButton == null || PinWindowIcon == null) return;
        if (_isPinnedOnTop)
        {
            Topmost = true;
            PinWindowButton.Background = System.Windows.Application.Current.FindResource("AccentBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DodgerBlue;
            PinWindowIcon.Fill = System.Windows.Media.Brushes.White;
            PinWindowButton.ToolTip = "取消常驻置顶 (当前处于置顶状态，失去焦点不隐藏)";
        }
        else
        {
            PinWindowButton.Background = System.Windows.Media.Brushes.Transparent;
            PinWindowIcon.Fill = System.Windows.Application.Current.FindResource("TextSecondaryBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray;
            PinWindowButton.ToolTip = "常驻置顶窗口 (失去焦点不隐藏)";
        }
    }

    private void ListDensity_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsChange || sender is not ComboBox { IsLoaded: true, SelectedItem: ComboBoxItem item }) return;
        _settings.ListDensity = Convert.ToString(item.Tag) ?? "standard";
        ApplyAppearanceSettings();
    }
    private void Hotkey_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsChange || sender is not ComboBox { IsLoaded: true, SelectedItem: ComboBoxItem item }) return;
        var selected = Convert.ToString(item.Tag) ?? "ctrl_b";
        if (TryRegisterHotkey(selected, persist: true)) return;
        _suppressSettingsChange = true;
        try { SelectComboItem(HotkeyBox, _activeHotkeyId ?? _settings.Hotkey); }
        finally { _suppressSettingsChange = false; }
    }
    private void ExcludedApps_LostFocus(object sender, RoutedEventArgs e) => SaveExcludedApps();
    private void ExcludedApps_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ExcludedAppsPlaceholder is not null)
            ExcludedAppsPlaceholder.Visibility = string.IsNullOrWhiteSpace(ExcludedAppsBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }
    private void ResetCustomSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.AccentTheme = "blue";
        _settings.ThemeMode = "auto";
        _settings.ListDensity = "standard";
        _settings.ExcludedApps = string.Empty;
        ExcludedAppsBox.Text = string.Empty;
        ApplyAppearanceSettings();
        _ = TryRegisterHotkey("ctrl_b", persist: true);
        SynchronizeSettingsControls();
    }
    private void DoneSettingsButton_Click(object sender, RoutedEventArgs e) => CloseSettingsAnimated();
    private void ExitButton_Click(object sender, RoutedEventArgs e) => ExitApplication();
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (e.LeftButton == MouseButtonState.Pressed && e.OriginalSource is not TextBox) DragMove(); }
    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_isPinnedOnTop) return;
        var elapsed = (DateTimeOffset.UtcNow - _lastShownAt).TotalMilliseconds;
        App.LogDebug($"Window_Deactivated called, elapsed={elapsed:F0}ms");
        if (elapsed < 450) return;
        if (!_keepVisibleForQa && !Environment.GetCommandLineArgs().Contains("--qa", StringComparer.OrdinalIgnoreCase) && SettingsPanel.Visibility != Visibility.Visible && SnippetEditorPanel.Visibility != Visibility.Visible)
            Dispatcher.BeginInvoke(() => HidePanel(false), DispatcherPriority.Background);
    }
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExiting) { e.Cancel = true; HidePanel(force: true); return; }
        if (_runtimeInitialized)
        {
            _pasteQueue?.Dispose();
            _pasteHud?.Close();
            if (_foregroundHook != IntPtr.Zero) { NativeMethods.UnhookWinEvent(_foregroundHook); _foregroundHook = IntPtr.Zero; }
            _ocr?.Dispose();
            NativeMethods.UnregisterHotKey(_windowHandle, HotkeyId); NativeMethods.RemoveClipboardFormatListener(_windowHandle); _windowSource?.RemoveHook(WindowMessageHook);
        }
        _notifyIcon?.Dispose();
        try { Directory.Delete(Path.Combine(Path.GetTempPath(), "DittoFlow", "DragCache"), recursive: true); } catch { }
    }
    private void HidePanel(bool force = false)
    {
        if (_isPinnedOnTop && !force) return;
        App.LogDebug("HidePanel called");
        SaveExcludedApps();
        _searchCancellation?.Cancel(); _searchCancellation = null; _suppressSearchRefresh = true; SearchText = string.Empty; SearchBox.Clear(); _suppressSearchRefresh = false;
        SettingsPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.BeginAnimation(UIElement.OpacityProperty, null);
        SettingsSheetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        SettingsSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        SettingsSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        SettingsPanel.Opacity = 1.0;
        SettingsSheetTranslate.Y = 0;
        SettingsSheetScale.ScaleX = 1.0;
        SettingsSheetScale.ScaleY = 1.0;
        SnippetEditorPanel.Visibility = Visibility.Collapsed;
        CommandPanel.Visibility = Visibility.Collapsed;
        RootGlass.BeginAnimation(UIElement.OpacityProperty, null);
        WindowTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RootGlass.Opacity = 1.0;
        WindowTranslate.Y = 0;
        WindowScale.ScaleX = 1.0;
        WindowScale.ScaleY = 1.0;
        StopScrollTicker();
        Topmost = _isPinnedOnTop;
        Hide();
        _themeAutoCheckTimer?.Stop();
        ScheduleIdleTrim();
    }

    private DispatcherTimer? _idleTrimTimer;

    // 每次隐藏都立刻整理内存会让下一次唤出重新缺页、变慢；改为隐藏后空闲一段时间再整理一次
    private void ScheduleIdleTrim()
    {
        _idleTrimTimer ??= CreateIdleTrimTimer();
        _idleTrimTimer.Stop();
        _idleTrimTimer.Start();
    }

    private DispatcherTimer CreateIdleTrimTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(45) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!IsVisible) TrimWorkingSet();
        };
        return timer;
    }

    private void InitializeTrayIcon()
    {
        var icon = Environment.ProcessPath is { } path ? System.Drawing.Icon.ExtractAssociatedIcon(path) : null;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 Ditto Flow", null, (_, _) => Dispatcher.Invoke(() => ShowPanel()));
        menu.Items.Add("暂停 / 恢复记录", null, (_, _) => Dispatcher.Invoke(ToggleRecording));
        menu.Items.Add("刷新历史", null, (_, _) => Dispatcher.Invoke(async () => await LoadFirstPageAsync(true)));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => Dispatcher.Invoke(ExitApplication));
        _notifyIcon = new Forms.NotifyIcon { Icon = icon ?? System.Drawing.SystemIcons.Application, Visible = true, ContextMenuStrip = menu };
        UpdateTrayText();
        _notifyIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() => ShowPanel());
    }
    private void UpdateTrayText() { if (_notifyIcon is not null) _notifyIcon.Text = _monitor.IsPaused ? "Ditto Flow — 已暂停记录" : "Ditto Flow — 正在记录"; }
    private void ExitApplication() { _isExiting = true; Close(); System.Windows.Application.Current.Shutdown(); }

    private void PositionBottomCenter()
    {
        var pointer = Forms.Cursor.Position; var screen = Forms.Screen.FromPoint(pointer); var area = screen.WorkingArea; var scale = VisualTreeHelper.GetDpi(this);
        var widthPx = (ActualWidth > 0 ? ActualWidth : Width) * scale.DpiScaleX; var heightPx = (ActualHeight > 0 ? ActualHeight : Height) * scale.DpiScaleY;
        var placement = CalculateBottomCenter(area, widthPx, heightPx, scale.DpiScaleX, scale.DpiScaleY, 22);
        Left = placement.Left; Top = placement.Top;
    }

    internal static (double Left, double Top) CalculateBottomCenter(
        System.Drawing.Rectangle workingArea,
        double widthPixels,
        double heightPixels,
        double scaleX,
        double scaleY,
        double bottomInsetDip)
    {
        var xPixels = workingArea.Left + (workingArea.Width - widthPixels) / 2;
        var yPixels = workingArea.Bottom - heightPixels - bottomInsetDip * scaleY;
        return (xPixels / scaleX, yPixels / scaleY);
    }

    private readonly record struct ForegroundAppInfo(string Label, string ProcessName);

    private ForegroundAppInfo GetForegroundAppInfo()
    {
        try
        {
            var handle = NativeMethods.GetForegroundWindow(); NativeMethods.GetWindowThreadProcessId(handle, out var processId);
            if (processId == 0 || processId == Environment.ProcessId) return new(string.Empty, string.Empty);
            using var process = Process.GetProcessById((int)processId);
            var processName = process.ProcessName;
            var label = processName switch
            {
                "msedge" => "Microsoft Edge", "chrome" => "Google Chrome", "Code" => "Visual Studio Code", "explorer" => "资源管理器",
                "WeChat" => "微信", "WINWORD" => "Microsoft Word", "EXCEL" => "Microsoft Excel", _ => processName
            };
            return new(label, processName);
        }
        catch { return new(string.Empty, string.Empty); }
    }

    private void RegisterInitialHotkey()
    {
        foreach (var id in new[] { _settings.Hotkey, "ctrl_b", "ctrl_shift_v" }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!TryRegisterHotkey(id, persist: false)) continue;
            _settings.Hotkey = id;
            return;
        }
        HotkeyLabel = "启动图标打开";
        HotkeyStatusText = "系统快捷键均被占用";
    }

    private bool TryRegisterHotkey(string id, bool persist)
    {
        if (!HotkeyOptions.TryGetValue(id, out var option)) return false;
        if (_windowHandle == IntPtr.Zero)
        {
            _activeHotkeyId = option.Id;
            HotkeyLabel = option.Label;
            if (persist) _settings.Hotkey = option.Id;
            return true;
        }

        var previousId = _activeHotkeyId;
        if (previousId is not null) NativeMethods.UnregisterHotKey(_windowHandle, HotkeyId);
        if (NativeMethods.RegisterHotKey(_windowHandle, HotkeyId, option.Modifiers | NativeMethods.ModNoRepeat, option.Key))
        {
            App.LogDebug($"RegisterHotKey SUCCEEDED for {option.Id} ({option.Label})");
            _activeHotkeyId = option.Id;
            HotkeyLabel = option.Label;
            HotkeyStatusText = "从当前应用打开面板";
            if (persist) _settings.Hotkey = option.Id;
            return true;
        }
        App.LogDebug($"RegisterHotKey FAILED for {option.Id} ({option.Label})");

        if (previousId is not null && HotkeyOptions.TryGetValue(previousId, out var previous))
        {
            _ = NativeMethods.RegisterHotKey(_windowHandle, HotkeyId, previous.Modifiers | NativeMethods.ModNoRepeat, previous.Key);
            _activeHotkeyId = previous.Id;
            HotkeyLabel = previous.Label;
            HotkeyStatusText = $"{option.Label} 已被占用，仍使用 {previous.Label}";
        }
        else
        {
            _activeHotkeyId = null;
            HotkeyLabel = "启动图标打开";
            HotkeyStatusText = $"{option.Label} 已被占用";
        }
        return false;
    }

    private bool _isDarkModeApplied;
    private DispatcherTimer? _themeAutoCheckTimer;

    private void InitializeThemeTimer()
    {
        _themeAutoCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _themeAutoCheckTimer.Tick += (_, _) => CheckAutoTheme();
        // 只在面板可见时轮询；隐藏期间停止，唤出时 ShowPanel 会先检查一次再启动
    }

    private void CheckAutoTheme()
    {
        if (string.Equals(_settings.ThemeMode, "auto", StringComparison.OrdinalIgnoreCase))
        {
            bool targetDark = ShouldBeDarkMode("auto");
            if (targetDark != _isDarkModeApplied)
            {
                ApplyAppearanceSettings();
            }
        }
    }

    private void ApplyAppearanceSettings()
    {
        bool isDark = ShouldBeDarkMode(_settings.ThemeMode);
        _isDarkModeApplied = isDark;

        var accentHex = (_settings.AccentTheme, isDark) switch
        {
            ("mint", true) => "#34D399",
            ("mint", false) => "#10B981",
            ("purple", true) => "#A78BFA",
            ("purple", false) => "#8B5CF6",
            ("orange", true) => "#FBBF24",
            ("orange", false) => "#F59E0B",
            (_, true) => "#3B82F6",
            (_, false) => "#2563EB"
        };
        var accentHoverHex = (_settings.AccentTheme, isDark) switch
        {
            ("mint", true) => "#6EE7B7",
            ("mint", false) => "#059669",
            ("purple", true) => "#C4B5FD",
            ("purple", false) => "#7C3AED",
            ("orange", true) => "#FCD34D",
            ("orange", false) => "#D97706",
            (_, true) => "#60A5FA",
            (_, false) => "#1D4ED8"
        };
        var accentPressedHex = (_settings.AccentTheme, isDark) switch
        {
            ("mint", _) => "#047857",
            ("purple", _) => "#6D28D9",
            ("orange", _) => "#B45309",
            (_, _) => "#1E40AF"
        };

        SetResourceColor("AccentBrush", accentHex);
        SetResourceColor("AccentHoverBrush", accentHoverHex);
        SetResourceColor("AccentPressedBrush", accentPressedHex);

        if (isDark)
        {
            // Dark Midnight Slate palette (Exact match to reference photo)
            SetResourceColor("WindowBrush", "#141A26");
            SetResourceColor("SurfaceBrush", "#1B2332");
            SetResourceColor("SurfaceRaisedBrush", "#1E2738");
            SetResourceColor("BorderBrush", "#222D3E");
            SetResourceColor("GlassChromeBrush", "#141A26");
            SetResourceColor("GlassControlBrush", "#1B2332");
            SetResourceColor("GlassControlHoverBrush", "#253144");
            SetResourceColor("GlassControlActiveBrush", "#2E3D54");
            SetResourceColor("GlassLineBrush", "#222D3E");
            SetResourceColor("GlassLineSubtleBrush", "#1C2433");
            SetResourceColor("GlassLineDarkBrush", "#2E3D54");
            SetResourceColor("ContentBrush", "#141A26");
            SetResourceColor("CardBackgroundBrush", "#19202E");
            SetResourceColor("CardBorderBrush", "#222D3E");
            SetResourceColor("CardHoverBrush", "#1A2333");
            SetResourceColor("SubtleSeparatorBrush", "#1C2433");
            SetResourceColor("OverlayDimBrush", "#66000000");
            SetResourceColor("TextPrimaryBrush", "#F1F5F9");
            SetResourceColor("TextSecondaryBrush", "#8292A6");
            SetResourceColor("TextTertiaryBrush", "#607185");
            SetResourceColor("TextPlaceholderBrush", "#607185");
            SetResourceColor("ItemHoverBrush", "#1A2333");
            SetResourceColor("ItemSelectedBrush", "#162235");
            SetResourceColor("ItemBorderBrush", "#2563EB");
            SetResourceColor("ItemIndicatorBrush", accentHex);
            SetResourceColor("ControlInactiveTrackBrush", "#222D3E");
            SetResourceColor("NumberBadgeBrush", "#1E2838");
            SetResourceColor("NumberBadgeActiveBrush", "#1D4ED8");
            SetResourceColor("NumberBadgeActiveTextBrush", "#FFFFFF");
            SetResourceColor("TextDocIconBgBrush", "#18263D");
            SetResourceColor("ShortcutPillBrush", "#1D2638");
            SetResourceColor("ShortcutPillActiveBrush", "#2563EB");
            SetResourceColor("ShortcutPillActiveTextBrush", "#FFFFFF");
            RootGlass.Background = new SolidColorBrush((MediaColor)MediaColorConverter.ConvertFromString("#141A26"));
        }
        else
        {
            // Light Studio Clean palette (Exact match to reference photo)
            SetResourceColor("WindowBrush", "#F5F7FA");
            SetResourceColor("SurfaceBrush", "#EDF2F7");
            SetResourceColor("SurfaceRaisedBrush", "#FFFFFF");
            SetResourceColor("BorderBrush", "#E2E8F0");
            SetResourceColor("GlassChromeBrush", "#F5F7FA");
            SetResourceColor("GlassControlBrush", "#EDF2F7");
            SetResourceColor("GlassControlHoverBrush", "#E2E8F0");
            SetResourceColor("GlassControlActiveBrush", "#CBD5E1");
            SetResourceColor("GlassLineBrush", "#E2E8F0");
            SetResourceColor("GlassLineSubtleBrush", "#F1F5F9");
            SetResourceColor("GlassLineDarkBrush", "#CBD5E1");
            SetResourceColor("ContentBrush", "#F5F7FA");
            SetResourceColor("CardBackgroundBrush", "#FFFFFF");
            SetResourceColor("CardBorderBrush", "#E2E8F0");
            SetResourceColor("CardHoverBrush", "#EDF3FA");
            SetResourceColor("SubtleSeparatorBrush", "#F1F5F9");
            SetResourceColor("OverlayDimBrush", "#35000000");
            SetResourceColor("TextPrimaryBrush", "#0F172A");
            SetResourceColor("TextSecondaryBrush", "#64748B");
            SetResourceColor("TextTertiaryBrush", "#94A3B8");
            SetResourceColor("TextPlaceholderBrush", "#94A3B8");
            SetResourceColor("ItemHoverBrush", "#EDF3FA");
            SetResourceColor("ItemSelectedBrush", "#EEF5FE");
            SetResourceColor("ItemBorderBrush", "#3B82F6");
            SetResourceColor("ItemIndicatorBrush", accentHex);
            SetResourceColor("ControlInactiveTrackBrush", "#E2E8F0");
            SetResourceColor("NumberBadgeBrush", "#EEF2F6");
            SetResourceColor("NumberBadgeActiveBrush", "#DBEAFE");
            SetResourceColor("NumberBadgeActiveTextBrush", "#2563EB");
            SetResourceColor("TextDocIconBgBrush", "#EBF3FE");
            SetResourceColor("ShortcutPillBrush", "#EEF2F6");
            SetResourceColor("ShortcutPillActiveBrush", "#DBEAFE");
            SetResourceColor("ShortcutPillActiveTextBrush", "#2563EB");
            RootGlass.Background = new SolidColorBrush((MediaColor)MediaColorConverter.ConvertFromString("#F5F7FA"));
        }

        if (_windowHandle != IntPtr.Zero)
        {
            NativeMethods.SetWindowMatteAndCorners(_windowHandle, isDark);
        }

        RowHeight = ResolveRowHeight(_settings.ListDensity);
        OnPropertyChanged(nameof(RecordingColor));
        OnPropertyChanged(nameof(ThemeTooltip));
        OnPropertyChanged(nameof(ThemeIconGlyph));
        OnPropertyChanged(nameof(ThemeGeometry));
    }

    private static void SetResourceColor(string key, string hex)
    {
        var color = (MediaColor)MediaColorConverter.ConvertFromString(hex);
        if (System.Windows.Application.Current.Resources[key] is SolidColorBrush brush && !brush.IsFrozen)
        {
            brush.Color = color;
        }
        else
        {
            System.Windows.Application.Current.Resources[key] = new SolidColorBrush(color);
        }
    }

    internal static string GetThemeWindowColor(bool isDark) => isDark ? "#141A26" : "#F5F7FA";
    internal static bool IsInteractiveType(Type type) =>
        typeof(System.Windows.Controls.Primitives.ButtonBase).IsAssignableFrom(type);
    internal static bool IsInteractiveElement(DependencyObject? obj) =>
        FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(obj) != null ||
        (obj is FrameworkElement fe && (fe.Cursor == System.Windows.Input.Cursors.Hand || fe.ContextMenu != null));

    internal static bool ShouldBeDarkMode(string mode)
    {
        if (string.Equals(mode, "dark", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(mode, "light", StringComparison.OrdinalIgnoreCase)) return false;

        // Auto mode: Check local time in system timezone
        var hour = DateTime.Now.Hour;
        bool isNightTime = hour >= 19 || hour < 7; // 19:00 - 06:59 is night in user's timezone
        bool osDarkMode = IsWindowsInDarkMode();
        return isNightTime || osDarkMode;
    }

    internal static bool IsWindowsInDarkMode()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            if (val is int intVal) return intVal == 0;
        }
        catch { }
        return false;
    }

    internal static double ResolveRowHeight(string density) => density switch
    {
        "compact" => 46,
        "comfortable" => 64,
        _ => 56
    };

    internal static string? ResolveHotkeyLabel(string id) => HotkeyOptions.TryGetValue(id, out var option) ? option.Label : null;

    private void SynchronizeSettingsControls()
    {
        _suppressSettingsChange = true;
        try
        {
            SelectComboItem(AccentThemeBox, _settings.AccentTheme);
            SelectComboItem(ThemeModeBox, _settings.ThemeMode);
            SelectComboItem(ListDensityBox, _settings.ListDensity);
            SelectComboItem(HotkeyBox, _activeHotkeyId ?? _settings.Hotkey);
            ExcludedAppsBox.Text = _settings.ExcludedApps;
            PlainTextAppsBox.Text = _settings.PlainTextPasteApps;
            TrimAppsBox.Text = _settings.TrimPasteApps;
            OcrEnabledToggle.IsChecked = _settings.OcrEnabled;
            UpdateOcrStatusText();
        }
        finally { _suppressSettingsChange = false; }
    }

    private void UpdateOcrStatusText()
    {
        OcrStatusText.Text = !_settings.OcrEnabled
            ? "已关闭：新截图不再识别，已识别的文字仍可搜索"
            : _ocr is { IsAvailable: false }
                ? "当前系统没有可用的 OCR 语言包（设置 → 时间和语言 → 语言 中添加）"
                : "系统自带引擎，本机离线；识别后可直接搜索截图里的文字";
    }

    private void OcrEnabledToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsChange || !_settingsControlsReady) return;
        _settings.OcrEnabled = OcrEnabledToggle.IsChecked == true;
        if (_settings.OcrEnabled) EnsureOcr()?.Schedule(TimeSpan.FromSeconds(1));
        else _ocr?.Dispose();
        if (!_settings.OcrEnabled) _ocr = null;
        UpdateOcrStatusText();
    }

    private void PasteRuleApps_LostFocus(object sender, RoutedEventArgs e) => SavePasteRuleApps();

    private void SavePasteRuleApps()
    {
        if (!_settingsControlsReady) return;
        _settings.PlainTextPasteApps = PlainTextAppsBox.Text;
        _settings.TrimPasteApps = TrimAppsBox.Text;
        PlainTextAppsBox.Text = _settings.PlainTextPasteApps;
        TrimAppsBox.Text = _settings.TrimPasteApps;
    }

    private void ResetRulesSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.PlainTextPasteApps = AppSettings.DefaultTerminalApps;
        _settings.TrimPasteApps = AppSettings.DefaultTerminalApps;
        _settings.OcrEnabled = true;
        SynchronizeSettingsControls();
        EnsureOcr()?.Schedule(TimeSpan.FromSeconds(1));
        ShowToast("粘贴与识别设置已恢复默认");
    }

    private void ShowSettingsAnimated(string page = "general")
    {
        SynchronizeSettingsControls();
        SelectSettingsPage(page, animate: false);
        SettingsPanel.Visibility = Visibility.Visible;

        var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(180)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        SettingsPanel.BeginAnimation(UIElement.OpacityProperty, fadeIn);

        var slideUp = new System.Windows.Media.Animation.DoubleAnimation(16.0, 0.0, new Duration(TimeSpan.FromMilliseconds(220)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        SettingsSheetTranslate.BeginAnimation(TranslateTransform.YProperty, slideUp);

        var scale = new System.Windows.Media.Animation.DoubleAnimation(0.96, 1.0, new Duration(TimeSpan.FromMilliseconds(220)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        SettingsSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        SettingsSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private void CloseSettingsAnimated()
    {
        SaveExcludedApps();
        var fadeOut = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.0, new Duration(TimeSpan.FromMilliseconds(140)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        var slideDown = new System.Windows.Media.Animation.DoubleAnimation(0.0, 10.0, new Duration(TimeSpan.FromMilliseconds(140)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        fadeOut.Completed += (_, _) =>
        {
            SettingsPanel.Visibility = Visibility.Collapsed;
            SettingsPanel.BeginAnimation(UIElement.OpacityProperty, null);
            SettingsSheetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            SettingsSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            SettingsSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            SettingsPanel.Opacity = 1.0;
            SettingsSheetTranslate.Y = 0;
            SettingsSheetScale.ScaleX = 1.0;
            SettingsSheetScale.ScaleY = 1.0;
        };
        SettingsPanel.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        SettingsSheetTranslate.BeginAnimation(TranslateTransform.YProperty, slideDown);
    }

    private void SelectSettingsPage(string page, bool animate = true)
    {
        var pages = new (string Key, FrameworkElement Content, FrameworkElement Actions, TranslateTransform Translate, RadioButton Tab)[]
        {
            ("general", GeneralSettingsContent, GeneralSettingsActions, GeneralContentTranslate, GeneralSettingsTab),
            ("custom", CustomSettingsContent, CustomSettingsActions, CustomContentTranslate, CustomSettingsTab),
            ("rules", RulesSettingsContent, RulesSettingsActions, RulesContentTranslate, RulesSettingsTab)
        };
        var targetIndex = Math.Max(0, Array.FindIndex(pages, candidate => candidate.Key == page));
        var previousIndex = Array.FindIndex(pages, candidate => candidate.Content.Visibility == Visibility.Visible);
        var target = pages[targetIndex];
        foreach (var candidate in pages)
        {
            var visible = ReferenceEquals(candidate.Content, target.Content);
            candidate.Content.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            candidate.Actions.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        if (animate && IsLoaded && IsVisible)
        {
            var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(160)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            // 往右边的标签切换时内容从右侧滑入，往左则从左侧滑入
            var slide = new System.Windows.Media.Animation.DoubleAnimation(targetIndex >= previousIndex ? 8.0 : -8.0, 0.0, new Duration(TimeSpan.FromMilliseconds(160)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            target.Content.BeginAnimation(UIElement.OpacityProperty, fadeIn);
            target.Translate.BeginAnimation(TranslateTransform.XProperty, slide);
        }
        else
        {
            target.Content.BeginAnimation(UIElement.OpacityProperty, null);
            target.Translate.BeginAnimation(TranslateTransform.XProperty, null);
            target.Content.Opacity = 1.0;
            target.Translate.X = 0;
        }

        _suppressSettingsChange = true;
        try
        {
            foreach (var candidate in pages) candidate.Tab.IsChecked = ReferenceEquals(candidate.Content, target.Content);
        }
        finally { _suppressSettingsChange = false; }
    }

    private void SaveExcludedApps()
    {
        if (!_settingsControlsReady) return;
        SavePasteRuleApps();
        _settings.ExcludedApps = ExcludedAppsBox.Text;
        if (!string.Equals(ExcludedAppsBox.Text, _settings.ExcludedApps, StringComparison.Ordinal))
            ExcludedAppsBox.Text = _settings.ExcludedApps;
    }

    private static void SelectComboItem(ComboBox box, string tag)
    {
        box.SelectedItem = box.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(Convert.ToString(item.Tag), tag, StringComparison.OrdinalIgnoreCase));
    }

    private void EnsureScrollViewer() => _clipScrollViewer ??= FindVisualChild<ScrollViewer>(ClipList);
    private static string FilterTitle(string filter) => filter switch
    {
        "text" => "文本记录",
        "image" => "图片记录",
        "file" => "文件记录",
        "pinned" => "常用短语",
        "favorite" => "我的收藏",
        "snippet" => "片段模板",
        _ => "最近记录"
    };

    private void SelectFilterChip(string filter)
    {
        _suppressFilterChange = true;
        try
        {
            foreach (var chip in FilterBar.Children.OfType<RadioButton>())
                chip.IsChecked = string.Equals(Convert.ToString(chip.Tag), filter, StringComparison.Ordinal);
        }
        finally { _suppressFilterChange = false; }
        MoveFilterIndicator(animate: IsVisible);
    }
    private static void TrimWorkingSet()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        using var process = Process.GetCurrentProcess();
        NativeMethods.EmptyWorkingSet(process.Handle);
    }
    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index); if (child is T match) return match;
            var descendant = FindVisualChild<T>(child); if (descendant is not null) return descendant;
        }
        return null;
    }
    private void UpdateViewportQuickKeys()
    {
        if (Items.Count == 0) return;

        EnsureScrollViewer();
        // 以实际生成的行容器位置判断首个可见行，而不是按固定行高估算（真实行高含边框和外边距，估算会让 1~9 对错行）
        int firstVisibleIndex = 0;
        if (_clipScrollViewer is not null && _clipScrollViewer.VerticalOffset > 1)
        {
            for (int i = 0; i < Items.Count; i++)
            {
                if (ClipList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container || !container.IsVisible) continue;
                var bottom = container.TransformToAncestor(_clipScrollViewer).Transform(new System.Windows.Point(0, container.ActualHeight)).Y;
                if (bottom > container.ActualHeight / 2) { firstVisibleIndex = i; break; }
            }
        }

        // 从当前可见的第一行起依次编 1~9，滚动到哪里编号就跟到哪里
        for (int i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            int keyNum = i >= firstVisibleIndex && i < firstVisibleIndex + 9 ? i - firstVisibleIndex + 1 : 0;
            if (keyNum is >= 1 and <= 9)
            {
                if (item.ViewportQuickKey != keyNum) item.ViewportQuickKey = keyNum;
            }
            else
            {
                if (item.ViewportQuickKey != null) item.ViewportQuickKey = null;
            }
        }
    }

    private void RenumberItems()
    {
        for (var index = 0; index < Items.Count; index++)
        {
            Items[index].RowNumber = index + 1;
        }
        AssignGroupHeaders();
        // RowNumber 已经会发出变更通知，不再 Items.Refresh() 重建全部行容器（那会重放所有行动画并造成卡顿）
        UpdateViewportQuickKeys();
    }
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
