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
    private double _rowHeight = 58;
    private ClipItem? _selectedItem;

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
            new("只看收藏", "is:favorite", "\uE718", "favorite"),
            new("暂停 / 恢复记录", "Ctrl+Space", "\uE83D", "recording"),
            new("刷新列表", "重新读取本地历史", "\uE72C", "refresh")
        ];
        InitializeComponent();
        DataContext = this;
        ApplyAppearanceSettings();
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
        PositionBottomCenter();
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        Activate();
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
        if (ShouldRefreshOnOpen(Items.Count, _hasDeferredNewest, _loadedSearch, CurrentQuery(), _loadedFilter, _filter))
        {
            await LoadFirstPageAsync(true);
        }
    }

    internal static bool ShouldRefreshOnOpen(int itemCount, bool hasDeferredNewest, string? loadedSearch, string currentSearch, string? loadedFilter, string currentFilter) =>
        itemCount == 0 || hasDeferredNewest
        || !string.Equals(loadedSearch, currentSearch, StringComparison.Ordinal)
        || !string.Equals(loadedFilter, currentFilter, StringComparison.Ordinal);

    public void SetQaSearch(string value)
    {
        SearchText = value;
        SearchBox.Text = value;
        SearchBox.CaretIndex = value.Length;
    }

    public async Task RenderPreviewAsync(string outputPath, bool showSettings, bool showCustomSettings = false)
    {
        await LoadFirstPageAsync(false);
        SettingsPanel.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        if (showSettings)
        {
            SynchronizeSettingsControls();
            SelectSettingsPage(showCustomSettings);
        }
        UpdateLayout();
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
            _ = Dispatcher.BeginInvoke(
                new Action(() => _ = LoadVisibleThumbnailsAsync()),
                DispatcherPriority.Background);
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
            _ = Dispatcher.BeginInvoke(
                new Action(() => _ = LoadVisibleThumbnailsAsync()),
                DispatcherPriority.Background);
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
        if (message == NativeMethods.WmHotkey && wParam.ToInt32() == HotkeyId) { ShowPanel(); handled = true; }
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
            var id = await _repository.AddSnapshotAsync(snapshot, _settings.HistoryLimit);
            if (id is null) return;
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
            var item = await _repository.GetClipAsync(id.Value);
            if (item is null) return;
            if (Items.Any(existing => existing.Id == item.Id)) return;
            var currentRevision = _historyRevision;
            _hasDeferredNewest = false;
            Items.Insert(0, item);
            RenumberItems();
            _totalCount++;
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
        CommandPanel.Visibility = commandMode ? Visibility.Visible : Visibility.Collapsed;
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
        await LoadFirstPageAsync(false);
    }

    private async void PasteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ClipItem item }) SelectedItem = item;
        await PasteSelectedAsync();
    }
    private async void PasteSelectedMenu_Click(object sender, RoutedEventArgs e) => await PasteSelectedAsync();
    private async void PastePlainTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ClipItem item }) SelectedItem = item;
        await PastePlainTextAsync();
    }
    private async void PastePlainTextMenu_Click(object sender, RoutedEventArgs e) => await PastePlainTextAsync();
    private async void CleanFormatButton_Click(object sender, RoutedEventArgs e) => await PasteTransformedAsync(TextTransforms.CleanWhitespace);
    private async void MergeWhitespaceButton_Click(object sender, RoutedEventArgs e) => await PasteTransformedAsync(TextTransforms.MergeWhitespace);
    private async void ToggleCaseButton_Click(object sender, RoutedEventArgs e) => await PasteTransformedAsync(TextTransforms.ToggleCase);

    private async Task PasteSelectedAsync()
    {
        var selected = SelectedItem;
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
        if (sender is not Button { ContextMenu: { } menu } button) return;
        var transformable = SelectedItem?.IsTransformable == true;
        foreach (var item in menu.Items.OfType<MenuItem>().Where(item => Equals(item.Tag, "Transform")))
            item.IsEnabled = transformable;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void FavoriteSelectedMenu_Click(object sender, RoutedEventArgs e) { if (SelectedItem is not null) await ToggleFavoriteAsync(SelectedItem); }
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

    private async void ClipList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _clipScrollViewer ??= e.OriginalSource as ScrollViewer;
        if (e.VerticalOffset <= 1 && _hasDeferredNewest && !_isLoading) await LoadFirstPageAsync(true);
        else if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 100) await LoadNextPageAsync();
        await LoadVisibleThumbnailsAsync();
    }

    private async Task LoadVisibleThumbnailsAsync()
    {
        if (!IsVisible) return;
        foreach (var item in Items.Where(item => item.Kind == ClipKind.Image && item.Thumbnail is null).Take(20))
        {
            if (ClipList.ItemContainerGenerator.ContainerFromItem(item) is not ListViewItem { IsVisible: true }) continue;
            await LoadThumbnailAsync(item);
        }
    }

    private async Task LoadThumbnailAsync(ClipItem item)
    {
        var image = await _repository.GetImageDataAsync(item.Id);
        if (image is not null) item.Thumbnail = ImageCodec.DecodeThumbnail(image.Data, image.Format == "CF_DIB");
    }

    private async void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (SettingsPanel.Visibility == Visibility.Visible) { SaveExcludedApps(); SettingsPanel.Visibility = Visibility.Collapsed; } else HidePanel();
            e.Handled = true; return;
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
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (e.Key == Key.F) { await EnsureCurrentResultsAsync(); await PasteTransformedAsync(TextTransforms.CleanWhitespace); e.Handled = true; return; }
            if (e.Key == Key.M) { await EnsureCurrentResultsAsync(); await PasteTransformedAsync(TextTransforms.MergeWhitespace); e.Handled = true; return; }
            if (e.Key == Key.U) { await EnsureCurrentResultsAsync(); await PasteTransformedAsync(TextTransforms.ToggleCase); e.Handled = true; return; }
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Delete && string.IsNullOrEmpty(SearchBox.Text)) { await DeleteSelectedAsync(); e.Handled = true; return; }
        if (e.Key == Key.Enter) { await EnsureCurrentResultsAsync(); await PasteSelectedAsync(); e.Handled = true; return; }
        if (e.Key is Key.Down or Key.Up)
        {
            await EnsureCurrentResultsAsync();
            ClipList.SelectedIndex = e.Key == Key.Down ? Math.Min(ClipList.SelectedIndex + 1, Items.Count - 1) : Math.Max(ClipList.SelectedIndex - 1, 0);
            if (ClipList.SelectedItem is not null) ClipList.ScrollIntoView(ClipList.SelectedItem);
            e.Handled = true; return;
        }
        var index = e.Key switch { >= Key.D1 and <= Key.D9 => e.Key - Key.D1, >= Key.NumPad1 and <= Key.NumPad9 => e.Key - Key.NumPad1, _ => -1 };
        if (index >= 0 && string.IsNullOrEmpty(SearchBox.Text))
        {
            await EnsureCurrentResultsAsync();
            if (index < Items.Count) { SelectedItem = Items[index]; await PasteSelectedAsync(); }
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
            SaveExcludedApps();
            SettingsPanel.Visibility = Visibility.Collapsed;
            return;
        }
        SynchronizeSettingsControls();
        SelectSettingsPage(custom: false);
        SettingsPanel.Visibility = Visibility.Visible;
    }
    private void CloseSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        SaveExcludedApps();
        SettingsPanel.Visibility = Visibility.Collapsed;
    }
    private async void RefreshHistoryButton_Click(object sender, RoutedEventArgs e) { await LoadFirstPageAsync(true); SettingsPanel.Visibility = Visibility.Collapsed; }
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
        SettingsPanel.Visibility = Visibility.Collapsed;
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
        SelectSettingsPage(string.Equals(page, "custom", StringComparison.Ordinal));
    }
    private void AccentTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsChange || sender is not ComboBox { IsLoaded: true, SelectedItem: ComboBoxItem item }) return;
        _settings.AccentTheme = Convert.ToString(item.Tag) ?? "blue";
        ApplyAppearanceSettings();
    }
    private void GlassStrength_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsChange || sender is not ComboBox { IsLoaded: true, SelectedItem: ComboBoxItem item }) return;
        _settings.GlassStrength = Convert.ToString(item.Tag) ?? "balanced";
        ApplyAppearanceSettings();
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
        _settings.GlassStrength = "balanced";
        _settings.ListDensity = "standard";
        _settings.ExcludedApps = string.Empty;
        ExcludedAppsBox.Text = string.Empty;
        ApplyAppearanceSettings();
        _ = TryRegisterHotkey("ctrl_b", persist: true);
        SynchronizeSettingsControls();
    }
    private void DoneSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        SaveExcludedApps();
        SettingsPanel.Visibility = Visibility.Collapsed;
    }
    private void ExitButton_Click(object sender, RoutedEventArgs e) => ExitApplication();
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (e.LeftButton == MouseButtonState.Pressed && e.OriginalSource is not TextBox) DragMove(); }
    private void Window_Deactivated(object? sender, EventArgs e)
    {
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
        SaveExcludedApps();
        _searchCancellation?.Cancel(); _searchCancellation = null; _suppressSearchRefresh = true; SearchText = string.Empty; SearchBox.Clear(); _suppressSearchRefresh = false;
        SettingsPanel.Visibility = Visibility.Collapsed; CommandPanel.Visibility = Visibility.Collapsed; Hide();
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
            _activeHotkeyId = option.Id;
            HotkeyLabel = option.Label;
            HotkeyStatusText = "从当前应用打开面板";
            if (persist) _settings.Hotkey = option.Id;
            return true;
        }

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

    private void ApplyAppearanceSettings()
    {
        var accent = _settings.AccentTheme switch
        {
            "mint" => (MediaColor)MediaColorConverter.ConvertFromString("#00BFA8"),
            "purple" => (MediaColor)MediaColorConverter.ConvertFromString("#7657FF"),
            "orange" => (MediaColor)MediaColorConverter.ConvertFromString("#FF8D28"),
            _ => (MediaColor)MediaColorConverter.ConvertFromString("#0088FF")
        };
        System.Windows.Application.Current.Resources["AccentBrush"] = new SolidColorBrush(accent);
        var glassAlpha = ResolveGlassAlpha(_settings.GlassStrength);
        RootGlass.Background = new SolidColorBrush(MediaColor.FromArgb(glassAlpha, 0xF8, 0xF9, 0xFC));
        RowHeight = ResolveRowHeight(_settings.ListDensity);
        OnPropertyChanged(nameof(RecordingColor));
    }

    internal static byte ResolveGlassAlpha(string strength) => strength switch
    {
        "clear" => 0x48,
        "readable" => 0x98,
        _ => 0x6C
    };

    internal static double ResolveRowHeight(string density) => density switch
    {
        "compact" => 50,
        "comfortable" => 66,
        _ => 58
    };

    internal static string? ResolveHotkeyLabel(string id) => HotkeyOptions.TryGetValue(id, out var option) ? option.Label : null;

    private void SynchronizeSettingsControls()
    {
        _suppressSettingsChange = true;
        try
        {
            SelectComboItem(AccentThemeBox, _settings.AccentTheme);
            SelectComboItem(GlassStrengthBox, _settings.GlassStrength);
            SelectComboItem(ListDensityBox, _settings.ListDensity);
            SelectComboItem(HotkeyBox, _activeHotkeyId ?? _settings.Hotkey);
            ExcludedAppsBox.Text = _settings.ExcludedApps;
        }
        finally { _suppressSettingsChange = false; }
    }

    private void SelectSettingsPage(bool custom)
    {
        GeneralSettingsContent.Visibility = custom ? Visibility.Collapsed : Visibility.Visible;
        CustomSettingsContent.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        GeneralSettingsActions.Visibility = custom ? Visibility.Collapsed : Visibility.Visible;
        CustomSettingsActions.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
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
    private void RenumberItems() { for (var index = 0; index < Items.Count; index++) Items[index].RowNumber = index + 1; ClipList.Items.Refresh(); }
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
