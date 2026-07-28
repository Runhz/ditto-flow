using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DittoFlow.Models;
using DittoFlow.Services;
using Forms = System.Windows.Forms;

namespace DittoFlow;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private const int HotkeyId = 0xD177;
    private readonly bool _keepVisibleForQa;
    private readonly DittoRepository _repository;
    private readonly DittoBridge _bridge;
    private readonly DispatcherTimer _refreshTimer;
    private HwndSource? _windowSource;
    private Forms.NotifyIcon? _notifyIcon;
    private CancellationTokenSource? _searchCancellation;
    private IntPtr _windowHandle;
    private IntPtr _previousForeground;
    private bool _runtimeInitialized;
    private bool _isExiting;
    private bool _suppressSearchRefresh;
    private int _loadRequestVersion;
    private string? _loadedSearch;
    private string? _loadedFilter;
    private string _searchText = string.Empty;
    private string _filter = "all";
    private string _sectionTitle = "最近";
    private string _resultSummary = "读取中…";
    private string _hotkeyLabel = "Ctrl + B";
    private ClipItem? _selectedItem;

    public MainWindow(bool keepVisibleForQa)
    {
        _keepVisibleForQa = keepVisibleForQa;
        _repository = new DittoRepository();
        _bridge = new DittoBridge(_repository.DittoExePath, _repository.DatabasePath);
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _refreshTimer.Tick += async (_, _) =>
        {
            if (IsVisible && string.IsNullOrWhiteSpace(SearchText))
            {
                await LoadItemsAsync(false);
            }
        };

        Commands =
        [
            new("显示全部", "清除筛选", "\uE8A9", "all"),
            new("只看文本", "type:text", "\uE8D2", "text"),
            new("只看图片", "type:image", "\uEB9F", "image"),
            new("只看文件", "type:file", "\uE8A5", "file"),
            new("只看收藏", "is:favorite", "\uE718", "favorite"),
            new("暂停 / 恢复记录", "Ctrl+Space", "\uE83D", "recording"),
            new("重新启动剪贴引擎", "后台修复", "\uE777", "restart-engine")
        ];

        InitializeComponent();
        DataContext = this;
    }

    public ObservableCollection<ClipItem> Items { get; } = [];
    public ObservableCollection<CommandItem> Commands { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText == value) return;
            _searchText = value;
            OnPropertyChanged();
        }
    }

    public string SectionTitle
    {
        get => _sectionTitle;
        private set
        {
            _sectionTitle = value;
            OnPropertyChanged();
        }
    }

    public string ResultSummary
    {
        get => _resultSummary;
        private set
        {
            _resultSummary = value;
            OnPropertyChanged();
        }
    }

    public string HotkeyLabel
    {
        get => _hotkeyLabel;
        private set
        {
            _hotkeyLabel = value;
            OnPropertyChanged();
        }
    }

    public string DatabasePath => _repository.DatabasePath;

    public string RecordingText => _bridge.IsRecordingPaused ? "已暂停记录" : "暂停记录";
    public string RecordingIcon => _bridge.IsRecordingPaused ? "\uE768" : "\uE83D";
    public System.Windows.Media.Brush RecordingColor => new SolidColorBrush(
        (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
            _bridge.IsRecordingPaused ? "#FF453A" : "#0A84FF"));

    public ClipItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (ReferenceEquals(_selectedItem, value)) return;
            _selectedItem = value;
            OnPropertyChanged();
        }
    }

    public void InitializeRuntime()
    {
        if (_runtimeInitialized)
        {
            return;
        }

        var helper = new WindowInteropHelper(this);
        _windowHandle = helper.EnsureHandle();
        _windowSource = HwndSource.FromHwnd(_windowHandle);
        _windowSource.AddHook(WindowMessageHook);
        NativeMethods.AddClipboardFormatListener(_windowHandle);

        if (NativeMethods.RegisterHotKey(_windowHandle, HotkeyId, NativeMethods.ModControl, NativeMethods.VkB))
        {
            HotkeyLabel = "Ctrl + B";
        }
        else if (NativeMethods.RegisterHotKey(
                     _windowHandle,
                     HotkeyId,
                     NativeMethods.ModControl | NativeMethods.ModShift,
                     NativeMethods.VkV))
        {
            HotkeyLabel = "Ctrl + Shift + V";
        }
        else
        {
            HotkeyLabel = "启动图标打开";
        }

        InitializeTrayIcon();
        _ = Task.Run(_bridge.EnsureEngineRunningAndHidden);
        _refreshTimer.Start();
        _runtimeInitialized = true;
        _ = LoadItemsAsync(false);
    }

    public async void ShowPanel()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground != IntPtr.Zero && foreground != _windowHandle)
        {
            _previousForeground = foreground;
        }

        PositionNearPointer();
        if (!IsVisible)
        {
            Show();
        }

        WindowState = WindowState.Normal;
        Activate();
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
        await LoadItemsAsync(true);
    }

    public void SetQaSearch(string value)
    {
        SearchText = value;
        SearchBox.Text = value;
        SearchBox.CaretIndex = value.Length;
    }

    private async Task LoadItemsAsync(bool preserveSelection)
    {
        var requestVersion = ++_loadRequestVersion;
        var filter = _filter;
        var query = SearchText.StartsWith('>') ? string.Empty : SearchText;
        try
        {
            var selectedId = preserveSelection ? SelectedItem?.Id : null;
            var items = await _repository.GetClipsAsync(query, filter, 80);
            if (requestVersion != _loadRequestVersion)
            {
                return;
            }

            Items.Clear();
            foreach (var item in items)
            {
                item.RowNumber = Items.Count + 1;
                Items.Add(item);
            }

            SelectedItem = selectedId is null
                ? Items.FirstOrDefault()
                : Items.FirstOrDefault(item => item.Id == selectedId) ?? Items.FirstOrDefault();
            _loadedSearch = query;
            _loadedFilter = filter;
            ResultSummary = $"{Items.Count} 项";
            EmptyState.Visibility = Items.Count == 0 && CommandPanel.Visibility != Visibility.Visible
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        catch (Exception exception)
        {
            if (requestVersion != _loadRequestVersion)
            {
                return;
            }

            ResultSummary = "读取失败";
            EmptyState.Visibility = Visibility.Visible;
            Debug.WriteLine(exception);
        }
    }

    private async Task EnsureCurrentResultsAsync()
    {
        var query = SearchText.StartsWith('>') ? string.Empty : SearchText;
        if (string.Equals(_loadedSearch, query, StringComparison.Ordinal)
            && string.Equals(_loadedFilter, _filter, StringComparison.Ordinal))
        {
            return;
        }

        _searchCancellation?.Cancel();
        await LoadItemsAsync(false);
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == NativeMethods.WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            ShowPanel();
            handled = true;
        }
        else if (message == NativeMethods.WmClipboardUpdate)
        {
            var source = GetForegroundProcessLabel();
            _ = _repository.RecordSourceForLatestClipAsync(source);
            if (IsVisible)
            {
                _ = LoadItemsAsync(false);
            }
        }

        return IntPtr.Zero;
    }

    private async void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        var commandMode = SearchBox.Text.StartsWith('>');
        CommandPanel.Visibility = commandMode ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Collapsed;
        if (_suppressSearchRefresh)
        {
            return;
        }

        _searchCancellation?.Cancel();
        if (commandMode)
        {
            CommandList.SelectedIndex = 0;
            return;
        }

        SelectedItem = null;
        _searchCancellation = new CancellationTokenSource();
        try
        {
            await Task.Delay(140, _searchCancellation.Token);
            await LoadItemsAsync(false);
        }
        catch (OperationCanceledException)
        {
            // A newer search request replaced this one.
        }
    }

    private void SearchBox_FocusChanged(object sender, RoutedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void PasteButton_Click(object sender, RoutedEventArgs e) => await PasteSelectedAsync();

    private async void CleanFormatButton_Click(object sender, RoutedEventArgs e) =>
        await PasteTransformedAsync(TextTransforms.CleanWhitespace);

    private async void MergeWhitespaceButton_Click(object sender, RoutedEventArgs e) =>
        await PasteTransformedAsync(TextTransforms.MergeWhitespace);

    private async void ToggleCaseButton_Click(object sender, RoutedEventArgs e) =>
        await PasteTransformedAsync(TextTransforms.ToggleCase);

    private async Task PasteSelectedAsync()
    {
        var selected = SelectedItem;
        if (selected is null)
        {
            return;
        }

        HidePanel();
        await _bridge.PasteClipAsync(selected.Id, _previousForeground);
    }

    private async Task PasteTransformedAsync(Func<string, string> transform)
    {
        var selected = SelectedItem;
        if (selected is null || !selected.IsTransformable || string.IsNullOrWhiteSpace(selected.Text))
        {
            return;
        }

        var transformed = transform(selected.Text);
        HidePanel();
        await _bridge.PasteTextAsync(transformed, _previousForeground);
    }

    private async void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ClipItem item })
        {
            return;
        }

        await ToggleFavoriteAsync(item);
    }

    private async Task ToggleFavoriteAsync(ClipItem item)
    {
        item.IsFavorite = !item.IsFavorite;
        await _repository.SetFavoriteAsync(item.Id, item.IsFavorite);
        if (_filter == "favorite" && !item.IsFavorite)
        {
            await LoadItemsAsync(false);
        }
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { ContextMenu: { } menu } button)
        {
            return;
        }

        var transformable = SelectedItem?.IsTransformable == true;
        foreach (var item in menu.Items.OfType<System.Windows.Controls.MenuItem>().Take(3))
        {
            item.IsEnabled = transformable;
        }

        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void FavoriteSelectedMenu_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item is null)
        {
            return;
        }

        await ToggleFavoriteAsync(item);
    }

    private async void ClipList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source
            || System.Windows.Controls.ItemsControl.ContainerFromElement(ClipList, source)
                is not System.Windows.Controls.ListViewItem { DataContext: ClipItem item })
        {
            return;
        }

        SelectedItem = item;
        await PasteSelectedAsync();
    }

    private void ClipList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (SelectedItem is not null)
        {
            ClipList.ScrollIntoView(SelectedItem);
        }
    }

    private async void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (SettingsPanel.Visibility == Visibility.Visible)
            {
                SettingsPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                HidePanel();
            }

            e.Handled = true;
            return;
        }

        if (SettingsPanel.Visibility == Visibility.Visible)
        {
            return;
        }

        if (CommandPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Down)
            {
                CommandList.SelectedIndex = Math.Min(CommandList.SelectedIndex + 1, Commands.Count - 1);
                CommandList.ScrollIntoView(CommandList.SelectedItem);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Up)
            {
                CommandList.SelectedIndex = Math.Max(CommandList.SelectedIndex - 1, 0);
                CommandList.ScrollIntoView(CommandList.SelectedItem);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Enter && CommandList.SelectedItem is CommandItem command)
            {
                await RunCommandAsync(command);
                e.Handled = true;
                return;
            }
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Space)
        {
            ToggleRecording();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.P)
        {
            await EnsureCurrentResultsAsync();
            if (SelectedItem is not null)
            {
                await ToggleFavoriteAsync(SelectedItem);
            }
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (e.Key == Key.F)
            {
                await EnsureCurrentResultsAsync();
                await PasteTransformedAsync(TextTransforms.CleanWhitespace);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.M)
            {
                await EnsureCurrentResultsAsync();
                await PasteTransformedAsync(TextTransforms.MergeWhitespace);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.U)
            {
                await EnsureCurrentResultsAsync();
                await PasteTransformedAsync(TextTransforms.ToggleCase);
                e.Handled = true;
                return;
            }
        }

        if (Keyboard.Modifiers == ModifierKeys.None)
        {
            if (e.Key == Key.Enter)
            {
                await EnsureCurrentResultsAsync();
                await PasteSelectedAsync();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Down)
            {
                await EnsureCurrentResultsAsync();
                ClipList.SelectedIndex = Math.Min(ClipList.SelectedIndex + 1, Items.Count - 1);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Up)
            {
                await EnsureCurrentResultsAsync();
                ClipList.SelectedIndex = Math.Max(ClipList.SelectedIndex - 1, 0);
                e.Handled = true;
                return;
            }

            var index = e.Key switch
            {
                >= Key.D1 and <= Key.D9 => e.Key - Key.D1,
                >= Key.NumPad1 and <= Key.NumPad9 => e.Key - Key.NumPad1,
                _ => -1
            };
            if (index >= 0)
            {
                await EnsureCurrentResultsAsync();
                if (index < Items.Count)
                {
                    SelectedItem = Items[index];
                    await PasteSelectedAsync();
                }
                e.Handled = true;
            }
        }
    }

    private async Task RunCommandAsync(CommandItem command)
    {
        switch (command.Key)
        {
            case "recording":
                ToggleRecording();
                ClearCommandMode();
                break;
            case "restart-engine":
                await Task.Run(_bridge.RestartEngine);
                ClearCommandMode();
                break;
            default:
                _filter = command.Key;
                SectionTitle = command.Key switch
                {
                    "text" => "文本",
                    "image" => "图片",
                    "file" => "文件",
                    "favorite" => "收藏",
                    _ => "最近"
                };
                ClearCommandMode();
                await LoadItemsAsync(false);
                break;
        }
    }

    private void ClearCommandMode()
    {
        _suppressSearchRefresh = true;
        SearchText = string.Empty;
        SearchBox.Clear();
        _suppressSearchRefresh = false;
        CommandPanel.Visibility = Visibility.Collapsed;
        SearchBox.Focus();
    }

    private void RecordingButton_Click(object sender, RoutedEventArgs e) => ToggleRecording();

    private void ToggleRecording()
    {
        _bridge.ToggleRecording();
        OnPropertyChanged(nameof(RecordingText));
        OnPropertyChanged(nameof(RecordingIcon));
        OnPropertyChanged(nameof(RecordingColor));
        if (_notifyIcon is not null)
        {
            _notifyIcon.Text = _bridge.IsRecordingPaused
                ? "Ditto Flow — 已暂停记录"
                : "Ditto Flow — 正在记录";
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = SettingsPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void CloseSettingsButton_Click(object sender, RoutedEventArgs e) =>
        SettingsPanel.Visibility = Visibility.Collapsed;

    private async void RestartEngineButton_Click(object sender, RoutedEventArgs e)
    {
        await Task.Run(_bridge.RestartEngine);
        SettingsPanel.Visibility = Visibility.Collapsed;
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.TextBox)
        {
            DragMove();
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (!_keepVisibleForQa
            && !Environment.GetCommandLineArgs().Contains("--qa", StringComparer.OrdinalIgnoreCase)
            && SettingsPanel.Visibility != Visibility.Visible)
        {
            Dispatcher.BeginInvoke(HidePanel, DispatcherPriority.Background);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExiting)
        {
            e.Cancel = true;
            HidePanel();
            return;
        }

        if (_runtimeInitialized)
        {
            NativeMethods.UnregisterHotKey(_windowHandle, HotkeyId);
            NativeMethods.RemoveClipboardFormatListener(_windowHandle);
            _windowSource?.RemoveHook(WindowMessageHook);
        }
        _notifyIcon?.Dispose();
    }

    private void HidePanel()
    {
        _searchCancellation?.Cancel();
        _suppressSearchRefresh = true;
        SearchText = string.Empty;
        SearchBox.Clear();
        _suppressSearchRefresh = false;
        SettingsPanel.Visibility = Visibility.Collapsed;
        CommandPanel.Visibility = Visibility.Collapsed;
        Hide();
        SelectedItem = Items.FirstOrDefault();
    }

    private void InitializeTrayIcon()
    {
        var icon = System.Drawing.Icon.ExtractAssociatedIcon(_repository.DittoExePath)
                   ?? System.Drawing.SystemIcons.Application;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 Ditto Flow", null, (_, _) => Dispatcher.Invoke(ShowPanel));
        menu.Items.Add("暂停 / 恢复记录", null, (_, _) => Dispatcher.Invoke(ToggleRecording));
        menu.Items.Add("重新启动剪贴引擎", null, (_, _) => Task.Run(_bridge.RestartEngine));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => Dispatcher.Invoke(ExitApplication));

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = _bridge.IsRecordingPaused
                ? "Ditto Flow — 已暂停记录"
                : "Ditto Flow — 正在记录",
            Icon = icon,
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowPanel);
    }

    private void ExitApplication()
    {
        _isExiting = true;
        Close();
        System.Windows.Application.Current.Shutdown();
    }

    private void PositionNearPointer()
    {
        var pointer = Forms.Cursor.Position;
        var screen = Forms.Screen.FromPoint(pointer);
        var area = screen.WorkingArea;
        var scale = VisualTreeHelper.GetDpi(this);
        var widthPx = (ActualWidth > 0 ? ActualWidth : Width) * scale.DpiScaleX;
        var heightPx = (ActualHeight > 0 ? ActualHeight : Height) * scale.DpiScaleY;
        var xPx = pointer.X - widthPx / 2;
        var yPx = pointer.Y - heightPx / 3;
        xPx = Math.Clamp(xPx, area.Left + 12, area.Right - widthPx - 12);
        yPx = Math.Clamp(yPx, area.Top + 12, area.Bottom - heightPx - 12);
        Left = xPx / scale.DpiScaleX;
        Top = yPx / scale.DpiScaleY;
    }

    private string GetForegroundProcessLabel()
    {
        try
        {
            var handle = NativeMethods.GetForegroundWindow();
            NativeMethods.GetWindowThreadProcessId(handle, out var processId);
            if (processId == 0 || processId == Environment.ProcessId)
            {
                return string.Empty;
            }

            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName switch
            {
                "msedge" => "Microsoft Edge",
                "chrome" => "Google Chrome",
                "Code" => "Visual Studio Code",
                "explorer" => "资源管理器",
                "WeChat" => "微信",
                "WINWORD" => "Microsoft Word",
                "EXCEL" => "Microsoft Excel",
                _ => process.ProcessName
            };
        }
        catch
        {
            return string.Empty;
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
