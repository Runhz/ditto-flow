using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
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
using Control = System.Windows.Controls.Control;
using ListViewItem = System.Windows.Controls.ListViewItem;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBox = System.Windows.Controls.TextBox;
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
    private readonly PasteQueueManager _pasteQueue;
    private readonly SemaphoreSlim _clipboardUpdateGate = new(1, 1);
    private readonly HashSet<long> _loadingThumbnails = [];
    private readonly List<Border> _selectedTokenChips = [];
    private readonly List<Border> _brushBaseSelection = [];
    private readonly List<(Border Chip, Rect Bounds)> _cachedTokenChipRects = [];

    private HwndSource? _windowSource;
    private Forms.NotifyIcon? _notifyIcon;
    private System.Drawing.Icon? _trayIconHandle;
    private CancellationTokenSource? _searchCancellation;
    private ScrollViewer? _clipScrollViewer;
    private IntPtr _foregroundHook;
    private NativeMethods.WinEventProc? _foregroundHookProc; // 持有引用，防止回调委托被 GC 回收
    private OcrService? _ocr;
    private IntPtr _windowHandle;
    private IntPtr _previousForeground;
    private PasteQueueHud? _pasteHud;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _themeAutoCheckTimer;
    private DispatcherTimer? _thumbnailDebounceTimer;
    private DispatcherTimer? _idleMemoryTimer;
    private TaskCompletionSource<bool>? _confirmCompletion;

    private bool _runtimeInitialized;
    private bool _isExiting;
    private bool _isPinnedOnTop;
    private bool _isDarkModeApplied;
    private bool _isReclaimingIdleMemory;
    private bool _suppressSearchRefresh;
    private bool _suppressFilterChange;
    private bool _suppressSettingsChange;
    private bool _settingsControlsReady;
    private bool _isLoading;
    private bool _hasDeferredNewest;
    private bool _pendingRowEntrance;
    private bool _isDeleting;
    private bool _isScrollTickerRunning;
    private bool _quickKeysDirty = true;
    private bool _tokenChipRectsDirty = true;
    private bool _isBrushingTokens;
    private bool _hasBrushMoved;
    private bool _brushAdditive;
    private bool _isDragging;
    private bool _dragPendingOnSelectedItem;

    private int _loadRequestVersion;
    private int _historyRevision;
    private int _totalCount;
    private int _windowAnimToken;
    private int _settingsOverlayToken;
    private int _previewOverlayToken;
    private int _snippetOverlayToken;
    private int _confirmOverlayToken;
    private int _previewLoadVersion;
    private int _toastVersion;
    private int _clipboardUpdateInFlight;
    private int _lastQuickKeyPageStart = -1;
    private int _lastQuickKeyTotalCount = -1;
    private long _lastScrollTickTimestamp;
    private double _targetScrollOffset = -1;
    private double _rowHeight = 56;
    private long? _editingSnippetId;
    private int _lastFilterIndex;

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
    private string? _detectedQrText;
    private ClipItem? _selectedItem;
    private ClipItem? _currentPreviewItem;
    private Func<string>? _currentQuickFormatAction;
    private DateTimeOffset _lastShownAt = DateTimeOffset.MinValue;
    private (string Source, string ProcessName)? _pendingClipboardUpdate;
    private System.Windows.Point _brushStartPoint;
    private Border? _brushStartChip;
    private System.Windows.Point _dragStartPoint;
    private ListViewItem? _dragPendingItem;
    private ModifierKeys _dragPendingModifier;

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
            ShowToast($"连粘流水线: ({cur}/{total}) 已就绪", "IconQueueGeometry", "AccentBrush");
        };
        _pasteQueue.Completed += total =>
        {
            EnsurePasteHud().ShowCompleted(total);
            ShowToast($"连粘流水线已全部完成 (共 {total} 项)", "IconCheckGeometry", "SuccessBrush");
        };
        _pasteQueue.Cancelled += () =>
        {
            EnsurePasteHud().ShowCancelled();
            ShowToast("连粘流水线已取消", "IconInfoGeometry", "AmberBrush");
        };

        Commands =
        [
            new("显示全部", "清除筛选", "IconTerminalGeometry", "all"),
            new("只看文本", "type:text", "IconTextGeometry", "text"),
            new("只看图片", "type:image", "IconImageGeometry", "image"),
            new("只看文件", "type:file", "IconFileGeometry", "file"),
            new("只看常用", "is:pinned", "IconPinGeometry", "pinned"),
            new("只看收藏", "is:favorite", "IconStarGeometry", "favorite"),
            new("片段模板", "{日期} {剪贴板} 变量", "IconSparkleGeometry", "snippet"),
            new("新建片段", "保存常用模板", "IconSparkleGeometry", "new-snippet"),
            new("暂停 / 恢复记录", "Ctrl+Space", "IconTerminalGeometry", "recording"),
            new("刷新列表", "重新读取本地历史", "IconRefreshGeometry", "refresh")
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

    public System.Windows.Media.Geometry? ThemeGeometry => _settings.ThemeMode switch
    {
        "light" => System.Windows.Application.Current?.Resources["IconSunGeometry"] as System.Windows.Media.Geometry,
        "dark" => System.Windows.Application.Current?.Resources["IconMoonGeometry"] as System.Windows.Media.Geometry,
        _ => System.Windows.Application.Current?.Resources["IconAutoThemeGeometry"] as System.Windows.Media.Geometry
             ?? System.Windows.Application.Current?.Resources["IconGlobeGeometry"] as System.Windows.Media.Geometry
    };

    public string RecordingText => _monitor.IsPaused ? "已暂停记录" : "暂停记录";

    public System.Windows.Media.Brush RecordingColor => _monitor.IsPaused
        ? System.Windows.Application.Current.Resources["DangerBrush"] as System.Windows.Media.Brush
          ?? new SolidColorBrush((MediaColor)MediaColorConverter.ConvertFromString("#C94A3F"))
        : System.Windows.Application.Current.Resources["AccentBrush"] as System.Windows.Media.Brush
          ?? new SolidColorBrush((MediaColor)MediaColorConverter.ConvertFromString("#D97757"));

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
                : "Ditto Flow 3.0.0 · 本机离线";
        }
    }

    private static bool IsQaMode() =>
        Environment.GetCommandLineArgs().Contains("--qa", StringComparer.OrdinalIgnoreCase);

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
        if (Environment.GetCommandLineArgs().Contains("--background", StringComparer.OrdinalIgnoreCase) && !_keepVisibleForQa)
        {
            ScheduleIdleMemoryReclaim(12);
        }
    }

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
        _ = Task.Run(async () =>
        {
            try
            {
                await _repository.TrimAsync(_settings.HistoryLimit);
                var filled = await _repository.BackfillPinyinAsync();
                if (filled > 0) App.LogDebug($"Pinyin backfilled for {filled} clips");
            }
            catch (Exception exception) { App.LogDebug($"Background maintenance failed: {exception.Message}"); }
        });
        EnsureOcr()?.Schedule(TimeSpan.FromSeconds(20));
    }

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
        }
        return _ocr.IsAvailable ? _ocr : null;
    }

    private void PrimeRootForOpen()
    {
        RootGlass.BeginAnimation(UIElement.OpacityProperty, null);
        WindowTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RootGlass.Opacity = 0.0;
        WindowTranslate.Y = 34.0;
        WindowScale.ScaleX = 0.84;
        WindowScale.ScaleY = 0.76;
    }

    private void CloseAllOverlaysImmediate()
    {
        _settingsOverlayToken++;
        _previewOverlayToken++;
        _snippetOverlayToken++;
        _confirmOverlayToken++;

        SettingsPanel.BeginAnimation(UIElement.OpacityProperty, null);
        SettingsSheetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        SettingsSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        SettingsSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        SettingsPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Opacity = 1.0;
        SettingsSheetTranslate.Y = 0;
        SettingsSheetScale.ScaleX = 1.0;
        SettingsSheetScale.ScaleY = 1.0;

        PreviewPanel.BeginAnimation(UIElement.OpacityProperty, null);
        PreviewSheetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        PreviewSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PreviewSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PreviewPanel.Visibility = Visibility.Collapsed;
        PreviewPanel.Opacity = 1.0;
        PreviewSheetTranslate.Y = 0;
        PreviewSheetScale.ScaleX = 1.0;
        PreviewSheetScale.ScaleY = 1.0;
        LargeImagePreview.Source = null;
        PreviewTextBox.Clear();
        OcrTextBox.Clear();
        WordChipsPanel.Children.Clear();
        _selectedTokenChips.Clear();
        _brushBaseSelection.Clear();
        _cachedTokenChipRects.Clear();
        _tokenChipRectsDirty = true;
        QrCodeOverlay.Visibility = Visibility.Collapsed;
        QrCodeDetectedBanner.Visibility = Visibility.Collapsed;
        FormatActionBanner.Visibility = Visibility.Collapsed;
        JsonBanner.Visibility = Visibility.Collapsed;
        OcrTextPanel.Visibility = Visibility.Collapsed;
        GeneratedQrImage.Source = null;
        _detectedQrText = null;
        _currentQuickFormatAction = null;
        _currentPreviewItem = null;

        SnippetEditorPanel.BeginAnimation(UIElement.OpacityProperty, null);
        SnippetSheetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        SnippetSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        SnippetSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        SnippetEditorPanel.Visibility = Visibility.Collapsed;
        SnippetEditorPanel.Opacity = 1.0;
        SnippetSheetTranslate.Y = 0;
        SnippetSheetScale.ScaleX = 1.0;
        SnippetSheetScale.ScaleY = 1.0;

        ConfirmDialogPanel.BeginAnimation(UIElement.OpacityProperty, null);
        ConfirmDialogTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ConfirmDialogScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ConfirmDialogScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ConfirmDialogPanel.Visibility = Visibility.Collapsed;
        ConfirmDialogPanel.Opacity = 1.0;
        ConfirmDialogTranslate.Y = 0;
        ConfirmDialogScale.ScaleX = 1.0;
        ConfirmDialogScale.ScaleY = 1.0;
        _confirmCompletion?.TrySetResult(false);
        _confirmCompletion = null;

        CommandPanel.BeginAnimation(UIElement.OpacityProperty, null);
        CommandPanelTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        CommandPanel.Visibility = Visibility.Collapsed;
        CommandPanel.Opacity = 1.0;
        CommandPanelTranslate.Y = 0;
    }

    public async void ShowPanel(IntPtr requestedForeground = default)
    {
        var animToken = ++_windowAnimToken;
        CancelIdleMemoryReclaim();
        // 快捷键唤出时前台就是要粘贴的程序；从托盘图标/开始菜单唤出时前台是任务栏等外壳窗口，
        // 这时沿用前台事件记录的上一个真实程序，避免把内容“粘贴”到任务栏上
        var foreground = requestedForeground != IntPtr.Zero ? requestedForeground : NativeMethods.GetForegroundWindow();
        if (IsPasteTarget(foreground)) _previousForeground = foreground;
        _lastShownAt = DateTimeOffset.UtcNow;

        CloseAllOverlaysImmediate();

        _searchCancellation?.Cancel();
        _searchCancellation = null;
        _suppressSearchRefresh = true;
        SearchText = string.Empty;
        SearchBox.Clear();
        _suppressSearchRefresh = false;
        SearchPlaceholder.Visibility = Visibility.Visible;
        ClearSearchButton.Visibility = Visibility.Collapsed;

        CheckAutoTheme();
        _themeAutoCheckTimer?.Start();

        _pendingRowEntrance = false;
        // 在 Show() 之前准备好最新数据、滚回顶部与首条选中，杜绝打开时的二次闪跳
        if (_hasDeferredNewest || _isLoading || Items.Count == 0
            || !string.IsNullOrEmpty(_loadedSearch)
            || !string.Equals(_loadedFilter, _filter, StringComparison.Ordinal))
        {
            await LoadFirstPageAsync(preserveSelection: false);
            if (animToken != _windowAnimToken || _isExiting) return;
        }
        else
        {
            foreach (var item in Items) item.RefreshRelativeTime();
            AssignGroupHeaders();
        }

        ScrollToTopImmediate();
        ClipList.BeginAnimation(UIElement.OpacityProperty, null);
        ClipListTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        ClipList.Opacity = 1.0;
        ClipListTranslate.X = 0;
        ClipList.SelectedItems.Clear();
        SelectedItem = Items.FirstOrDefault();
        UpdateViewportQuickKeys(force: true);

        var qaMode = _keepVisibleForQa || IsQaMode();
        if (qaMode)
        {
            RootGlass.BeginAnimation(UIElement.OpacityProperty, null);
            WindowTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            RootGlass.Opacity = 1.0;
            WindowTranslate.Y = 0;
            WindowScale.ScaleX = 1.0;
            WindowScale.ScaleY = 1.0;
        }
        else
        {
            PrimeRootForOpen();
        }

        PositionBottomCenter();
        App.LogDebug($"ShowPanel: Left={Left}, Top={Top}, Width={ActualWidth}, Height={ActualHeight}, Topmost={Topmost}, IsVisible={IsVisible}");
        Topmost = true;
        WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        Activate();
        if (_windowHandle != IntPtr.Zero)
        {
            NativeMethods.SetForegroundWindow(_windowHandle);
        }

        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();

        if (!qaMode)
        {
            // 先让窗口在透明预备态完成唤醒与首帧调度，再于 Render 优先级从 t=0 完整播放 120Hz 果冻弹出动画
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (animToken != _windowAnimToken || _isExiting || !IsVisible) return;
                MotionEngine.JellyPopIn(
                    RootGlass,
                    WindowTranslate,
                    WindowScale,
                    fromY: 34,
                    fromScaleX: 0.84,
                    fromScaleY: 0.76,
                    stiffness: 380,
                    damping: 18,
                    initialScaleYVelocity: 2.0);
            }, DispatcherPriority.Render);
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (animToken != _windowAnimToken) return;
            ScrollToTopImmediate();
            MoveFilterIndicator(animate: false);
            UpdateViewportQuickKeys(force: true);
        }, DispatcherPriority.Loaded);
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
        UpdateLayout();
        MoveFilterIndicator(animate: false);
        UpdateViewportQuickKeys(force: true);

        if (switchFilter is not null)
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            var chip = FilterBar.Children.OfType<RadioButton>().FirstOrDefault(candidate => Equals(candidate.Tag, switchFilter));
            if (chip is not null) chip.IsChecked = true;
            await Task.Delay(320);
            ClipList.BeginAnimation(UIElement.OpacityProperty, null);
            ClipListTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ClipList.Opacity = 1.0;
            ClipListTranslate.X = 0;
            UpdateLayout();
            MoveFilterIndicator(animate: false);
        }

        SettingsPanel.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        if (showSettings)
        {
            SettingsPanel.BeginAnimation(UIElement.OpacityProperty, null);
            SettingsSheetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            SettingsSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            SettingsSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            SettingsPanel.Opacity = 1.0;
            SettingsSheetTranslate.Y = 0;
            SettingsSheetScale.ScaleX = 1.0;
            SettingsSheetScale.ScaleY = 1.0;
            SynchronizeSettingsControls();
            SelectSettingsPage(settingsPage, animate: false);
            UpdateLayout();
            MoveSettingsTabIndicator(animate: false);
            UpdateLayout();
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
            await ShowPreviewAnimated(Items[0], animate: false);
            if (showQr)
            {
                ShowQrCodeOverlay(animate: false);
            }
        }

        UpdateLayout();
        MoveFilterIndicator(animate: false);
        if (showSettings) MoveSettingsTabIndicator(animate: false);
        UpdateLayout();
        await Task.Delay(350);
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
            InvalidateViewportQuickKeys();
            ClipList.SelectedItems.Clear();
            SelectedItem = selectedId is null ? Items.FirstOrDefault() : Items.FirstOrDefault(item => item.Id == selectedId) ?? Items.FirstOrDefault();
            UpdateResultState();
            UpdateViewportQuickKeys(force: true);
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
            InvalidateViewportQuickKeys();
            UpdateResultState();
            UpdateViewportQuickKeys(force: true);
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

    private void AnimateEmptyState()
    {
        MotionEngine.SpringReveal(EmptyState, EmptyStateTranslate, EmptyIconScale, fromY: 12, durationMs: 260);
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
            EnqueueClipboardUpdate(source.Label, source.ProcessName);
        }
        return IntPtr.Zero;
    }

    private void EnqueueClipboardUpdate(string source, string processName)
    {
        _pendingClipboardUpdate = (source, processName);
        if (Interlocked.CompareExchange(ref _clipboardUpdateInFlight, 1, 0) != 0) return;
        _ = ProcessClipboardUpdatesAsync();
    }

    private async Task ProcessClipboardUpdatesAsync()
    {
        try
        {
            while (_pendingClipboardUpdate is { } next)
            {
                _pendingClipboardUpdate = null;
                await _clipboardUpdateGate.WaitAsync();
                try
                {
                    await HandleClipboardUpdateAsync(next.Source, next.ProcessName);
                }
                finally
                {
                    _clipboardUpdateGate.Release();
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _clipboardUpdateInFlight, 0);
            if (_pendingClipboardUpdate is not null && Interlocked.CompareExchange(ref _clipboardUpdateInFlight, 1, 0) == 0)
            {
                _ = ProcessClipboardUpdatesAsync();
            }
        }
    }

    private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint threadId, uint time)
    {
        if (IsVisible || !IsPasteTarget(hwnd)) return;
        _previousForeground = hwnd;
    }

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

    private PasteRule CurrentPasteRule() => _settings.ResolvePasteRule(ProcessNameOf(_previousForeground));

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
            if (!IsVisible || _isLoading) return;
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
            var currentRevision = _historyRevision;
            _hasDeferredNewest = false;
            InsertOrBumpLiveItem(item, write.IsNew);
            if (item.Kind == ClipKind.Image && item.Thumbnail is null) await LoadThumbnailAsync(item);
            if (_historyRevision != currentRevision) _hasDeferredNewest = true;
        }
        catch (Exception exception) { Debug.WriteLine(exception); }
    }

    private void InsertOrBumpLiveItem(ClipItem item, bool isNew)
    {
        var existing = Items.FirstOrDefault(candidate => candidate.Id == item.Id);
        if (existing is not null)
        {
            if (existing.Thumbnail is not null && item.Thumbnail is null)
            {
                item.Thumbnail = existing.Thumbnail;
            }
            Items.Remove(existing);
        }

        int insertIndex = 0;
        if (!item.IsPinned)
        {
            while (insertIndex < Items.Count && Items[insertIndex].IsPinned)
            {
                insertIndex++;
            }
        }

        Items.Insert(insertIndex, item);
        if (isNew) _totalCount++;

        if (Items.Count > PageSize && _nextCursor is not null)
        {
            Items.RemoveAt(Items.Count - 1);
            if (Items.Count > 0)
            {
                var last = Items[^1];
                _nextCursor = new ClipCursor(last.CreatedAt.ToUnixTimeMilliseconds(), last.Id, last.IsPinned);
            }
        }

        InvalidateViewportQuickKeys();
        RenumberItems();
        UpdateResultState();
        if ((_clipScrollViewer?.VerticalOffset ?? 0) <= 8)
        {
            ClipList.SelectedItems.Clear();
            SelectedItem = item;
        }
        UpdateViewportQuickKeys(force: true);
    }

    private static bool ItemMatchesFilter(ClipItem item, string filter) => filter switch
    {
        "text" => item.Kind is not (ClipKind.Image or ClipKind.File or ClipKind.Snippet),
        "image" => item.Kind == ClipKind.Image,
        "file" => item.Kind == ClipKind.File,
        "pinned" => item.IsPinned && !item.IsSnippet,
        "favorite" => item.IsFavorite && !item.IsSnippet,
        "snippet" => item.IsSnippet,
        _ => !item.IsSnippet
    };

    private async Task TouchAndBumpClipAsync(ClipItem item)
    {
        await _repository.TouchClipAsync(item.Id);
        _historyRevision++;
        _hasDeferredNewest = true;

        if (!IsVisible || _isLoading || !string.IsNullOrWhiteSpace(CurrentQuery()) || !ItemMatchesFilter(item, _filter))
        {
            return;
        }

        EnsureScrollViewer();
        if (_isPinnedOnTop || (_clipScrollViewer?.VerticalOffset ?? 0) <= 8)
        {
            var fresh = await _repository.GetClipAsync(item.Id);
            if (fresh is not null)
            {
                InsertOrBumpLiveItem(fresh, isNew: false);
                _hasDeferredNewest = false;
                if (fresh.Kind == ClipKind.Image && fresh.Thumbnail is null)
                {
                    await LoadThumbnailAsync(fresh);
                }
            }
        }
    }

    private async void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchText = SearchBox.Text;
        var hasText = !string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        if (hasText && ClearSearchButton.Visibility != Visibility.Visible)
        {
            ClearSearchButton.Visibility = Visibility.Visible;
            MotionEngine.SpringReveal(ClearSearchButton, ClearSearchTranslate, ClearSearchScale, fromY: 0, durationMs: 160);
        }
        else if (!hasText)
        {
            ClearSearchButton.Visibility = Visibility.Collapsed;
        }

        var commandMode = SearchBox.Text.StartsWith('>');
        if (commandMode && CommandPanel.Visibility != Visibility.Visible)
        {
            CommandPanel.Visibility = Visibility.Visible;
            MotionEngine.SpringReveal(CommandPanel, CommandPanelTranslate, null, fromY: -8, durationMs: 180);
        }
        else if (!commandMode && CommandPanel.Visibility == Visibility.Visible)
        {
            MotionEngine.SpringCollapse(CommandPanel, CommandPanelTranslate, null, toY: -6, durationMs: 120, onCompleted: () =>
            {
                if (!SearchBox.Text.StartsWith('>')) CommandPanel.Visibility = Visibility.Collapsed;
            });
        }

        EmptyState.Visibility = Visibility.Collapsed;
        if (_suppressSearchRefresh) return;
        _searchCancellation?.Cancel();
        if (commandMode) { _searchCancellation = null; CommandList.SelectedIndex = 0; return; }
        SelectedItem = null;
        _searchCancellation = new CancellationTokenSource();
        try { await Task.Delay(140, _searchCancellation.Token); await LoadFirstPageAsync(false); }
        catch (OperationCanceledException) { }
    }

    private void SearchBox_FocusChanged(object sender, RoutedEventArgs e)
    {
        var hasText = !string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        if (SearchBox.IsKeyboardFocusWithin && e.RoutedEvent == UIElement.GotFocusEvent && IsLoaded && IsVisible)
        {
            MotionEngine.JellyBounce(SearchBarScale, squashX: 1.012, squashY: 1.028, stiffness: 520, damping: 18);
        }
    }

    private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private async void FilterChip_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressFilterChange || !IsLoaded || sender is not RadioButton { Tag: string filter } chip) return;
        _filter = filter;
        SectionTitle = FilterTitle(filter);
        MoveFilterIndicator(animate: true);

        var newIndex = FilterBar.Children.OfType<RadioButton>().ToList().IndexOf(chip);
        var fromX = newIndex >= _lastFilterIndex ? 26.0 : -26.0;
        if (newIndex >= 0) _lastFilterIndex = newIndex;
        _pendingRowEntrance = false;

        await LoadFirstPageAsync(false);
        if (IsVisible && string.Equals(_filter, filter, StringComparison.Ordinal))
        {
            MotionEngine.SpringSlideContent(ClipList, ClipListTranslate, fromX, durationMs: 250);
        }
    }

    private void FilterBar_SizeChanged(object sender, SizeChangedEventArgs e) => MoveFilterIndicator(animate: false);

    private void MoveFilterIndicator(bool animate)
    {
        var chip = FilterBar.Children.OfType<RadioButton>().FirstOrDefault(candidate => candidate.IsChecked == true);
        if (chip is null || chip.ActualWidth <= 0 || !FilterBar.IsAncestorOf(chip)) return;
        var x = chip.TransformToAncestor(FilterBar).Transform(new System.Windows.Point(0, 0)).X;
        MotionEngine.JellyCapsuleSlide(
            FilterIndicatorHost,
            FilterIndicatorGeometry,
            x,
            chip.ActualWidth,
            trackHeight: 32.0,
            animate: animate && IsVisible);
    }

    private void AnimateRowsEntrance()
    {
        if (!IsVisible || Items.Count == 0) return;
        ClipList.UpdateLayout();
        var order = 0;
        for (var index = 0; index < Items.Count && order < 12; index++)
        {
            if (ClipList.ItemContainerGenerator.ContainerFromIndex(index) is not ListViewItem row || !row.IsVisible) continue;
            var delay = TimeSpan.FromMilliseconds(22 * order++);
            var fade = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop };
            fade.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteDoubleKeyFrame(0, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.Zero)));
            fade.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteDoubleKeyFrame(0, System.Windows.Media.Animation.KeyTime.FromTimeSpan(delay)));
            fade.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(1, System.Windows.Media.Animation.KeyTime.FromTimeSpan(delay + TimeSpan.FromMilliseconds(180)),
                new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }));
            var rise = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames { FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop };
            rise.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteDoubleKeyFrame(10, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.Zero)));
            rise.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteDoubleKeyFrame(10, System.Windows.Media.Animation.KeyTime.FromTimeSpan(delay)));
            rise.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(0, System.Windows.Media.Animation.KeyTime.FromTimeSpan(delay + TimeSpan.FromMilliseconds(220)),
                new System.Windows.Media.Animation.BackEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Amplitude = 0.24 }));
            var translate = new TranslateTransform();
            row.RenderTransform = translate;
            row.BeginAnimation(UIElement.OpacityProperty, fade);
            translate.BeginAnimation(TranslateTransform.YProperty, rise);
        }
    }

    private async void PasteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ClipItem item } && !ClipList.SelectedItems.Contains(item))
        {
            ClipList.SelectedItems.Clear();
            SelectedItem = item;
        }
        await PasteSelectedAsync();
    }

    private async void PasteSelectedMenu_Click(object sender, RoutedEventArgs e) => await PasteSelectedAsync();

    private async void PastePlainTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ClipItem item } && !ClipList.SelectedItems.Contains(item))
        {
            ClipList.SelectedItems.Clear();
            SelectedItem = item;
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
            var ordered = Items.Where(it => selectedItems.Contains(it)).ToList();
            if (ordered.Count == 0) ordered = selectedItems;

            HidePanel();
            try
            {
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
            catch (Exception exception) { Debug.WriteLine(exception); }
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

    private async void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ClipItem item }) await ToggleFavoriteAsync(item);
    }

    private async void FavoriteClipButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ClipItem item } button)
        {
            TryJellyBounceElement(button, squashX: 1.22, squashY: 0.80);
            await ToggleFavoriteAsync(item);
        }
    }

    private async Task ToggleFavoriteAsync(ClipItem item)
    {
        item.IsFavorite = !item.IsFavorite;
        await _repository.SetFavoriteAsync(item.Id, item.IsFavorite);
        ShowToast(item.IsFavorite ? "已加入收藏" : "已取消收藏", "IconStarGeometry", item.IsFavorite ? "AmberBrush" : "ToastTextBrush");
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

    private static ScaleTransform? FindScaleTransform(FrameworkElement? element)
    {
        if (element is null) return null;
        if (element.RenderTransform is ScaleTransform direct && !direct.IsFrozen) return direct;
        if (element.RenderTransform is TransformGroup group)
        {
            foreach (var child in group.Children)
            {
                if (child is ScaleTransform grouped && !grouped.IsFrozen) return grouped;
            }
        }
        return null;
    }

    private static void TryJellyBounceElement(
        FrameworkElement? element,
        double squashX = 1.18,
        double squashY = 0.84,
        double stiffness = 520,
        double damping = 16)
    {
        if (FindScaleTransform(element) is { } scale)
        {
            MotionEngine.JellyBounce(scale, squashX, squashY, stiffness, damping);
        }
    }

    private void SharedClipContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            var root = VisualTreeHelper.GetChildrenCount(menu) > 0 && VisualTreeHelper.GetChild(menu, 0) is FrameworkElement border
                ? border
                : menu;
            MotionEngine.FadeAndScaleMenu(root);
        }
    }

    private void ContextSubmenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem menuItem
            && menuItem.Template?.FindName("PART_Popup", menuItem) is System.Windows.Controls.Primitives.Popup popup
            && popup.Child is FrameworkElement root)
        {
            MotionEngine.FadeAndScaleMenu(root);
        }
    }

    private void SettingsComboBox_DropDownOpened(object? sender, EventArgs e)
    {
        if (sender is ComboBox combo
            && combo.Template.FindName("Popup", combo) is System.Windows.Controls.Primitives.Popup popup
            && popup.Child is FrameworkElement root)
        {
            MotionEngine.FadeAndScaleMenu(root);
        }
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
        var item = SelectedItem;
        var success = await _writer.CopyAsFileAsync(item.Id);
        if (success)
        {
            await TouchAndBumpClipAsync(item);
            ShowToast("已按文件形式复制到剪贴板", "IconFileGeometry", "AccentBrush");
        }
    }

    private async void QuickKeyBadge_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ClipItem item } badge)
        {
            var badgeText = item.QuickKeyText;
            ClipList.SelectedItems.Clear();
            SelectedItem = item;
            TryJellyBounceElement(badge, squashX: 1.22, squashY: 0.82);
            await CopySelectedAsync(suppressToast: true);
            ShowToast($"已复制快捷项 [{badgeText}]", "IconCheckGeometry", "SuccessBrush");
        }
    }

    private void ClipList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        _dragPendingOnSelectedItem = false;
        _dragPendingItem = null;

        if (e.OriginalSource is DependencyObject source)
        {
            if (FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(source) != null ||
                (source is FrameworkElement fe && (fe.Cursor == System.Windows.Input.Cursors.Hand || fe.ContextMenu != null)))
            {
                return;
            }

            if (ItemsControl.ContainerFromElement(ClipList, source) is ListViewItem item && item.IsSelected)
            {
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
                item.IsSelected = !item.IsSelected;
            }
            else if (!_dragPendingModifier.HasFlag(ModifierKeys.Shift))
            {
                ClipList.SelectedItems.Clear();
                item.IsSelected = true;
                SelectedItem = item.DataContext as ClipItem;
            }
        }
    }

    private static byte[] ConvertImageRecordToPng(ClipboardFormatData imgData)
    {
        if (string.Equals(imgData.Format, "PNG", StringComparison.OrdinalIgnoreCase))
        {
            return imgData.Data;
        }
        var isDib = string.Equals(imgData.Format, "CF_DIB", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(imgData.Format, "DeviceIndependentBitmap", StringComparison.OrdinalIgnoreCase);
        var bitmap = ImageCodec.DecodeBitmap(imgData.Data, isDib);
        return bitmap is not null ? ImageCodec.EncodePng(bitmap) : [];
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
                                var pngBytes = await Task.Run(() => ConvertImageRecordToPng(imgData));
                                if (pngBytes.Length > 0) await File.WriteAllBytesAsync(tempFile, pngBytes);
                            }
                        }
                        if (File.Exists(tempFile)) filePaths.Add(tempFile);
                        continue;
                    }

                    var text = item.IsSnippet ? await _writer.ExpandSnippetAsync(item.Id) : await GetFullTextAsync(item);
                    if (!string.IsNullOrEmpty(text)) texts.Add(text);
                }

                if (Mouse.LeftButton != MouseButtonState.Pressed) return;

                if (filePaths.Count > 0)
                {
                    var fileCollection = new System.Collections.Specialized.StringCollection();
                    fileCollection.AddRange(filePaths.ToArray());
                    dataObject.SetFileDropList(fileCollection);
                }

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

    private async void FavoriteSelectedMenu_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not null) await ToggleFavoriteAsync(SelectedItem);
    }

    private async void PinClipButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ClipItem item } button)
        {
            TryJellyBounceElement(button, squashX: 1.22, squashY: 0.80);
            await TogglePinItemAsync(item);
        }
    }

    private async void PinSelectedMenu_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not null) await TogglePinItemAsync(SelectedItem);
    }

    private async Task TogglePinItemAsync(ClipItem item)
    {
        item.IsPinned = !item.IsPinned;
        await _repository.SetPinnedAsync(item.Id, item.IsPinned);
        ShowToast(item.IsPinned ? "已设为常用短语置顶" : "已取消常用置顶", "IconPinGeometry", item.IsPinned ? "AccentBrush" : "ToastTextBrush");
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
        if (sender is FrameworkElement { DataContext: ClipItem item } element)
        {
            TryJellyBounceElement(element, squashX: 1.18, squashY: 0.84);
            ClipList.SelectedItems.Clear();
            SelectedItem = item;
        }
        await CopySelectedAsync();
    }

    private async void DeleteClipButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipItem item })
        {
            await DeleteItemAsync(item);
        }
    }

    private async void PreviewSelectedMenu_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not null) await ShowPreviewAnimated(SelectedItem);
    }

    private void QuickKeyPill_Click(object sender, RoutedEventArgs e)
    {
        ShowToast("按住 Ctrl 再按数字键 1~9，直接粘贴对应编号的项目", "IconInfoGeometry", "AccentBrush");
    }

    private async void PreviewPill_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not null) await ShowPreviewAnimated(SelectedItem);
    }

    private async void PastePill_Click(object sender, RoutedEventArgs e) => await PasteSelectedAsync();

    private async void CopyPill_Click(object sender, RoutedEventArgs e)
    {
        if (ClipList.SelectedItems.Count > 1) await BatchMergeSelectedAsync();
        else if (SelectedItem is not null) await CopySelectedAsync();
    }

    private async void FavoritePill_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not null) await ToggleFavoriteAsync(SelectedItem);
    }

    private async void RefreshSummary_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        MotionEngine.SpinOnce(RefreshIconRotate, 360, 520);
        MotionEngine.JellyBounce(RefreshSummaryScale, squashX: 1.12, squashY: 0.88, stiffness: 520, damping: 16);
        await LoadFirstPageAsync(true);
        ShowToast("列表已刷新", "IconRefreshGeometry", "AccentBrush");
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
            ShowToast("请选择要加入连粘队列的记录", "IconInfoGeometry", "AmberBrush");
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
        ShowToast($"已按 [{label}] 合并复制 {selected.Count} 条记录", "IconCheckGeometry", "SuccessBrush");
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
        ShowToast("已转换格式并复制到剪贴板", "IconCheckGeometry", "SuccessBrush");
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
            CloseQrOverlayAnimated();
            return;
        }
        ShowQrCodeOverlay(animate: true);
    }

    private void ShowQrCodeOverlay(bool animate = true)
    {
        var text = PreviewTextBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        var qr = QrCodeService.GenerateQrCode(text, 220);
        if (qr is null) return;

        GeneratedQrImage.Source = qr;
        QrCodeOverlay.Visibility = Visibility.Visible;
        if (animate)
        {
            MotionEngine.JellyPopIn(
                QrCodeOverlay,
                QrOverlayTranslate,
                QrOverlayScale,
                fromY: 26,
                fromScaleX: 0.86,
                fromScaleY: 0.80,
                stiffness: 430,
                damping: 19.5,
                initialScaleYVelocity: 1.6);
        }
        else
        {
            QrCodeOverlay.BeginAnimation(UIElement.OpacityProperty, null);
            QrOverlayTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            QrOverlayScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            QrOverlayScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            QrCodeOverlay.Opacity = 1.0;
            QrOverlayTranslate.Y = 0;
            QrOverlayScale.ScaleX = 1.0;
            QrOverlayScale.ScaleY = 1.0;
        }
    }

    private void CloseQrOverlayButton_Click(object sender, RoutedEventArgs e) => CloseQrOverlayAnimated();

    private void CloseQrOverlayAnimated()
    {
        if (QrCodeOverlay.Visibility != Visibility.Visible) return;
        MotionEngine.SpringPopOut(QrCodeOverlay, QrOverlayTranslate, QrOverlayScale, toY: 10, toScale: 0.96, durationMs: 140, onCompleted: () =>
        {
            QrCodeOverlay.Visibility = Visibility.Collapsed;
            QrCodeOverlay.Opacity = 1.0;
            QrOverlayTranslate.Y = 0;
            QrOverlayScale.ScaleX = 1.0;
            QrOverlayScale.ScaleY = 1.0;
        });
    }

    private async void CopyQrCodeTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_detectedQrText))
        {
            await _writer.CopyTextAsync(_detectedQrText);
            ShowToast("已复制二维码内容", "IconCheckGeometry", "SuccessBrush");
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
                ShowToast("打开链接失败", "IconWarningGeometry", "DangerBrush");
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
                ShowToast("已转换并复制到剪贴板", "IconCheckGeometry", "SuccessBrush");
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
        ShowToast($"已合并复制 {selectedItems.Count} 条记录", "IconCheckGeometry", "SuccessBrush");
    }

    private async Task CopySelectedAsync(bool suppressToast = false)
    {
        var selected = SelectedItem;
        if (selected is null) return;
        await _writer.CopyItemAsync(selected);
        await TouchAndBumpClipAsync(selected);
        if (!suppressToast)
        {
            ShowToast(selected.IsSnippet ? "已展开片段并复制" : "已复制到剪贴板", "IconCheckGeometry", "SuccessBrush");
        }
    }

    private void ClosePreviewButton_Click(object sender, RoutedEventArgs e) => ClosePreviewAnimated();

    private void ClosePreviewAnimated()
    {
        if (PreviewPanel.Visibility != Visibility.Visible) return;
        var token = ++_previewOverlayToken;
        _previewLoadVersion++;
        MotionEngine.SpringPopOut(
            PreviewPanel,
            PreviewSheetTranslate,
            PreviewSheetScale,
            toY: 10,
            toScale: 0.96,
            durationMs: 140,
            onCompleted: () =>
            {
                if (token != _previewOverlayToken) return;
                PreviewPanel.Visibility = Visibility.Collapsed;
                PreviewPanel.Opacity = 1.0;
                PreviewSheetTranslate.Y = 0;
                PreviewSheetScale.ScaleX = 1.0;
                PreviewSheetScale.ScaleY = 1.0;
                LargeImagePreview.Source = null;
                QrCodeOverlay.Visibility = Visibility.Collapsed;
                QrCodeDetectedBanner.Visibility = Visibility.Collapsed;
                FormatActionBanner.Visibility = Visibility.Collapsed;
                JsonBanner.Visibility = Visibility.Collapsed;
                OcrTextPanel.Visibility = Visibility.Collapsed;
                GeneratedQrImage.Source = null;
                _detectedQrText = null;
                _currentQuickFormatAction = null;
                _currentPreviewItem = null;
            });
    }

    private async Task ShowPreviewAnimated(ClipItem item, bool animate = true)
    {
        var loadVersion = ++_previewLoadVersion;
        var overlayToken = ++_previewOverlayToken;
        _currentPreviewItem = item;
        _detectedQrText = null;
        _currentQuickFormatAction = null;

        QrCodeOverlay.Visibility = Visibility.Collapsed;
        GeneratedQrImage.Source = null;
        QrCodeDetectedBanner.Visibility = Visibility.Collapsed;
        OcrTextPanel.Visibility = Visibility.Collapsed;
        OcrTextBox.Text = string.Empty;
        JsonBanner.Visibility = Visibility.Collapsed;
        FormatActionBanner.Visibility = Visibility.Collapsed;
        LargeImagePreview.Source = null;
        ImageDetailInfo.Text = "加载中…";
        PreviewTextBox.Text = string.Empty;
        _selectedTokenChips.Clear();
        _cachedTokenChipRects.Clear();
        _tokenChipRectsDirty = true;
        WordChipsPanel.Children.Clear();
        TokenizerContainer.Visibility = Visibility.Collapsed;
        TokenActionBar.Visibility = Visibility.Collapsed;

        PreviewTitle.Text = item.Kind == ClipKind.Image ? "图像原图预览" : "文本与智能分析";
        PreviewMetaText.Text = $"{item.SourceApp} · {item.RelativeTime}";
        PreviewTypeIcon.Content = TryFindResource(item.Kind == ClipKind.Image ? "IconImageGeometry" : "IconEyeGeometry");

        if (item.Kind == ClipKind.Image)
        {
            ImagePreviewContainer.Visibility = Visibility.Visible;
            TextPreviewContainer.Visibility = Visibility.Collapsed;
            ImageSaveAsButton.Visibility = Visibility.Visible;
            CopyDIBButton.Visibility = Visibility.Visible;
            CopyFormattedTextButton.Visibility = Visibility.Collapsed;
            CopyPlainTextButton.Visibility = Visibility.Collapsed;
            ToggleQrOverlayButton.Visibility = Visibility.Collapsed;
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
        }

        // 先显示并启动果冻弹出动效，再异步读取大图与分词
        PreviewPanel.Visibility = Visibility.Visible;
        if (animate)
        {
            MotionEngine.JellyPopIn(
                PreviewPanel,
                PreviewSheetTranslate,
                PreviewSheetScale,
                fromY: 26,
                fromScaleX: 0.86,
                fromScaleY: 0.80,
                stiffness: 430,
                damping: 19.5,
                initialScaleYVelocity: 1.6);
        }
        else
        {
            PreviewPanel.BeginAnimation(UIElement.OpacityProperty, null);
            PreviewSheetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            PreviewSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PreviewSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            PreviewPanel.Opacity = 1.0;
            PreviewSheetTranslate.Y = 0;
            PreviewSheetScale.ScaleX = 1.0;
            PreviewSheetScale.ScaleY = 1.0;
        }

        await Dispatcher.Yield(DispatcherPriority.Background);
        if (loadVersion != _previewLoadVersion || overlayToken != _previewOverlayToken || _currentPreviewItem?.Id != item.Id)
        {
            return;
        }

        if (item.Kind == ClipKind.Image)
        {
            _ = LoadOcrTextAsync(item);
            var imgData = await _repository.GetImageDataAsync(item.Id);
            if (loadVersion != _previewLoadVersion || _currentPreviewItem?.Id != item.Id || imgData is null) return;

            var isDib = string.Equals(imgData.Format, "CF_DIB", StringComparison.OrdinalIgnoreCase);
            var previewPixels = (int)Math.Ceiling(540 * VisualTreeHelper.GetDpi(this).DpiScaleX);
            var bmpTask = Task.Run(() => ImageCodec.DecodePreview(imgData.Data, isDib, previewPixels));
            var dimsTask = Task.Run(() => ImageCodec.GetImageDimensions(imgData.Data, isDib));
            await Task.WhenAll(bmpTask, dimsTask);
            if (loadVersion != _previewLoadVersion || _currentPreviewItem?.Id != item.Id) return;

            var bmp = bmpTask.Result;
            var (w, h) = dimsTask.Result;
            LargeImagePreview.Source = bmp;
            ImageDetailInfo.Text = $"{w} × {h} · {ImageCodec.FormatFileSize(imgData.Data.Length)}";

            if (bmp is not null)
            {
                _ = Task.Run(() => QrCodeService.DecodeFromBitmap(ImageCodec.DecodePreview(imgData.Data, isDib, 1600)))
                    .ContinueWith(t =>
                    {
                        if (t.IsCompletedSuccessfully && !string.IsNullOrWhiteSpace(t.Result)
                            && loadVersion == _previewLoadVersion && _currentPreviewItem?.Id == item.Id)
                        {
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (loadVersion != _previewLoadVersion || _currentPreviewItem?.Id != item.Id) return;
                                _detectedQrText = t.Result;
                                QrCodeDetectedText.Text = t.Result;
                                bool isUrl = t.Result.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                             || t.Result.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                                OpenQrCodeUrlButton.Visibility = isUrl ? Visibility.Visible : Visibility.Collapsed;
                                if (QrCodeDetectedBanner.Visibility != Visibility.Visible)
                                {
                                    QrCodeDetectedBanner.Visibility = Visibility.Visible;
                                    MotionEngine.SpringReveal(QrCodeDetectedBanner, QrBannerTranslate, QrBannerScale, fromY: -8, durationMs: 200);
                                }
                            });
                        }
                    }, TaskScheduler.Default);
            }
            return;
        }

        item.IsMasked = false;
        var fullText = await GetFullTextAsync(item);
        if (loadVersion != _previewLoadVersion || _currentPreviewItem?.Id != item.Id) return;

        PreviewTextBox.Text = fullText;

        if (TextTransforms.IsJson(fullText))
        {
            JsonBanner.Visibility = Visibility.Visible;
            MotionEngine.SpringReveal(JsonBanner, JsonBannerTranslate, JsonBannerScale, fromY: -6, durationMs: 180);
            FormatActionBanner.Visibility = Visibility.Collapsed;
        }
        else if (TextTransforms.IsBase64(fullText))
        {
            JsonBanner.Visibility = Visibility.Collapsed;
            FormatActionHint.Text = "检测到 Base64 编码数据";
            FormatActionQuickText.Text = "Base64 解码并复制";
            _currentQuickFormatAction = () => TextTransforms.Base64Decode(fullText);
            FormatActionBanner.Visibility = Visibility.Visible;
            MotionEngine.SpringReveal(FormatActionBanner, FormatBannerTranslate, FormatBannerScale, fromY: -6, durationMs: 180);
        }
        else if (TextTransforms.IsUrlEncoded(fullText))
        {
            JsonBanner.Visibility = Visibility.Collapsed;
            FormatActionHint.Text = "检测到 URL 编码字符 (%xx)";
            FormatActionQuickText.Text = "URL 解码并复制";
            _currentQuickFormatAction = () => TextTransforms.UrlDecode(fullText);
            FormatActionBanner.Visibility = Visibility.Visible;
            MotionEngine.SpringReveal(FormatActionBanner, FormatBannerTranslate, FormatBannerScale, fromY: -6, durationMs: 180);
        }
        else if (TextTransforms.IsUnixTimestamp(fullText, out _, out _))
        {
            var dateStr = TextTransforms.TimestampToDate(fullText);
            JsonBanner.Visibility = Visibility.Collapsed;
            FormatActionHint.Text = $"Unix 时间戳 → {dateStr}";
            FormatActionQuickText.Text = "复制本地日期时间";
            _currentQuickFormatAction = () => dateStr;
            FormatActionBanner.Visibility = Visibility.Visible;
            MotionEngine.SpringReveal(FormatActionBanner, FormatBannerTranslate, FormatBannerScale, fromY: -6, durationMs: 180);
        }

        var tokens = await Task.Run(() => SmartTokenizer.Tokenize(fullText));
        if (loadVersion != _previewLoadVersion || _currentPreviewItem?.Id != item.Id) return;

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
                    RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform(1.0, 1.0),
                    Child = tb
                };
                SetChipSelected(chip, false, animate: false);
                WordChipsPanel.Children.Add(chip);
            }
            _tokenChipRectsDirty = true;
            _ = Dispatcher.BeginInvoke(RefreshTokenChipRectsCache, DispatcherPriority.Loaded);
        }
        else
        {
            TokenizerContainer.Visibility = Visibility.Collapsed;
        }
    }

    private void NewSnippetButton_Click(object sender, RoutedEventArgs e) => OpenSnippetEditor(null);

    private async void SnippetMenu_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item is null) { OpenSnippetEditor(null); return; }
        if (item.IsSnippet) { OpenSnippetEditor(item); return; }
        if (item.Kind is ClipKind.Image or ClipKind.File) { ShowToast("图片和文件不能存为片段模板", "IconInfoGeometry", "AmberBrush"); return; }
        OpenSnippetEditor(null);
        SnippetBodyBox.Text = await GetFullTextAsync(item);
        SnippetBodyBox.CaretIndex = SnippetBodyBox.Text.Length;
    }

    private void OpenSnippetEditor(ClipItem? snippet, bool animate = true)
    {
        var token = ++_snippetOverlayToken;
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
                if (t.IsCompletedSuccessfully && _editingSnippetId == id && token == _snippetOverlayToken)
                {
                    SnippetBodyBox.Text = t.Result;
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        BuildSnippetVariableChips();
        UpdateSnippetEditorState();
        SnippetEditorPanel.Visibility = Visibility.Visible;
        if (animate)
        {
            MotionEngine.JellyPopIn(
                SnippetEditorPanel,
                SnippetSheetTranslate,
                SnippetSheetScale,
                fromY: 26,
                fromScaleX: 0.86,
                fromScaleY: 0.80,
                stiffness: 430,
                damping: 19.5,
                initialScaleYVelocity: 1.6);
        }
        else
        {
            SnippetEditorPanel.BeginAnimation(UIElement.OpacityProperty, null);
            SnippetSheetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            SnippetSheetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            SnippetSheetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            SnippetEditorPanel.Opacity = 1.0;
            SnippetSheetTranslate.Y = 0;
            SnippetSheetScale.ScaleX = 1.0;
            SnippetSheetScale.ScaleY = 1.0;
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
        var preview = SnippetExpander.Expand(SnippetBodyBox.Text, DateTime.Now, () => "〈剪贴板内容〉")
            .Replace("\r\n", " ⏎ ").Replace("\n", " ⏎ ");
        SnippetPreviewText.Text = preview.Length == 0 ? "展开预览：" : "展开预览：" + preview;
    }

    private void CloseSnippetEditor_Click(object sender, RoutedEventArgs e) => CloseSnippetEditor();

    private void CloseSnippetEditor()
    {
        if (SnippetEditorPanel.Visibility != Visibility.Visible) return;
        var token = ++_snippetOverlayToken;
        MotionEngine.SpringPopOut(
            SnippetEditorPanel,
            SnippetSheetTranslate,
            SnippetSheetScale,
            toY: 10,
            toScale: 0.96,
            durationMs: 140,
            onCompleted: () =>
            {
                if (token != _snippetOverlayToken) return;
                SnippetEditorPanel.Visibility = Visibility.Collapsed;
                SnippetEditorPanel.Opacity = 1.0;
                SnippetSheetTranslate.Y = 0;
                SnippetSheetScale.ScaleX = 1.0;
                SnippetSheetScale.ScaleY = 1.0;
            });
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
            ShowToast(isNew ? "已保存为片段模板" : "片段模板已更新", "IconSparkleGeometry", "SuccessBrush");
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
            ShowToast("片段保存失败", "IconWarningGeometry", "DangerBrush");
        }
    }

    private async void DeleteSnippetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editingSnippetId is not { } id) return;
        await _repository.DeleteAsync(id);
        _editingSnippetId = null;
        _historyRevision++;
        CloseSnippetEditor();
        ShowToast("已删除片段模板", "IconTrashGeometry", "ToastTextBrush");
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

    private void ShowOcrText(string? text)
    {
        var hasText = !string.IsNullOrWhiteSpace(text);
        OcrTextBox.Text = hasText ? text : string.Empty;
        if (hasText)
        {
            var wasVisible = OcrTextPanel.Visibility == Visibility.Visible;
            OcrTextPanel.Visibility = Visibility.Visible;
            if (!wasVisible)
            {
                MotionEngine.SpringReveal(OcrTextPanel, OcrPanelTranslate, OcrPanelScale, fromY: 8, durationMs: 200);
            }
        }
        else
        {
            OcrTextPanel.Visibility = Visibility.Collapsed;
        }
    }

    private async void CopyOcrTextButton_Click(object sender, RoutedEventArgs e)
    {
        var text = OcrTextBox.SelectionLength > 0 ? OcrTextBox.SelectedText : OcrTextBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        await _writer.CopyTextAsync(text);
        ShowToast("已复制识别出的文字", "IconCheckGeometry", "SuccessBrush");
    }

    private void SetChipSelected(Border chip, bool selected, bool animate = true)
    {
        if (chip.Child is TextBlock tb)
        {
            if (selected)
            {
                chip.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                chip.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                chip.BorderThickness = new Thickness(1);
                tb.Foreground = System.Windows.Media.Brushes.White;
                tb.FontWeight = FontWeights.SemiBold;
                if (animate && chip.RenderTransform is ScaleTransform scale)
                {
                    MotionEngine.MicroPop(scale, peakScale: 1.09, durationMs: 180);
                }
            }
            else
            {
                chip.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
                chip.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
                chip.BorderThickness = new Thickness(1);
                tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                tb.FontWeight = FontWeights.Normal;
            }
        }
    }

    private void WordChipsPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _tokenChipRectsDirty = true;
        if (WordChipsPanel.Children.Count > 0)
        {
            _ = Dispatcher.BeginInvoke(RefreshTokenChipRectsCache, DispatcherPriority.Loaded);
        }
    }

    private void RefreshTokenChipRectsCache()
    {
        _cachedTokenChipRects.Clear();
        if (!WordChipsPanel.IsVisible) return;
        foreach (UIElement child in WordChipsPanel.Children)
        {
            if (child is Border chip && chip.IsVisible && WordChipsPanel.IsAncestorOf(chip) && chip.ActualWidth > 0)
            {
                var bounds = chip.TransformToAncestor(WordChipsPanel)
                    .TransformBounds(new Rect(0, 0, chip.ActualWidth, chip.ActualHeight));
                _cachedTokenChipRects.Add((chip, bounds));
            }
        }
        _tokenChipRectsDirty = false;
    }

    private Border? FindChipAtPoint(System.Windows.Point pt)
    {
        if (_tokenChipRectsDirty || _cachedTokenChipRects.Count != WordChipsPanel.Children.Count)
        {
            RefreshTokenChipRectsCache();
        }
        foreach (var (chip, bounds) in _cachedTokenChipRects)
        {
            if (bounds.Contains(pt)) return chip;
        }
        return null;
    }

    private void UpdateTokenSelectionBar()
    {
        if (_selectedTokenChips.Count > 0)
        {
            TokenSelectedCountText.Text = $"已划选 {_selectedTokenChips.Count} 个词语";
            var tokens = _selectedTokenChips.Select(c => c.Tag as string).Where(s => !string.IsNullOrEmpty(s));
            TokenSelectedPreviewText.Text = string.Join(" ", tokens);
            if (TokenActionBar.Visibility != Visibility.Visible)
            {
                TokenActionBar.Visibility = Visibility.Visible;
                MotionEngine.SpringReveal(TokenActionBar, TokenBarTranslate, TokenBarScale, fromY: 8, durationMs: 180);
            }
        }
        else
        {
            TokenSelectedPreviewText.Text = string.Empty;
            if (TokenActionBar.Visibility == Visibility.Visible)
            {
                MotionEngine.SpringCollapse(TokenActionBar, TokenBarTranslate, TokenBarScale, toY: 6, durationMs: 120, onCompleted: () =>
                {
                    if (_selectedTokenChips.Count == 0) TokenActionBar.Visibility = Visibility.Collapsed;
                });
            }
        }
    }

    private void ClearTokenSelection()
    {
        foreach (var chip in _selectedTokenChips)
        {
            SetChipSelected(chip, false, animate: false);
        }
        _selectedTokenChips.Clear();
        UpdateTokenSelectionBar();
    }

    private void TokenizerContainer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d)
        {
            var clickedChip = FindVisualParent<Border>(d);
            if (clickedChip != null && WordChipsPanel.Children.Contains(clickedChip)) return;
            if (FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(d) != null) return;
        }
        ClearTokenSelection();
    }

    private void WordChipsPanel_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e) => ClearTokenSelection();

    private void WordChipsPanel_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(WordChipsPanel);
        var hitChip = FindChipAtPoint(pt);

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

        if (!_brushAdditive) ClearTokenSelection();
        _brushBaseSelection.Clear();
        _brushBaseSelection.AddRange(_selectedTokenChips);

        if (hitChip != null)
        {
            if (_brushAdditive && _brushBaseSelection.Contains(hitChip))
            {
                _brushBaseSelection.Remove(hitChip);
                _selectedTokenChips.Remove(hitChip);
                SetChipSelected(hitChip, false, animate: false);
                _brushStartChip = null;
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
        _brushStartChip ??= currentChip;

        int idxStart = WordChipsPanel.Children.IndexOf(_brushStartChip);
        int idxCurrent = WordChipsPanel.Children.IndexOf(currentChip);
        if (idxStart < 0 || idxCurrent < 0) return;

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
                SetChipSelected(chip, false, animate: false);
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

    private void AddChipToSelection(Border chip)
    {
        if (_selectedTokenChips.Contains(chip)) return;
        _selectedTokenChips.Add(chip);
        SetChipSelected(chip, true);
    }

    private void EndTokenBrush()
    {
        _isBrushingTokens = false;
        _hasBrushMoved = false;
        _brushStartChip = null;
        _brushBaseSelection.Clear();
        if (WordChipsPanel.IsMouseCaptured) WordChipsPanel.ReleaseMouseCapture();
        var ordered = WordChipsPanel.Children.OfType<Border>().Where(_selectedTokenChips.Contains).ToList();
        _selectedTokenChips.Clear();
        _selectedTokenChips.AddRange(ordered);
        UpdateTokenSelectionBar();
    }

    private async Task CopyTokenAsync(string token)
    {
        await _writer.CopyTextAsync(token);
        ShowToast($"已复制词块: {token}", "IconCheckGeometry", "SuccessBrush");
    }

    private void WordChipsPanel_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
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
                SetChipSelected(chip, true, animate: false);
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
        ShowToast($"已合并复制 {_selectedTokenChips.Count} 个词语", "IconCheckGeometry", "SuccessBrush");
    }

    private async void PasteSelectedTokensButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedTokenChips.Count == 0) return;
        var joined = string.Join(" ", _selectedTokenChips.Select(c => c.Tag as string).Where(s => !string.IsNullOrEmpty(s)));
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
            ShowToast("JSON 已美化排版并复制", "IconSparkleGeometry", "SuccessBrush");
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
                    var pngBytes = await Task.Run(() => ConvertImageRecordToPng(imgData));
                    if (pngBytes.Length > 0)
                    {
                        await File.WriteAllBytesAsync(dialog.FileName, pngBytes);
                        ShowToast("已保存图片至本地", "IconCheckGeometry", "SuccessBrush");
                    }
                    else
                    {
                        ShowToast("图片编码失败", "IconWarningGeometry", "DangerBrush");
                    }
                }
            }
        }
    }

    private async void CopyDIBButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPreviewItem is not null)
        {
            var item = _currentPreviewItem;
            await _writer.CopyClipAsync(item.Id);
            await TouchAndBumpClipAsync(item);
            ShowToast("已复制原图 (Win32 DIB 高保真)", "IconCheckGeometry", "SuccessBrush");
        }
    }

    private async void CopyFormattedTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPreviewItem is not null)
        {
            var item = _currentPreviewItem;
            await _writer.CopyItemAsync(item);
            await TouchAndBumpClipAsync(item);
            ShowToast("已复制原格式数据", "IconCheckGeometry", "SuccessBrush");
        }
    }

    private async void CopyPlainTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPreviewItem is not null)
        {
            var item = _currentPreviewItem;
            await _writer.CopyTextAsync(PreviewTextBox.Text);
            await TouchAndBumpClipAsync(item);
            ShowToast("已复制为纯文本", "IconCheckGeometry", "SuccessBrush");
        }
    }

    private async void PreviewPasteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPreviewItem is not null)
        {
            var target = _currentPreviewItem;
            ClosePreviewAnimated();
            ClipList.SelectedItems.Clear();
            SelectedItem = target;
            await PasteSelectedAsync();
        }
    }

    private void ShowToast(string message, string iconResourceKey = "IconCheckGeometry", string accentBrushKey = "SuccessBrush")
    {
        var version = ++_toastVersion;
        ToastText.Text = message;
        ToastIcon.Content = TryFindResource(iconResourceKey) ?? TryFindResource("IconCheckGeometry");
        ToastIcon.SetResourceReference(Control.ForegroundProperty, accentBrushKey);

        var wasVisible = ToastBorder.Visibility == Visibility.Visible;
        ToastBorder.Visibility = Visibility.Visible;
        if (wasVisible)
        {
            MotionEngine.MicroPop(ToastScale, peakScale: 1.05, durationMs: 180);
        }
        else
        {
            MotionEngine.SpringReveal(ToastBorder, ToastTranslate, ToastScale, fromY: 10, durationMs: 220);
        }

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            MotionEngine.SpringCollapse(ToastBorder, ToastTranslate, ToastScale, toY: 8, durationMs: 180, onCompleted: () =>
            {
                if (version == _toastVersion) ToastBorder.Visibility = Visibility.Collapsed;
            });
        };
        _toastTimer.Start();
    }

    private async void DeleteSelectedMenu_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private async Task DeleteSelectedAsync()
    {
        if (SelectedItem is { } selected) await DeleteItemAsync(selected);
    }

    private async Task DeleteItemAsync(ClipItem item)
    {
        if (_isDeleting) return;
        _isDeleting = true;
        try
        {
            var index = Items.IndexOf(item);
            await _repository.DeleteAsync(item.Id);
            _historyRevision++;
            await AnimateRowRemovalAsync(item);
            Items.Remove(item);
            _totalCount = Math.Max(0, _totalCount - 1);
            InvalidateViewportQuickKeys();
            RenumberItems();
            ClipList.SelectedItems.Clear();
            SelectedItem = Items.Count == 0 || index < 0 ? Items.FirstOrDefault() : Items[Math.Clamp(index, 0, Items.Count - 1)];
            UpdateResultState();
        }
        finally { _isDeleting = false; }
    }

    private Task AnimateRowRemovalAsync(ClipItem item)
    {
        if (!IsVisible || ClipList.ItemContainerGenerator.ContainerFromItem(item) is not ListViewItem row) return Task.CompletedTask;
        var completion = new TaskCompletionSource();
        var duration = new Duration(TimeSpan.FromMilliseconds(160));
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
        ClipList.SelectedItems.Clear();
        SelectedItem = item;
        await PasteSelectedAsync();
    }

    private async void CommandList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CommandList.SelectedItem is CommandItem command)
        {
            await RunCommandAsync(command);
        }
    }

    private void ScrollToTopImmediate()
    {
        StopScrollTicker();
        _targetScrollOffset = 0;
        EnsureScrollViewer();
        _clipScrollViewer?.ScrollToVerticalOffset(0);
    }

    private void ClipList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        EnsureScrollViewer();
        if (_clipScrollViewer is null) return;

        e.Handled = true;

        double currentOffset = _clipScrollViewer.VerticalOffset;
        if (_targetScrollOffset < 0 || Math.Abs(_targetScrollOffset - currentOffset) > 360)
        {
            _targetScrollOffset = currentOffset;
        }

        double delta = (e.Delta / 120.0) * 120.0;
        _targetScrollOffset = Math.Clamp(_targetScrollOffset - delta, 0, _clipScrollViewer.ScrollableHeight);

        if (!_isScrollTickerRunning)
        {
            _isScrollTickerRunning = true;
            _lastScrollTickTimestamp = Stopwatch.GetTimestamp();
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

        long now = Stopwatch.GetTimestamp();
        double dt = (double)(now - _lastScrollTickTimestamp) / Stopwatch.Frequency;
        _lastScrollTickTimestamp = now;
        dt = Math.Clamp(dt, 1.0 / 300.0, 0.05);

        _targetScrollOffset = Math.Clamp(_targetScrollOffset, 0, _clipScrollViewer.ScrollableHeight);
        double current = _clipScrollViewer.VerticalOffset;

        if (Math.Abs(_targetScrollOffset - current) < 0.4)
        {
            _clipScrollViewer.ScrollToVerticalOffset(_targetScrollOffset);
            StopScrollTicker();
        }
        else
        {
            double next = MotionEngine.ComputeDampedStep(current, _targetScrollOffset, dt, speed: 11.5);
            _clipScrollViewer.ScrollToVerticalOffset(next);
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
        EnsureScrollViewer();
        if (Math.Abs(e.VerticalChange) > 0.1 && !_isScrollTickerRunning)
        {
            _targetScrollOffset = e.VerticalOffset;
        }
        UpdateViewportQuickKeys();
        if (e.VerticalOffset <= 1 && _hasDeferredNewest && !_isLoading) await LoadFirstPageAsync(true);
        else if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 100) await LoadNextPageAsync();
        ScheduleVisibleThumbnailsLoad();
    }

    private void ScheduleVisibleThumbnailsLoad()
    {
        if (_thumbnailDebounceTimer is null)
        {
            _thumbnailDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(45)
            };
            _thumbnailDebounceTimer.Tick += async (_, _) =>
            {
                _thumbnailDebounceTimer.Stop();
                await LoadVisibleThumbnailsAsync();
            };
        }
        _thumbnailDebounceTimer.Stop();
        _thumbnailDebounceTimer.Start();
    }

    private (int First, int Last) GetVisibleIndexRange()
    {
        if (Items.Count == 0) return (0, -1);
        EnsureScrollViewer();
        if (_clipScrollViewer is null || !IsVisible || _clipScrollViewer.ViewportHeight <= 0)
        {
            return (0, Math.Min(Items.Count - 1, 20));
        }

        int first = -1;
        int last = -1;
        double viewportHeight = _clipScrollViewer.ViewportHeight;

        for (int i = 0; i < Items.Count; i++)
        {
            if (ClipList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container
                || !container.IsVisible
                || !_clipScrollViewer.IsAncestorOf(container))
            {
                continue;
            }

            var top = container.TransformToAncestor(_clipScrollViewer).Transform(new System.Windows.Point(0, 0)).Y;
            var bottom = top + container.ActualHeight;
            if (bottom >= -40 && top <= viewportHeight + 40)
            {
                if (first < 0) first = i;
                last = i;
            }
            else if (first >= 0 && top > viewportHeight + 40)
            {
                break;
            }
        }

        if (first < 0) return (0, Math.Min(Items.Count - 1, 20));
        return (Math.Max(0, first - 4), Math.Min(Items.Count - 1, last + 8));
    }

    private async Task LoadVisibleThumbnailsAsync()
    {
        var (first, last) = GetVisibleIndexRange();
        if (last < first) return;

        var candidates = new List<ClipItem>();
        lock (_loadingThumbnails)
        {
            for (int i = first; i <= last && candidates.Count < 25; i++)
            {
                var item = Items[i];
                if (item.Kind == ClipKind.Image && item.Thumbnail is null && _loadingThumbnails.Add(item.Id))
                {
                    candidates.Add(item);
                }
            }
        }
        if (candidates.Count == 0) return;

        foreach (var item in candidates)
        {
            try
            {
                var thumb = await DecodeThumbnailOffThreadAsync(item);
                if (thumb is not null) item.Thumbnail = thumb;
            }
            catch (Exception exception) { Debug.WriteLine(exception); }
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
        if (ConfirmDialogPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape) { ResolveConfirmDialog(false); e.Handled = true; }
            else if (e.Key == Key.Enter) { ResolveConfirmDialog(true); e.Handled = true; }
            return;
        }
        if (SnippetEditorPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape) { CloseSnippetEditor(); e.Handled = true; }
            else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; await SaveSnippetAsync(); }
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (QrCodeOverlay.Visibility == Visibility.Visible) { CloseQrOverlayAnimated(); }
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
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.K)
        {
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
            SearchBox.SelectAll();
            e.Handled = true; return;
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
            MotionEngine.SpinOnce(RefreshIconRotate, 360, 520);
            MotionEngine.JellyBounce(RefreshSummaryScale, squashX: 1.12, squashY: 0.88, stiffness: 520, damping: 16);
            await LoadFirstPageAsync(true);
            ShowToast("列表已刷新", "IconRefreshGeometry", "AccentBrush");
            return;
        }
        // Ctrl + 数字键：即使搜索框有内容也允许直接按当前视口编号粘贴对应条
        if (Keyboard.Modifiers == ModifierKeys.Control && TryResolveQuickKey(e.Key, out var quickKey))
        {
            e.Handled = true;
            await EnsureCurrentResultsAsync();
            if (ResolveQuickKeyItem(Items, quickKey) is { } quickTarget)
            {
                ClipList.SelectedItems.Clear();
                SelectedItem = quickTarget;
                await PasteSelectedAsync();
            }
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Delete && string.IsNullOrEmpty(SearchBox.Text)) { e.Handled = true; await DeleteSelectedAsync(); return; }
        if (e.Key == Key.Space && string.IsNullOrEmpty(SearchBox.Text) && SelectedItem is not null)
        {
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
            if (Items.Count == 0) return;
            StopScrollTicker();
            var nextIndex = e.Key == Key.Down
                ? Math.Min(ClipList.SelectedIndex + 1, Items.Count - 1)
                : Math.Max(ClipList.SelectedIndex - 1, 0);
            ClipList.SelectedItems.Clear();
            ClipList.SelectedIndex = nextIndex;
            if (ClipList.SelectedItem is not null)
            {
                ClipList.ScrollIntoView(ClipList.SelectedItem);
                EnsureScrollViewer();
                _targetScrollOffset = _clipScrollViewer?.VerticalOffset ?? -1;
            }
            UpdateViewportQuickKeys();
            return;
        }
        if (e.Key is Key.PageDown or Key.PageUp)
        {
            e.Handled = true;
            await EnsureCurrentResultsAsync();
            if (Items.Count == 0) return;
            StopScrollTicker();
            const int pageStep = 9;
            int newIndex = e.Key == Key.PageDown
                ? Math.Min(Math.Max(0, ClipList.SelectedIndex) + pageStep, Items.Count - 1)
                : Math.Max(Math.Max(0, ClipList.SelectedIndex) - pageStep, 0);
            ClipList.SelectedItems.Clear();
            ClipList.SelectedIndex = newIndex;
            if (ClipList.SelectedItem is not null)
            {
                ClipList.ScrollIntoView(ClipList.SelectedItem);
                EnsureScrollViewer();
                _targetScrollOffset = _clipScrollViewer?.VerticalOffset ?? -1;
            }
            UpdateViewportQuickKeys();
            return;
        }
        if (string.IsNullOrEmpty(SearchBox.Text) && TryResolveQuickKey(e.Key, out _)) e.Handled = true;
    }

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

    internal static ClipItem? ResolveQuickKeyItem(IReadOnlyList<ClipItem> items, int keyNumber)
    {
        if (keyNumber is < 1 or > 9 || items.Count == 0) return null;
        if (items.Any(item => item.ViewportQuickKey.HasValue))
        {
            return items.FirstOrDefault(item => item.ViewportQuickKey == keyNumber);
        }
        var fallbackIndex = keyNumber - 1;
        return fallbackIndex < items.Count ? items[fallbackIndex] : null;
    }

    public static int ComputeQuickKeyPageStart(int firstVisibleIndex, int totalCount, bool isAtBottom)
    {
        if (totalCount <= 0) return 0;
        firstVisibleIndex = Math.Clamp(firstVisibleIndex, 0, totalCount - 1);
        int pageStart = (firstVisibleIndex / 9) * 9;
        if (isAtBottom && pageStart + 9 < totalCount)
        {
            pageStart = ((totalCount - 1) / 9) * 9;
        }
        return pageStart;
    }

    private async Task RunCommandAsync(CommandItem command)
    {
        switch (command.Key)
        {
            case "recording": ToggleRecording(); ClearCommandMode(); break;
            case "refresh":
                ClearCommandMode();
                MotionEngine.SpinOnce(RefreshIconRotate, 360, 520);
                MotionEngine.JellyBounce(RefreshSummaryScale, squashX: 1.12, squashY: 0.88, stiffness: 520, damping: 16);
                await LoadFirstPageAsync(true);
                ShowToast("列表已刷新", "IconRefreshGeometry", "AccentBrush");
                break;
            case "new-snippet": ClearCommandMode(); OpenSnippetEditor(null); break;
            default:
                _filter = command.Key;
                SectionTitle = FilterTitle(command.Key);
                var previousIndex = _lastFilterIndex;
                SelectFilterChip(command.Key);
                var fromX = _lastFilterIndex >= previousIndex ? 26.0 : -26.0;
                ClearCommandMode();
                _pendingRowEntrance = false;
                await LoadFirstPageAsync(false);
                if (IsVisible && string.Equals(_filter, command.Key, StringComparison.Ordinal))
                {
                    MotionEngine.SpringSlideContent(ClipList, ClipListTranslate, fromX, durationMs: 250);
                }
                break;
        }
    }

    private void ClearCommandMode()
    {
        _suppressSearchRefresh = true;
        SearchText = string.Empty;
        SearchBox.Clear();
        _suppressSearchRefresh = false;
        SearchPlaceholder.Visibility = Visibility.Visible;
        ClearSearchButton.Visibility = Visibility.Collapsed;
        CommandPanel.Visibility = Visibility.Collapsed;
        SearchBox.Focus();
    }

    private void RecordingButton_Click(object sender, RoutedEventArgs e) => ToggleRecording();

    private void ToggleRecording()
    {
        _monitor.TogglePaused();
        OnPropertyChanged(nameof(RecordingText));
        OnPropertyChanged(nameof(RecordingColor));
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
    private void SettingsBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => CloseSettingsAnimated();
    private void PreviewBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => ClosePreviewAnimated();
    private void SnippetBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => CloseSnippetEditor();
    private void ConfirmDialogBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => ResolveConfirmDialog(false);
    private void Sheet_SwallowMouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private async void RefreshHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        CloseSettingsAnimated();
        MotionEngine.SpinOnce(RefreshIconRotate, 360, 520);
        await LoadFirstPageAsync(true);
        ShowToast("列表已刷新", "IconRefreshGeometry", "AccentBrush");
    }

    private async void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        var confirmed = await ShowConfirmDialogAsync(
            "清空非收藏历史",
            "将删除全部未收藏且未置顶的剪贴板历史。常用置顶、收藏和片段模板会保留，此操作无法撤销。",
            "确认清空");
        if (!confirmed) return;
        await _repository.ClearUnfavoritedAsync();
        _historyRevision++;
        CloseSettingsAnimated();
        await LoadFirstPageAsync(false);
        ShowToast("已清空非收藏历史", "IconCheckGeometry", "SuccessBrush");
    }

    private Task<bool> ShowConfirmDialogAsync(string title, string message, string okText = "确认")
    {
        _confirmCompletion?.TrySetResult(false);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirmCompletion = tcs;
        var token = ++_confirmOverlayToken;

        ConfirmDialogTitle.Text = title;
        ConfirmDialogMessage.Text = message;
        ConfirmDialogOkButton.Content = okText;
        ConfirmDialogPanel.Visibility = Visibility.Visible;
        MotionEngine.JellyPopIn(
            ConfirmDialogPanel,
            ConfirmDialogTranslate,
            ConfirmDialogScale,
            fromY: 26,
            fromScaleX: 0.86,
            fromScaleY: 0.80,
            stiffness: 430,
            damping: 19.5,
            initialScaleYVelocity: 1.6,
            onCompleted: () =>
            {
                if (token == _confirmOverlayToken) ConfirmDialogCancelButton.Focus();
            });
        return tcs.Task;
    }

    private void ConfirmDialogOkButton_Click(object sender, RoutedEventArgs e) => ResolveConfirmDialog(true);
    private void ConfirmDialogCancelButton_Click(object sender, RoutedEventArgs e) => ResolveConfirmDialog(false);

    private void ResolveConfirmDialog(bool result)
    {
        var tcs = _confirmCompletion;
        _confirmCompletion = null;
        if (ConfirmDialogPanel.Visibility == Visibility.Visible)
        {
            var token = ++_confirmOverlayToken;
            MotionEngine.SpringPopOut(
                ConfirmDialogPanel,
                ConfirmDialogTranslate,
                ConfirmDialogScale,
                toY: 10,
                toScale: 0.96,
                durationMs: 140,
                onCompleted: () =>
                {
                    if (token != _confirmOverlayToken) return;
                    ConfirmDialogPanel.Visibility = Visibility.Collapsed;
                    ConfirmDialogPanel.Opacity = 1.0;
                    ConfirmDialogTranslate.Y = 0;
                    ConfirmDialogScale.ScaleX = 1.0;
                    ConfirmDialogScale.ScaleY = 1.0;
                });
        }
        tcs?.TrySetResult(result);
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
            _settings.HistoryLimit = limit;
            OnPropertyChanged(nameof(HistoryLimit));
            _ = _repository.TrimAsync(limit);
        }
    }

    private void SettingsTab_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsChange || !IsLoaded || sender is not RadioButton { Tag: string page }) return;
        SelectSettingsPage(page, animate: true);
    }

    private void SettingsTabBar_SizeChanged(object sender, SizeChangedEventArgs e) => MoveSettingsTabIndicator(animate: false);

    private void MoveSettingsTabIndicator(bool animate)
    {
        var tab = SettingsTabBar.Children.OfType<RadioButton>().FirstOrDefault(candidate => candidate.IsChecked == true);
        if (tab is null || tab.ActualWidth <= 0 || !SettingsTabBar.IsAncestorOf(tab)) return;
        var x = tab.TransformToAncestor(SettingsTabBar).Transform(new System.Windows.Point(0, 0)).X;
        MotionEngine.JellyCapsuleSlide(
            SettingsTabIndicatorHost,
            SettingsTabIndicatorGeometry,
            x,
            tab.ActualWidth,
            trackHeight: 26.0,
            animate: animate && SettingsPanel.Visibility == Visibility.Visible && IsVisible);
    }

    private void AccentTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsChange || sender is not ComboBox { IsLoaded: true, SelectedItem: ComboBoxItem item }) return;
        _settings.AccentTheme = Convert.ToString(item.Tag) ?? "terracotta";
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
        MotionEngine.JellyBounce(ThemeToggleIconScale, squashX: 1.24, squashY: 0.78, stiffness: 520, damping: 16);
        switch (_settings.ThemeMode)
        {
            case "auto":
                _settings.ThemeMode = "light";
                ShowToast("已切换为：浅色模式", "IconSunGeometry", "AmberBrush");
                break;
            case "light":
                _settings.ThemeMode = "dark";
                ShowToast("已切换为：夜间深色模式", "IconMoonGeometry", "AccentBrush");
                break;
            default:
                _settings.ThemeMode = "auto";
                ShowToast("已切换为：自动模式 (按时区日夜/系统自适应)", "IconAutoThemeGeometry", "AccentBrush");
                break;
        }
        ApplyAppearanceSettings();
        SynchronizeSettingsControls();
    }

    private void PinWindowButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinnedOnTop = !_isPinnedOnTop;
        UpdatePinWindowState();
        MotionEngine.JellyBounce(PinWindowIconScale, squashX: 1.24, squashY: 0.78, stiffness: 520, damping: 16);
        if (_isPinnedOnTop)
        {
            ShowToast("已开启常驻置顶 (失去焦点不隐藏)", "IconPinGeometry", "AccentBrush");
        }
        else
        {
            ShowToast("已取消常驻置顶", "IconPinGeometry", "ToastTextBrush");
        }
    }

    private void UpdatePinWindowState()
    {
        if (PinWindowButton is null || PinWindowIcon is null) return;
        if (_isPinnedOnTop)
        {
            Topmost = true;
            PinWindowButton.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
            PinWindowButton.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
            PinWindowIcon.Style = (Style)FindResource("SvgFilledIcon");
            PinWindowIcon.Content = TryFindResource("IconPinFilledGeometry");
            PinWindowIcon.Foreground = System.Windows.Media.Brushes.White;
            PinWindowButton.ToolTip = "取消常驻置顶 (当前处于置顶状态，失去焦点不隐藏)";
        }
        else
        {
            PinWindowButton.ClearValue(Control.BackgroundProperty);
            PinWindowButton.ClearValue(Control.BorderBrushProperty);
            PinWindowIcon.Style = (Style)FindResource("SvgIcon");
            PinWindowIcon.Content = TryFindResource("IconPinGeometry");
            PinWindowIcon.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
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
        _settings.AccentTheme = "terracotta";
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

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (e.OriginalSource is DependencyObject source)
        {
            if (FindVisualParent<TextBox>(source) is not null || FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(source) is not null)
            {
                return;
            }
        }
        DragMove();
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_isPinnedOnTop) return;
        var elapsed = (DateTimeOffset.UtcNow - _lastShownAt).TotalMilliseconds;
        App.LogDebug($"Window_Deactivated called, elapsed={elapsed:F0}ms");
        if (elapsed < 450) return;
        if (!_keepVisibleForQa && !IsQaMode()
            && SettingsPanel.Visibility != Visibility.Visible
            && SnippetEditorPanel.Visibility != Visibility.Visible
            && ConfirmDialogPanel.Visibility != Visibility.Visible)
        {
            Dispatcher.BeginInvoke(() => HidePanel(false), DispatcherPriority.Background);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExiting) { e.Cancel = true; HidePanel(force: true); return; }
        _toastTimer?.Stop();
        _thumbnailDebounceTimer?.Stop();
        _themeAutoCheckTimer?.Stop();
        CancelIdleMemoryReclaim();
        if (_runtimeInitialized)
        {
            _pasteQueue?.Dispose();
            _pasteHud?.Close();
            if (_foregroundHook != IntPtr.Zero) { NativeMethods.UnhookWinEvent(_foregroundHook); _foregroundHook = IntPtr.Zero; }
            _ocr?.Dispose();
            NativeMethods.UnregisterHotKey(_windowHandle, HotkeyId);
            NativeMethods.RemoveClipboardFormatListener(_windowHandle);
            _windowSource?.RemoveHook(WindowMessageHook);
        }
        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        _trayIconHandle?.Dispose();
        _trayIconHandle = null;
        try { Directory.Delete(Path.Combine(Path.GetTempPath(), "DittoFlow", "DragCache"), recursive: true); } catch { }
    }

    private void HidePanel(bool force = false, bool immediate = false)
    {
        if (_isPinnedOnTop && !force) return;
        App.LogDebug("HidePanel called");
        SaveExcludedApps();
        _searchCancellation?.Cancel();
        _searchCancellation = null;
        _suppressSearchRefresh = true;
        SearchText = string.Empty;
        SearchBox.Clear();
        _suppressSearchRefresh = false;

        CloseAllOverlaysImmediate();
        StopScrollTicker();
        _thumbnailDebounceTimer?.Stop();
        _themeAutoCheckTimer?.Stop();

        if (!_isPinnedOnTop) Topmost = false;

        var animToken = ++_windowAnimToken;
        if (immediate || _isExiting || _keepVisibleForQa || !IsVisible)
        {
            PrimeRootForOpen();
            Hide();
            if (!_isExiting && !_keepVisibleForQa) ScheduleIdleMemoryReclaim(20);
            return;
        }

        MotionEngine.SpringPopOut(
            RootGlass,
            WindowTranslate,
            WindowScale,
            toY: 20,
            toScale: 0.88,
            durationMs: 145,
            onCompleted: () =>
            {
                if (animToken != _windowAnimToken || _isExiting) return;
                Hide();
                if (!_isPinnedOnTop) Topmost = false;
                PrimeRootForOpen();
                if (!_keepVisibleForQa) ScheduleIdleMemoryReclaim(20);
            });
    }

    private void ScheduleIdleMemoryReclaim(int delaySeconds)
    {
        if (_isExiting || _keepVisibleForQa) return;
        _idleMemoryTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(delaySeconds)
        };
        _idleMemoryTimer.Stop();
        _idleMemoryTimer.Tick -= OnIdleMemoryTimerTick;
        _idleMemoryTimer.Tick += OnIdleMemoryTimerTick;
        _idleMemoryTimer.Interval = TimeSpan.FromSeconds(Math.Max(1, delaySeconds));
        _idleMemoryTimer.Start();
    }

    private void CancelIdleMemoryReclaim()
    {
        _idleMemoryTimer?.Stop();
    }

    private void OnIdleMemoryTimerTick(object? sender, EventArgs e)
    {
        _idleMemoryTimer?.Stop();
        ReclaimIdleMemoryAsync();
    }

    private async void ReclaimIdleMemoryAsync()
    {
        if (IsVisible || _keepVisibleForQa || _isExiting || _isReclaimingIdleMemory || _isLoading) return;
        _isReclaimingIdleMemory = true;
        try
        {
            const int idleRetainRows = 24;
            if (Items.Count > idleRetainRows)
            {
                while (Items.Count > idleRetainRows)
                {
                    Items.RemoveAt(Items.Count - 1);
                }
                var last = Items[^1];
                _nextCursor = _totalCount > Items.Count
                    ? new ClipCursor(last.CreatedAt.ToUnixTimeMilliseconds(), last.Id, last.IsPinned)
                    : null;
                _quickKeysDirty = true;
            }

            for (var index = 9; index < Items.Count; index++)
            {
                Items[index].Thumbnail = null;
            }
            _loadingThumbnails.Clear();

            await Task.Run(async () =>
            {
                await _repository.ReleaseIdleMemoryAsync().ConfigureAwait(false);
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            });

            if (!IsVisible && !_keepVisibleForQa && !_isExiting)
            {
                NativeMethods.EmptyWorkingSet(Process.GetCurrentProcess().Handle);
            }
        }
        catch
        {
            // 空闲内存回收失败时保持常驻可用
        }
        finally
        {
            _isReclaimingIdleMemory = false;
        }
    }

    private void InitializeTrayIcon()
    {
        System.Drawing.Icon? icon = null;
        try
        {
            var resourceUri = new Uri("pack://application:,,,/Assets/DittoFlow.ico");
            var resource = System.Windows.Application.GetResourceStream(resourceUri);
            if (resource?.Stream is { } stream)
            {
                using (stream)
                {
                    icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
                }
                Icon = BitmapFrame.Create(resourceUri);
            }
        }
        catch { }

        if (icon is null && Environment.ProcessPath is { } path && File.Exists(path))
        {
            try
            {
                using var extracted = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (extracted is not null)
                {
                    icon = new System.Drawing.Icon(extracted, Forms.SystemInformation.SmallIconSize);
                    Icon ??= Imaging.CreateBitmapSourceFromHIcon(
                        extracted.Handle,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                }
            }
            catch { }
        }

        _trayIconHandle = icon;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 Ditto Flow", null, (_, _) => Dispatcher.Invoke(() => ShowPanel()));
        menu.Items.Add("暂停 / 恢复记录", null, (_, _) => Dispatcher.Invoke(ToggleRecording));
        menu.Items.Add("刷新历史", null, (_, _) => Dispatcher.Invoke(async () => await LoadFirstPageAsync(true)));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => Dispatcher.Invoke(ExitApplication));

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _trayIconHandle ?? System.Drawing.SystemIcons.Application,
            Visible = true,
            ContextMenuStrip = menu
        };
        UpdateTrayText();
        _notifyIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                Dispatcher.Invoke(() => ShowPanel());
            }
        };
        _notifyIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() => ShowPanel());
    }

    private void UpdateTrayText()
    {
        if (_notifyIcon is not null)
            _notifyIcon.Text = _monitor.IsPaused ? "Ditto Flow — 已暂停记录" : "Ditto Flow — 正在记录";
    }

    private void ExitApplication()
    {
        _isExiting = true;
        Close();
        System.Windows.Application.Current.Shutdown();
    }

    private void PositionBottomCenter()
    {
        var pointer = Forms.Cursor.Position;
        var screen = Forms.Screen.FromPoint(pointer);
        var area = screen.WorkingArea;
        var scale = VisualTreeHelper.GetDpi(this);
        var widthPx = (ActualWidth > 0 ? ActualWidth : Width) * scale.DpiScaleX;
        var heightPx = (ActualHeight > 0 ? ActualHeight : Height) * scale.DpiScaleY;
        var placement = CalculateBottomCenter(area, widthPx, heightPx, scale.DpiScaleX, scale.DpiScaleY, 22);
        Left = placement.Left;
        Top = placement.Top;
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
            var handle = NativeMethods.GetForegroundWindow();
            NativeMethods.GetWindowThreadProcessId(handle, out var processId);
            if (processId == 0 || processId == Environment.ProcessId) return new(string.Empty, string.Empty);
            using var process = Process.GetProcessById((int)processId);
            var processName = process.ProcessName;
            var label = processName switch
            {
                "msedge" => "Microsoft Edge",
                "chrome" => "Google Chrome",
                "Code" => "Visual Studio Code",
                "explorer" => "资源管理器",
                "WeChat" => "微信",
                "WINWORD" => "Microsoft Word",
                "EXCEL" => "Microsoft Excel",
                _ => processName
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

    private void InitializeThemeTimer()
    {
        _themeAutoCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _themeAutoCheckTimer.Tick += (_, _) => CheckAutoTheme();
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

    private readonly record struct AccentPalette(
        string Accent,
        string Hover,
        string Pressed,
        string Soft,
        string Border,
        string Text,
        string ItemHover,
        string ItemSelected,
        string DocIconBg,
        string BadgeActive,
        string BadgeActiveText);

    private static AccentPalette ResolveAccentPalette(string theme, bool isDark)
    {
        var key = (theme ?? "terracotta").Trim().ToLowerInvariant();
        return (key, isDark) switch
        {
            // Slate Blue
            ("blue", true) => new("#6B9BF2", "#87B0F7", "#4A7DE0", "#1F293B", "#3B5585", "#91B7FA", "#2B2E34", "#222A38", "#1F293B", "#4A7DE0", "#FFFFFF"),
            ("blue", false) => new("#3B6FD8", "#2F5EC0", "#244BA3", "#EBF1FC", "#B4CAF2", "#2C59B8", "#F4F6FA", "#EEF3FC", "#EBF1FC", "#EBF1FC", "#2C59B8"),
            // Sage Mint
            ("mint", true) => new("#54B896", "#6FC8AA", "#399A79", "#1D3029", "#346655", "#7AD1B3", "#292E2B", "#202C28", "#1D3029", "#399A79", "#FFFFFF"),
            ("mint", false) => new("#2D8A6B", "#247358", "#1B5B45", "#E7F4EF", "#A3D8C5", "#216E54", "#F2F6F3", "#ECF6F2", "#E7F4EF", "#E7F4EF", "#216E54"),
            // Plum Purple
            ("purple", true) => new("#A58AE6", "#B9A2EE", "#876BC9", "#2A2438", "#544478", "#BDA6F2", "#2D2B33", "#282433", "#2A2438", "#876BC9", "#FFFFFF"),
            ("purple", false) => new("#7C5CBF", "#6849AB", "#543894", "#F1ECFA", "#C8B6EA", "#6445A6", "#F5F3F8", "#F4F0FA", "#F1ECFA", "#F1ECFA", "#6445A6"),
            // Ochre Orange
            ("orange", true) => new("#E69F52", "#EFB271", "#C97A2B", "#36291A", "#785732", "#F2B979", "#302C27", "#2E2720", "#36291A", "#C97A2B", "#FFFFFF"),
            ("orange", false) => new("#C97A2B", "#B0661D", "#945314", "#FBF1E6", "#E7C199", "#A35E1B", "#F7F3EC", "#FAF3EA", "#FBF1E6", "#FBF1E6", "#A35E1B"),
            // Claude Terracotta (default)
            (_, true) => new("#E08667", "#EC9B7E", "#C66545", "#36231C", "#7C4836", "#F0A48A", "#2E2C28", "#2D2420", "#36231C", "#E08667", "#FFFFFF"),
            (_, false) => new("#D97757", "#C66545", "#B05336", "#FCEEE8", "#EBB49F", "#B85838", "#F5F2EA", "#FBF2EE", "#FCEEE8", "#FCEEE8", "#B85838")
        };
    }

    private void ApplyAppearanceSettings()
    {
        bool isDark = ShouldBeDarkMode(_settings.ThemeMode);
        _isDarkModeApplied = isDark;

        var accent = ResolveAccentPalette(_settings.AccentTheme, isDark);

        SetResourceColor("AccentBrush", accent.Accent);
        SetResourceColor("AccentHoverBrush", accent.Hover);
        SetResourceColor("AccentPressedBrush", accent.Pressed);
        SetResourceColor("AccentSoftBrush", accent.Soft);
        SetResourceColor("AccentBorderBrush", accent.Border);
        SetResourceColor("AccentTextBrush", "#FFFFFF");
        SetResourceColor("AccentGlowBrush", "#26" + accent.Accent[1..]);

        SetResourceColor("ItemHoverBrush", accent.ItemHover);
        SetResourceColor("ItemSelectedBrush", accent.ItemSelected);
        SetResourceColor("ItemBorderBrush", accent.Border);
        SetResourceColor("ItemIndicatorBrush", accent.Accent);
        SetResourceColor("TextDocIconBgBrush", accent.DocIconBg);
        SetResourceColor("NumberBadgeActiveBrush", accent.BadgeActive);
        SetResourceColor("NumberBadgeActiveTextBrush", accent.BadgeActiveText);
        SetResourceColor("ShortcutPillActiveBrush", accent.Soft);
        SetResourceColor("ShortcutPillActiveTextBrush", accent.Text);

        if (isDark)
        {
            // Warm Obsidian palette
            SetResourceColor("WindowBrush", "#1A1917");
            SetResourceColor("SurfaceBrush", "#23221F");
            SetResourceColor("SurfaceRaisedBrush", "#282623");
            SetResourceColor("SurfaceAltBrush", "#2C2A26");
            SetResourceColor("SurfaceHoverBrush", "#34312C");
            SetResourceColor("SurfacePressedBrush", "#3D3A34");
            SetResourceColor("BorderBrush", "#34322D");
            SetResourceColor("BorderStrongBrush", "#47443D");
            SetResourceColor("GlassChromeBrush", "#1A1917");
            SetResourceColor("GlassControlBrush", "#2C2A26");
            SetResourceColor("GlassControlHoverBrush", "#34312C");
            SetResourceColor("GlassControlActiveBrush", "#3D3A34");
            SetResourceColor("GlassLineBrush", "#34322D");
            SetResourceColor("GlassLineSubtleBrush", "#2C2A26");
            SetResourceColor("GlassLineDarkBrush", "#47443D");
            SetResourceColor("ContentBrush", "#1A1917");
            SetResourceColor("CardBackgroundBrush", "#23221F");
            SetResourceColor("CardBorderBrush", "#34322D");
            SetResourceColor("CardHoverBrush", "#2E2C28");
            SetResourceColor("SubtleSeparatorBrush", "#2C2A26");
            SetResourceColor("OverlayDimBrush", "#960E0D0B");
            SetResourceColor("OverlayScrimBrush", "#960E0D0B");
            SetResourceColor("ScrollThumbBrush", "#45F2EFE9");
            SetResourceColor("ScrollThumbHoverBrush", "#80F2EFE9");
            SetResourceColor("TextPrimaryBrush", "#F2EFE9");
            SetResourceColor("TextSecondaryBrush", "#A9A398");
            SetResourceColor("TextTertiaryBrush", "#78736A");
            SetResourceColor("TextPlaceholderBrush", "#78736A");
            SetResourceColor("ControlInactiveTrackBrush", "#3A3731");
            SetResourceColor("SearchBgBrush", "#23221F");
            SetResourceColor("FilterTrackBrush", "#272521");
            SetResourceColor("ActionBtnHoverBrush", "#38352F");
            SetResourceColor("ToastBgBrush", "#2A2824");
            SetResourceColor("ToastBorderBrush", "#47443D");
            SetResourceColor("ToastTextBrush", "#F2EFE9");
            SetResourceColor("NumberBadgeBrush", "#2C2A26");
            SetResourceColor("NumberBadgeTextBrush", "#A9A398");
            SetResourceColor("ShortcutPillBrush", "#2C2A26");
            SetResourceColor("ShortcutPillTextBrush", "#A9A398");

            SetResourceColor("SuccessBrush", "#52C490");
            SetResourceColor("SuccessSoftBrush", "#1E3328");
            SetResourceColor("AmberBrush", "#E5A94C");
            SetResourceColor("AmberSoftBrush", "#362B1A");
            SetResourceColor("DangerBrush", "#E87166");
            SetResourceColor("DangerHoverBrush", "#F2887E");
            SetResourceColor("DangerSoftBrush", "#3B211E");

            SetResourceColor("TagTextBgBrush", "#2E2C27");
            SetResourceColor("TagTextFgBrush", "#B5AFA4");
            SetResourceColor("TagCodeBgBrush", "#2A2738");
            SetResourceColor("TagCodeFgBrush", "#B6A9F0");
            SetResourceColor("TagLinkBgBrush", "#1F3132");
            SetResourceColor("TagLinkFgBrush", "#7AD0D4");
            SetResourceColor("TagImageBgBrush", "#35251F");
            SetResourceColor("TagImageFgBrush", "#EC997D");
            SetResourceColor("TagFileBgBrush", "#332B1D");
            SetResourceColor("TagFileFgBrush", "#E0B463");
            SetResourceColor("TagColorBgBrush", "#312538");
            SetResourceColor("TagColorFgBrush", "#D2A3ED");
            SetResourceColor("TagSnippetBgBrush", "#1F3128");
            SetResourceColor("TagSnippetFgBrush", "#75CFA3");
        }
        else
        {
            // Warm Alabaster palette
            SetResourceColor("WindowBrush", "#FAF9F5");
            SetResourceColor("SurfaceBrush", "#FFFFFF");
            SetResourceColor("SurfaceRaisedBrush", "#FFFFFF");
            SetResourceColor("SurfaceAltBrush", "#F3F1E8");
            SetResourceColor("SurfaceHoverBrush", "#EAE6DA");
            SetResourceColor("SurfacePressedBrush", "#E1DCD0");
            SetResourceColor("BorderBrush", "#E6E2D8");
            SetResourceColor("BorderStrongBrush", "#D4CFC2");
            SetResourceColor("GlassChromeBrush", "#FAF9F5");
            SetResourceColor("GlassControlBrush", "#F3F1E8");
            SetResourceColor("GlassControlHoverBrush", "#EAE6DA");
            SetResourceColor("GlassControlActiveBrush", "#E1DCD0");
            SetResourceColor("GlassLineBrush", "#E6E2D8");
            SetResourceColor("GlassLineSubtleBrush", "#EFECE3");
            SetResourceColor("GlassLineDarkBrush", "#D4CFC2");
            SetResourceColor("ContentBrush", "#FAF9F5");
            SetResourceColor("CardBackgroundBrush", "#FFFFFF");
            SetResourceColor("CardBorderBrush", "#E6E2D8");
            SetResourceColor("CardHoverBrush", "#F5F2EA");
            SetResourceColor("SubtleSeparatorBrush", "#EFECE3");
            SetResourceColor("OverlayDimBrush", "#521A1915");
            SetResourceColor("OverlayScrimBrush", "#521A1915");
            SetResourceColor("ScrollThumbBrush", "#401A1915");
            SetResourceColor("ScrollThumbHoverBrush", "#731A1915");
            SetResourceColor("TextPrimaryBrush", "#1A1915");
            SetResourceColor("TextSecondaryBrush", "#5F5B52");
            SetResourceColor("TextTertiaryBrush", "#8E897D");
            SetResourceColor("TextPlaceholderBrush", "#8E897D");
            SetResourceColor("ControlInactiveTrackBrush", "#E2DDD1");
            SetResourceColor("SearchBgBrush", "#FFFFFF");
            SetResourceColor("FilterTrackBrush", "#EFECE3");
            SetResourceColor("ActionBtnHoverBrush", "#EAE6DA");
            SetResourceColor("ToastBgBrush", "#1A1915");
            SetResourceColor("ToastBorderBrush", "#34322D");
            SetResourceColor("ToastTextBrush", "#FAF9F5");
            SetResourceColor("NumberBadgeBrush", "#EFECE3");
            SetResourceColor("NumberBadgeTextBrush", "#5F5B52");
            SetResourceColor("ShortcutPillBrush", "#EFECE3");
            SetResourceColor("ShortcutPillTextBrush", "#5F5B52");

            SetResourceColor("SuccessBrush", "#2E8B63");
            SetResourceColor("SuccessSoftBrush", "#E8F5EF");
            SetResourceColor("AmberBrush", "#C9821E");
            SetResourceColor("AmberSoftBrush", "#FBF2E2");
            SetResourceColor("DangerBrush", "#C94A3F");
            SetResourceColor("DangerHoverBrush", "#B03A30");
            SetResourceColor("DangerSoftBrush", "#FCECEB");

            SetResourceColor("TagTextBgBrush", "#EFECE3");
            SetResourceColor("TagTextFgBrush", "#5F5B52");
            SetResourceColor("TagCodeBgBrush", "#EAE8F5");
            SetResourceColor("TagCodeFgBrush", "#5648A6");
            SetResourceColor("TagLinkBgBrush", "#E5F2F2");
            SetResourceColor("TagLinkFgBrush", "#1F6E73");
            SetResourceColor("TagImageBgBrush", "#FBECE6");
            SetResourceColor("TagImageFgBrush", "#B55537");
            SetResourceColor("TagFileBgBrush", "#F7F0DF");
            SetResourceColor("TagFileFgBrush", "#8F611A");
            SetResourceColor("TagColorBgBrush", "#F3EBF7");
            SetResourceColor("TagColorFgBrush", "#7A4299");
            SetResourceColor("TagSnippetBgBrush", "#E7F3EC");
            SetResourceColor("TagSnippetFgBrush", "#23734E");
        }

        if (_windowHandle != IntPtr.Zero)
        {
            NativeMethods.SetWindowMatteAndCorners(_windowHandle, isDark);
        }

        RowHeight = ResolveRowHeight(_settings.ListDensity);
        OnPropertyChanged(nameof(RecordingColor));
        OnPropertyChanged(nameof(ThemeTooltip));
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

    internal static string GetThemeWindowColor(bool isDark) => isDark ? "#1A1917" : "#FAF9F5";

    internal static bool IsInteractiveType(Type type) =>
        typeof(System.Windows.Controls.Primitives.ButtonBase).IsAssignableFrom(type);

    internal static bool IsInteractiveElement(DependencyObject? obj) =>
        FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(obj) != null ||
        (obj is FrameworkElement fe && (fe.Cursor == System.Windows.Input.Cursors.Hand || fe.ContextMenu != null));

    internal static bool ShouldBeDarkMode(string mode)
    {
        if (string.Equals(mode, "dark", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(mode, "light", StringComparison.OrdinalIgnoreCase)) return false;

        var hour = DateTime.Now.Hour;
        bool isNightTime = hour >= 19 || hour < 7;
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
            var accentTag = string.Equals(_settings.AccentTheme, "default", StringComparison.OrdinalIgnoreCase)
                ? "terracotta"
                : _settings.AccentTheme;
            SelectComboItem(AccentThemeBox, accentTag);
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
        ShowToast("粘贴与识别设置已恢复默认", "IconCheckGeometry", "SuccessBrush");
    }

    private void ShowSettingsAnimated(string page = "general")
    {
        var token = ++_settingsOverlayToken;
        SynchronizeSettingsControls();
        SelectSettingsPage(page, animate: false);
        SettingsPanel.Visibility = Visibility.Visible;
        SettingsPanel.UpdateLayout();
        MoveSettingsTabIndicator(animate: false);
        MotionEngine.JellyPopIn(
            SettingsPanel,
            SettingsSheetTranslate,
            SettingsSheetScale,
            fromY: 26,
            fromScaleX: 0.86,
            fromScaleY: 0.80,
            stiffness: 430,
            damping: 19.5,
            initialScaleYVelocity: 1.6,
            onCompleted: () =>
            {
                if (token == _settingsOverlayToken) MoveSettingsTabIndicator(animate: false);
            });
    }

    private void CloseSettingsAnimated()
    {
        if (SettingsPanel.Visibility != Visibility.Visible) return;
        var token = ++_settingsOverlayToken;
        SaveExcludedApps();
        MotionEngine.SpringPopOut(
            SettingsPanel,
            SettingsSheetTranslate,
            SettingsSheetScale,
            toY: 10,
            toScale: 0.96,
            durationMs: 140,
            onCompleted: () =>
            {
                if (token != _settingsOverlayToken) return;
                SettingsPanel.Visibility = Visibility.Collapsed;
                SettingsPanel.Opacity = 1.0;
                SettingsSheetTranslate.Y = 0;
                SettingsSheetScale.ScaleX = 1.0;
                SettingsSheetScale.ScaleY = 1.0;
            });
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
            MotionEngine.SpringSlideContent(target.Content, target.Translate, targetIndex >= previousIndex ? 14.0 : -14.0, durationMs: 210);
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
        MoveSettingsTabIndicator(animate: animate && IsLoaded && IsVisible);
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
            var chips = FilterBar.Children.OfType<RadioButton>().ToList();
            for (var index = 0; index < chips.Count; index++)
            {
                var chip = chips[index];
                var match = string.Equals(Convert.ToString(chip.Tag), filter, StringComparison.Ordinal);
                chip.IsChecked = match;
                if (match) _lastFilterIndex = index;
            }
        }
        finally { _suppressFilterChange = false; }
        MoveFilterIndicator(animate: IsVisible);
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) return match;
            var descendant = FindVisualChild<T>(child);
            if (descendant is not null) return descendant;
        }
        return null;
    }

    private void InvalidateViewportQuickKeys() => _quickKeysDirty = true;

    private void UpdateViewportQuickKeys(bool force = false)
    {
        if (Items.Count == 0)
        {
            _lastQuickKeyPageStart = -1;
            _lastQuickKeyTotalCount = 0;
            _quickKeysDirty = false;
            return;
        }

        EnsureScrollViewer();
        int firstVisibleIndex = 0;
        bool isAtBottom = false;

        if (_clipScrollViewer is not null)
        {
            isAtBottom = _clipScrollViewer.ScrollableHeight > 1
                         && _clipScrollViewer.VerticalOffset >= _clipScrollViewer.ScrollableHeight - 1;

            if (_clipScrollViewer.VerticalOffset > 1)
            {
                for (int i = 0; i < Items.Count; i++)
                {
                    if (ClipList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container
                        || !container.IsVisible
                        || !_clipScrollViewer.IsAncestorOf(container))
                    {
                        continue;
                    }

                    var bottom = container.TransformToAncestor(_clipScrollViewer)
                        .Transform(new System.Windows.Point(0, container.ActualHeight)).Y;
                    if (bottom > container.ActualHeight / 2)
                    {
                        firstVisibleIndex = i;
                        break;
                    }
                }
            }
        }

        int pageStart = ComputeQuickKeyPageStart(firstVisibleIndex, Items.Count, isAtBottom);
        if (!force && !_quickKeysDirty && pageStart == _lastQuickKeyPageStart && Items.Count == _lastQuickKeyTotalCount)
        {
            return;
        }

        _lastQuickKeyPageStart = pageStart;
        _lastQuickKeyTotalCount = Items.Count;
        _quickKeysDirty = false;

        for (int i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            int? keyNum = i >= pageStart && i < pageStart + 9 ? i - pageStart + 1 : null;
            if (item.ViewportQuickKey != keyNum)
            {
                item.ViewportQuickKey = keyNum;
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
        InvalidateViewportQuickKeys();
        UpdateViewportQuickKeys();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
