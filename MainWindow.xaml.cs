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
    private DispatcherTimer? _foregroundTracker;
    private IntPtr _windowHandle;
    private IntPtr _previousForeground;
    private DateTimeOffset _previousForegroundCapturedAt;
    private bool _runtimeInitialized;
    private bool _isExiting;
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
    private double _rowHeight = 44;
    private ClipItem? _selectedItem;
    private ClipItem? _currentPreviewItem;
    private DispatcherTimer? _toastTimer;
    private DateTimeOffset _lastShownAt = DateTimeOffset.MinValue;

    public MainWindow(bool keepVisibleForQa)
    {
        _keepVisibleForQa = keepVisibleForQa;
        _repository = new ClipRepository();
        _monitor = new ClipboardMonitor();
        _writer = new ClipboardWriter(_repository, _monitor);
        _migration = new DittoMigrationService(_repository);
        _settings = new AppSettings();
        Commands =
        [
            new("显示全部", "清除筛选", "\uE8A9", "all"),
            new("只看文本", "type:text", "\uE8D2", "text"),
            new("只看图片", "type:image", "\uEB9F", "image"),
            new("只看文件", "type:file", "\uE8A5", "file"),
            new("只看常用", "is:pinned", "\uE718", "pinned"),
            new("只看收藏", "is:favorite", "\uE718", "favorite"),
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
        _windowSource = HwndSource.FromHwnd(_windowHandle);
        if (_windowSource?.CompositionTarget is { } compositionTarget)
            compositionTarget.BackgroundColor = Colors.Transparent;
        NativeMethods.EnableAcrylicBackdrop(_windowHandle);
        _windowSource?.AddHook(WindowMessageHook);
        NativeMethods.AddClipboardFormatListener(_windowHandle);
        RegisterInitialHotkey();
        _foregroundTracker = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _foregroundTracker.Tick += TrackForegroundWindow;
        _foregroundTracker.Start();
        InitializeTrayIcon();
        _runtimeInitialized = true;
        _ = InitializeDataAsync();
    }

    private async Task InitializeDataAsync()
    {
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
    }

    public async void ShowPanel(IntPtr requestedForeground = default)
    {
        var foreground = requestedForeground != IntPtr.Zero ? requestedForeground : NativeMethods.GetForegroundWindow();
        var hasRecentTrackedTarget = _previousForeground != IntPtr.Zero
                                     && DateTimeOffset.UtcNow - _previousForegroundCapturedAt < TimeSpan.FromSeconds(1);
        if (foreground != IntPtr.Zero
            && foreground != _windowHandle
            && (requestedForeground != IntPtr.Zero || !hasRecentTrackedTarget))
        {
            _previousForeground = foreground;
            _previousForegroundCapturedAt = DateTimeOffset.UtcNow;
        }
        _lastShownAt = DateTimeOffset.UtcNow;
        CheckAutoTheme();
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
            var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(160)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            var slideUp = new System.Windows.Media.Animation.DoubleAnimation(10.0, 0.0, new Duration(TimeSpan.FromMilliseconds(160)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            var scale = new System.Windows.Media.Animation.DoubleAnimation(0.97, 1.0, new Duration(TimeSpan.FromMilliseconds(160)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };

            RootGlass.BeginAnimation(UIElement.OpacityProperty, fadeIn);
            WindowTranslate.BeginAnimation(TranslateTransform.YProperty, slideUp);
            WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
            WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        }

        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
        await LoadFirstPageAsync(true);
    }

    public void SetQaSearch(string value)
    {
        SearchText = value;
        SearchBox.Text = value;
        SearchBox.CaretIndex = value.Length;
    }

    public async Task RenderPreviewAsync(string outputPath, bool showSettings, bool showCustomSettings = false, bool showQuickLook = false)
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
        SettingsPanel.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        if (showSettings)
        {
            SettingsPanel.Opacity = 1.0;
            SettingsSheetTranslate.Y = 0;
            SettingsSheetScale.ScaleX = 1.0;
            SettingsSheetScale.ScaleY = 1.0;
            SynchronizeSettingsControls();
            SelectSettingsPage(showCustomSettings, animate: false);
        }
        else if (showQuickLook && Items.Count > 0)
        {
            await ShowPreviewAnimated(Items[0]);
            PreviewPanel.Opacity = 1.0;
            PreviewSheetTranslate.Y = 0;
            PreviewSheetScale.ScaleX = 1.0;
            PreviewSheetScale.ScaleY = 1.0;
        }
        UpdateLayout();
        await Task.Delay(250);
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
            Items.Clear();
            foreach (var item in page.Items) { item.RowNumber = Items.Count + 1; Items.Add(item); }
            _nextCursor = page.NextCursor;
            _totalCount = page.TotalCount;
            _loadedSearch = query;
            _loadedFilter = filter;
            _hasDeferredNewest = _historyRevision != historyRevision;
            SelectedItem = selectedId is null ? Items.FirstOrDefault() : Items.FirstOrDefault(item => item.Id == selectedId) ?? Items.FirstOrDefault();
            UpdateResultState();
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
            _totalCount = page.TotalCount;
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
        ResultSummary = _nextCursor is null ? $"{_totalCount} 项" : $"已显示 {Items.Count} / {_totalCount} 项";
        EmptyState.Visibility = Items.Count == 0 && CommandPanel.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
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

    private void TrackForegroundWindow(object? sender, EventArgs e)
    {
        if (IsVisible) return;
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground != IntPtr.Zero && foreground != _windowHandle)
        {
            _previousForeground = foreground;
            _previousForegroundCapturedAt = DateTimeOffset.UtcNow;
        }
    }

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
        if (commandMode) { CommandList.SelectedIndex = 0; return; }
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
        AnimateListTransition();
        await LoadFirstPageAsync(false);
    }

    private void AnimateListTransition()
    {
        var fade = new System.Windows.Media.Animation.DoubleAnimation
        {
            From = 0.20,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        var slide = new System.Windows.Media.Animation.DoubleAnimation
        {
            From = 8.0,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(240),
            EasingFunction = new System.Windows.Media.Animation.QuarticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        var scale = new System.Windows.Media.Animation.DoubleAnimation
        {
            From = 0.985,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(240),
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        ClipList.BeginAnimation(UIElement.OpacityProperty, fade);
        ClipListTranslate.BeginAnimation(TranslateTransform.YProperty, slide);
        ClipListScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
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
        if (selectedItems.Count > 1)
        {
            // Maintain visual display order (from top to bottom as shown in list)
            var ordered = Items.Where(it => selectedItems.Contains(it)).ToList();
            if (ordered.Count == 0) ordered = selectedItems;

            HidePanel();
            try
            {
                // Check if all selected items are files
                var fileItems = ordered.Where(it => it.Kind == ClipKind.File).ToList();
                if (fileItems.Count == ordered.Count)
                {
                    var filePaths = new List<string>();
                    foreach (var f in fileItems)
                    {
                        var formats = await _repository.GetFormatsAsync(f.Id);
                        var ff = formats.FirstOrDefault(fmt => fmt.Format == System.Windows.DataFormats.FileDrop);
                        if (ff is not null)
                        {
                            var files = System.Text.Json.JsonSerializer.Deserialize<string[]>(ff.Data) ?? [];
                            filePaths.AddRange(files.Where(File.Exists));
                        }
                        else if (File.Exists(f.Text) || Directory.Exists(f.Text))
                        {
                            filePaths.Add(f.Text);
                        }
                    }
                    if (filePaths.Count > 0)
                    {
                        await _writer.PasteFilesAsync(filePaths, _previousForeground);
                        return;
                    }
                }

                // Default: merge texts together (newline separated)
                var texts = ordered.Select(x => x.Text).Where(t => !string.IsNullOrEmpty(t)).ToList();
                if (texts.Count > 0)
                {
                    var merged = string.Join(Environment.NewLine, texts);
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
        try { await _writer.PasteClipAsync(selected.Id, _previousForeground); }
        catch (Exception exception) { Debug.WriteLine(exception); }
    }

    private async Task PasteTransformedAsync(Func<string, string> transform)
    {
        var selected = SelectedItem;
        if (selected is null || !selected.IsTransformable || string.IsNullOrWhiteSpace(selected.Text)) return;
        HidePanel();
        try { await _writer.PasteTextAsync(transform(selected.Text), _previousForeground); }
        catch (Exception exception) { Debug.WriteLine(exception); }
    }

    private async Task PastePlainTextAsync()
    {
        var selected = SelectedItem;
        if (selected is null || !selected.IsTransformable || string.IsNullOrEmpty(selected.Text)) return;
        HidePanel();
        try { await _writer.PasteTextAsync(selected.Text, _previousForeground); }
        catch (Exception exception) { Debug.WriteLine(exception); }
    }

    private async void FavoriteButton_Click(object sender, RoutedEventArgs e) { if (sender is Button { Tag: ClipItem item }) await ToggleFavoriteAsync(item); }
    private async Task ToggleFavoriteAsync(ClipItem item)
    {
        item.IsFavorite = !item.IsFavorite;
        await _repository.SetFavoriteAsync(item.Id, item.IsFavorite);
        if (_filter == "favorite" && !item.IsFavorite) await LoadFirstPageAsync(false);
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var menu = (ContextMenu)Resources["SharedClipContextMenu"];
        var transformable = SelectedItem?.IsTransformable == true;
        foreach (var item in menu.Items.OfType<MenuItem>().Where(item => Equals(item.Tag, "Transform")))
            item.IsEnabled = transformable;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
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

        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(ClipList, source) is ListViewItem item &&
            item.IsSelected)
        {
            // 如果点击的是已经选中的条目，拦截默认按下取消选择的行为，以等待后续可能的拖拽
            _dragPendingOnSelectedItem = true;
            _dragPendingItem = item;
            _dragPendingModifier = Keyboard.Modifiers;
            e.Handled = true;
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

    private void ClipList_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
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
                    if (item.Kind == ClipKind.File && (File.Exists(item.Text) || Directory.Exists(item.Text)))
                    {
                        filePaths.Add(item.Text);
                    }
                    else if (item.Kind == ClipKind.Image)
                    {
                        var cacheDir = Path.Combine(Path.GetTempPath(), "DittoFlow", "DragCache");
                        Directory.CreateDirectory(cacheDir);
                        var tempFile = Path.Combine(cacheDir, $"drag_{item.Id}.png");
                        if (!File.Exists(tempFile))
                        {
                            var imgData = _repository.GetImageData(item.Id);
                            if (imgData is not null)
                            {
                                var pngBytes = imgData.Format == "CF_DIB" ? ImageCodec.CreatePngFromDib(imgData.Data) : imgData.Data;
                                if (pngBytes.Length > 0)
                                {
                                    File.WriteAllBytes(tempFile, pngBytes);
                                }
                            }
                        }
                        if (File.Exists(tempFile)) filePaths.Add(tempFile);
                    }

                    if (!string.IsNullOrEmpty(item.Text))
                    {
                        texts.Add(item.Text);
                    }
                }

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

    private async void PreviewSelectedMenu_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not null) await ShowPreviewAnimated(SelectedItem);
    }

    private async void MergeSelectedMenu_Click(object sender, RoutedEventArgs e) => await BatchMergeSelectedAsync();

    private async Task BatchMergeSelectedAsync()
    {
        var selectedItems = ClipList.SelectedItems.Cast<ClipItem>().ToList();
        if (selectedItems.Count == 0) return;
        if (selectedItems.Count == 1)
        {
            await CopySelectedAsync();
            return;
        }
        var merged = TextTransforms.MergeTexts(selectedItems.Select(x => x.Text));
        await _writer.CopyTextAsync(merged);
        ShowToast($"✨ 已合并复制 {selectedItems.Count} 条记录");
    }

    private async Task CopySelectedAsync()
    {
        var selected = SelectedItem;
        if (selected is null) return;
        await _writer.CopyClipAsync(selected.Id);
        ShowToast("已复制到剪贴板");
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
        };
        PreviewPanel.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        PreviewSheetTranslate.BeginAnimation(TranslateTransform.YProperty, slideDown);
    }

    private async Task ShowPreviewAnimated(ClipItem item)
    {
        _currentPreviewItem = item;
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

            var imgData = await _repository.GetImageDataAsync(item.Id);
            if (imgData is not null)
            {
                var bmp = ImageCodec.DecodeBitmap(imgData.Data, imgData.Format == "CF_DIB");
                LargeImagePreview.Source = bmp;
                var (w, h) = ImageCodec.GetImageDimensions(imgData.Data, imgData.Format == "CF_DIB");
                var sizeStr = ImageCodec.FormatFileSize(imgData.Data.Length);
                ImageDetailInfo.Text = $"{w} × {h} · {sizeStr}";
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

            item.IsMasked = false;
            PreviewTextBox.Text = item.Text;

            if (TextTransforms.IsJson(item.Text))
            {
                JsonBanner.Visibility = Visibility.Visible;
            }
            else
            {
                JsonBanner.Visibility = Visibility.Collapsed;
            }

            WordChipsPanel.Children.Clear();
            var tokens = SmartTokenizer.Tokenize(item.Text);
            if (tokens.Count > 0)
            {
                TokenizerContainer.Visibility = Visibility.Visible;
                foreach (var token in tokens)
                {
                    var chipBtn = new Button
                    {
                        Style = FindResource("WordChipButton") as Style,
                        Content = token,
                        Margin = new Thickness(2, 2, 2, 2),
                        Tag = token,
                        ToolTip = $"点击复制词块: {token}"
                    };
                    chipBtn.Click += WordChip_Click;
                    WordChipsPanel.Children.Add(chipBtn);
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

    private async void WordChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string token })
        {
            await _writer.CopyTextAsync(token);
            ShowToast($"已复制词块: {token}");
        }
    }

    private async void FormatJsonButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPreviewItem is not null)
        {
            var formatted = TextTransforms.FormatJson(_currentPreviewItem.Text);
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
            await _writer.CopyClipAsync(_currentPreviewItem.Id);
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

    private void ShowToast(string message, string icon = "\uE73E")
    {
        ToastText.Text = message;
        ToastIcon.Text = icon;
        ToastBorder.Visibility = Visibility.Visible;
        ToastBorder.Opacity = 1.0;

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            var fade = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.0, new Duration(TimeSpan.FromMilliseconds(200)));
            fade.Completed += (_, _) =>
            {
                ToastBorder.Visibility = Visibility.Collapsed;
                ToastBorder.Opacity = 1.0;
            };
            ToastBorder.BeginAnimation(UIElement.OpacityProperty, fade);
        };
        _toastTimer.Start();
    }

    private async void DeleteSelectedMenu_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private async Task DeleteSelectedAsync()
    {
        var selected = SelectedItem;
        if (selected is null) return;
        var index = Items.IndexOf(selected);
        await _repository.DeleteAsync(selected.Id);
        Items.Remove(selected);
        _totalCount = Math.Max(0, _totalCount - 1);
        RenumberItems();
        SelectedItem = Items.Count == 0 ? null : Items[Math.Clamp(index, 0, Items.Count - 1)];
        UpdateResultState();
    }
    private async void ClipList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(ClipList, source) is not ListViewItem { DataContext: ClipItem item }) return;
        SelectedItem = item;
        await PasteSelectedAsync();
    }
    private void ClipList_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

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
                var image = await _repository.GetImageDataAsync(item.Id);
                if (image is not null)
                {
                    var thumb = ImageCodec.DecodeThumbnail(image.Data, image.Format == "CF_DIB", width: 64);
                    if (thumb is not null)
                    {
                        item.Thumbnail = thumb;
                    }
                }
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
        var image = await _repository.GetImageDataAsync(item.Id);
        if (image is not null) item.Thumbnail = ImageCodec.DecodeThumbnail(image.Data, image.Format == "CF_DIB", width: 64);
    }

    private async void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (PreviewPanel.Visibility == Visibility.Visible) { ClosePreviewAnimated(); }
            else if (SettingsPanel.Visibility == Visibility.Visible) { CloseSettingsAnimated(); }
            else HidePanel();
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
            if (e.Key == Key.Enter && CommandList.SelectedItem is CommandItem command) { await RunCommandAsync(command); e.Handled = true; return; }
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Space) { ToggleRecording(); e.Handled = true; return; }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter)
        {
            await EnsureCurrentResultsAsync(); await PastePlainTextAsync(); e.Handled = true; return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.P)
        {
            await EnsureCurrentResultsAsync(); if (SelectedItem is not null) await ToggleFavoriteAsync(SelectedItem); e.Handled = true; return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.T)
        {
            await EnsureCurrentResultsAsync(); if (SelectedItem is not null) await TogglePinItemAsync(SelectedItem); e.Handled = true; return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.C)
        {
            await EnsureCurrentResultsAsync();
            if (ClipList.SelectedItems.Count > 1) await BatchMergeSelectedAsync();
            else if (SelectedItem is not null) await CopySelectedAsync();
            e.Handled = true; return;
        }
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (e.Key == Key.C) { await EnsureCurrentResultsAsync(); CopyAsFileMenu_Click(this, null!); e.Handled = true; return; }
            if (e.Key == Key.F) { await EnsureCurrentResultsAsync(); await PasteTransformedAsync(TextTransforms.CleanWhitespace); e.Handled = true; return; }
            if (e.Key == Key.M)
            {
                await EnsureCurrentResultsAsync();
                if (ClipList.SelectedItems.Count > 1) await BatchMergeSelectedAsync();
                else await PasteTransformedAsync(TextTransforms.MergeWhitespace);
                e.Handled = true; return;
            }
            if (e.Key == Key.U) { await EnsureCurrentResultsAsync(); await PasteTransformedAsync(TextTransforms.ToggleCase); e.Handled = true; return; }
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Delete && string.IsNullOrEmpty(SearchBox.Text)) { await DeleteSelectedAsync(); e.Handled = true; return; }
        if (e.Key == Key.Space && string.IsNullOrEmpty(SearchBox.Text) && SelectedItem is not null)
        {
            await EnsureCurrentResultsAsync();
            if (SelectedItem is not null) await ShowPreviewAnimated(SelectedItem);
            e.Handled = true; return;
        }
        if (e.Key == Key.Enter) { await EnsureCurrentResultsAsync(); await PasteSelectedAsync(); e.Handled = true; return; }
        if (e.Key is Key.Down or Key.Up)
        {
            await EnsureCurrentResultsAsync();
            ClipList.SelectedIndex = e.Key == Key.Down ? Math.Min(ClipList.SelectedIndex + 1, Items.Count - 1) : Math.Max(ClipList.SelectedIndex - 1, 0);
            if (ClipList.SelectedItem is not null) ClipList.ScrollIntoView(ClipList.SelectedItem);
            e.Handled = true; return;
        }
        var keyNum = e.Key switch { >= Key.D1 and <= Key.D9 => e.Key - Key.D1 + 1, >= Key.NumPad1 and <= Key.NumPad9 => e.Key - Key.NumPad1 + 1, _ => -1 };
        if (keyNum >= 1 && keyNum <= 9 && string.IsNullOrEmpty(SearchBox.Text))
        {
            await EnsureCurrentResultsAsync();
            var targetItem = Items.FirstOrDefault(it => it.ViewportQuickKey == keyNum);
            if (targetItem is not null)
            {
                SelectedItem = targetItem;
                await PasteSelectedAsync();
            }
            else
            {
                var fallbackIndex = keyNum - 1;
                if (fallbackIndex < Items.Count) { SelectedItem = Items[fallbackIndex]; await PasteSelectedAsync(); }
            }
            e.Handled = true;
        }
    }

    private async Task RunCommandAsync(CommandItem command)
    {
        switch (command.Key)
        {
            case "recording": ToggleRecording(); ClearCommandMode(); break;
            case "refresh": ClearCommandMode(); await LoadFirstPageAsync(true); break;
            default:
                _filter = command.Key;
                SectionTitle = FilterTitle(command.Key);
                SelectFilterChip(command.Key);
                ClearCommandMode();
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
        ShowSettingsAnimated(custom: false);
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
        SelectSettingsPage(string.Equals(page, "custom", StringComparison.Ordinal), animate: true);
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
        var elapsed = (DateTimeOffset.UtcNow - _lastShownAt).TotalMilliseconds;
        App.LogDebug($"Window_Deactivated called, elapsed={elapsed:F0}ms");
        if (elapsed < 450) return;
        if (!_keepVisibleForQa && !Environment.GetCommandLineArgs().Contains("--qa", StringComparer.OrdinalIgnoreCase) && SettingsPanel.Visibility != Visibility.Visible)
            Dispatcher.BeginInvoke(HidePanel, DispatcherPriority.Background);
    }
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExiting) { e.Cancel = true; HidePanel(); return; }
        if (_runtimeInitialized)
        {
            _foregroundTracker?.Stop();
            NativeMethods.UnregisterHotKey(_windowHandle, HotkeyId); NativeMethods.RemoveClipboardFormatListener(_windowHandle); _windowSource?.RemoveHook(WindowMessageHook);
        }
        _notifyIcon?.Dispose();
    }
    private void HidePanel()
    {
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
        CommandPanel.Visibility = Visibility.Collapsed;
        RootGlass.BeginAnimation(UIElement.OpacityProperty, null);
        WindowTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RootGlass.Opacity = 1.0;
        WindowTranslate.Y = 0;
        WindowScale.ScaleX = 1.0;
        WindowScale.ScaleY = 1.0;
        Topmost = false;
        Hide();
        _ = Dispatcher.BeginInvoke(new Action(TrimWorkingSet), DispatcherPriority.ApplicationIdle);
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
        _themeAutoCheckTimer.Start();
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
            // Dark Midnight Slate palette (Linear / Raycast)
            SetResourceColor("WindowBrush", "#0F172A");
            SetResourceColor("SurfaceBrush", "#1E293B");
            SetResourceColor("SurfaceRaisedBrush", "#334155");
            SetResourceColor("BorderBrush", "#334155");
            SetResourceColor("GlassChromeBrush", "#0F172A");
            SetResourceColor("GlassControlBrush", "#1E293B");
            SetResourceColor("GlassControlHoverBrush", "#334155");
            SetResourceColor("GlassControlActiveBrush", "#475569");
            SetResourceColor("GlassLineBrush", "#334155");
            SetResourceColor("GlassLineSubtleBrush", "#1E293B");
            SetResourceColor("GlassLineDarkBrush", "#475569");
            SetResourceColor("ContentBrush", "#0F172A");
            SetResourceColor("CardBackgroundBrush", "#141D2D");
            SetResourceColor("CardBorderBrush", "#2A374A");
            SetResourceColor("CardHoverBrush", "#1E293B");
            SetResourceColor("SubtleSeparatorBrush", "#2A374A");
            SetResourceColor("TextPrimaryBrush", "#F8FAFC");
            SetResourceColor("TextSecondaryBrush", "#94A3B8");
            SetResourceColor("TextTertiaryBrush", "#64748B");
            SetResourceColor("TextPlaceholderBrush", "#64748B");
            SetResourceColor("ItemHoverBrush", "#1A2436");
            SetResourceColor("ItemSelectedBrush", "#1E3A5F");
            SetResourceColor("ItemIndicatorBrush", accentHex);
            SetResourceColor("ControlInactiveTrackBrush", "#334155");
            RootGlass.Background = new SolidColorBrush((MediaColor)MediaColorConverter.ConvertFromString("#0F172A"));
        }
        else
        {
            // Light Minimalist palette (Pure Clean White)
            SetResourceColor("WindowBrush", "#FFFFFF");
            SetResourceColor("SurfaceBrush", "#F8FAFC");
            SetResourceColor("SurfaceRaisedBrush", "#FFFFFF");
            SetResourceColor("BorderBrush", "#E2E8F0");
            SetResourceColor("GlassChromeBrush", "#FFFFFF");
            SetResourceColor("GlassControlBrush", "#F8FAFC");
            SetResourceColor("GlassControlHoverBrush", "#F1F5F9");
            SetResourceColor("GlassControlActiveBrush", "#E2E8F0");
            SetResourceColor("GlassLineBrush", "#E2E8F0");
            SetResourceColor("GlassLineSubtleBrush", "#F1F5F9");
            SetResourceColor("GlassLineDarkBrush", "#CBD5E1");
            SetResourceColor("ContentBrush", "#FFFFFF");
            SetResourceColor("CardBackgroundBrush", "#FFFFFF");
            SetResourceColor("CardBorderBrush", "#E2E8F0");
            SetResourceColor("CardHoverBrush", "#F8FAFC");
            SetResourceColor("SubtleSeparatorBrush", "#F1F5F9");
            SetResourceColor("TextPrimaryBrush", "#0F172A");
            SetResourceColor("TextSecondaryBrush", "#475569");
            SetResourceColor("TextTertiaryBrush", "#94A3B8");
            SetResourceColor("TextPlaceholderBrush", "#94A3B8");
            SetResourceColor("ItemHoverBrush", "#F8FAFC");
            SetResourceColor("ItemSelectedBrush", "#EFF6FF");
            SetResourceColor("ItemIndicatorBrush", accentHex);
            SetResourceColor("ControlInactiveTrackBrush", "#E2E8F0");
            RootGlass.Background = new SolidColorBrush((MediaColor)MediaColorConverter.ConvertFromString("#FFFFFF"));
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

    internal static byte ResolveGlassAlpha(string strength) => strength switch
    {
        "clear" => 0x48,
        "readable" => 0x98,
        _ => 0x6C
    };

    internal static double ResolveRowHeight(string density) => density switch
    {
        "compact" => 40,
        "comfortable" => 50,
        _ => 44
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
        }
        finally { _suppressSettingsChange = false; }
    }

    private void ShowSettingsAnimated(bool custom = false)
    {
        SynchronizeSettingsControls();
        SelectSettingsPage(custom, animate: false);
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

    private void SelectSettingsPage(bool custom, bool animate = true)
    {
        var targetContent = custom ? CustomSettingsContent : GeneralSettingsContent;
        var hideContent = custom ? GeneralSettingsContent : CustomSettingsContent;
        var targetActions = custom ? CustomSettingsActions : GeneralSettingsActions;
        var hideActions = custom ? GeneralSettingsActions : CustomSettingsActions;
        var targetTranslate = custom ? CustomContentTranslate : GeneralContentTranslate;

        hideContent.Visibility = Visibility.Collapsed;
        hideActions.Visibility = Visibility.Collapsed;
        targetContent.Visibility = Visibility.Visible;
        targetActions.Visibility = Visibility.Visible;

        if (animate && IsLoaded && IsVisible)
        {
            var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(160)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            var slide = new System.Windows.Media.Animation.DoubleAnimation(custom ? 8.0 : -8.0, 0.0, new Duration(TimeSpan.FromMilliseconds(160)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            targetContent.BeginAnimation(UIElement.OpacityProperty, fadeIn);
            targetTranslate.BeginAnimation(TranslateTransform.XProperty, slide);
        }
        else
        {
            targetContent.BeginAnimation(UIElement.OpacityProperty, null);
            targetTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            targetContent.Opacity = 1.0;
            targetTranslate.X = 0;
        }

        _suppressSettingsChange = true;
        try
        {
            GeneralSettingsTab.IsChecked = !custom;
            CustomSettingsTab.IsChecked = custom;
        }
        finally { _suppressSettingsChange = false; }
    }

    private void SaveExcludedApps()
    {
        if (!_settingsControlsReady) return;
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
        int firstVisibleIndex = 0;
        if (_clipScrollViewer is not null)
        {
            double rowH = _rowHeight > 0 ? _rowHeight + 2 : 46.0;
            firstVisibleIndex = Math.Max(0, (int)Math.Floor((_clipScrollViewer.VerticalOffset + 2) / rowH));
        }

        int pageIndex = firstVisibleIndex / 9;
        int pageStart = pageIndex * 9;

        for (int i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            int keyNum = (i >= pageStart && i < pageStart + 9) ? (i - pageStart + 1) : 0;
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
        UpdateViewportQuickKeys();
        ClipList.Items.Refresh();
    }
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public static class ScrollAnimationHelper
{
    public static readonly DependencyProperty VerticalOffsetProperty =
        DependencyProperty.RegisterAttached(
            "VerticalOffset",
            typeof(double),
            typeof(ScrollAnimationHelper),
            new FrameworkPropertyMetadata(0.0, OnVerticalOffsetChanged));

    public static double GetVerticalOffset(DependencyObject target) =>
        (double)target.GetValue(VerticalOffsetProperty);

    public static void SetVerticalOffset(DependencyObject target, double value) =>
        target.SetValue(VerticalOffsetProperty, value);

    private static void OnVerticalOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer sv)
        {
            sv.ScrollToVerticalOffset((double)e.NewValue);
        }
    }
}
