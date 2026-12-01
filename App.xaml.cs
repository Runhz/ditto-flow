using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using DittoFlow.Services;

namespace DittoFlow;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showRegistration;
    private bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("windir")))
        {
            Environment.SetEnvironmentVariable(
                "windir",
                Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows",
                EnvironmentVariableTarget.Process);
        }

        // OCR 子进程：不创建窗口、不占单实例锁，处理完主进程发来的图片就退出
        if (e.Args.Length > 0 && e.Args[0] == OcrService.WorkerArgument)
        {
            Shutdown(OcrService.RunWorker());
            return;
        }

        base.OnStartup(e);
        // 常驻托盘程序：UI 线程上的偶发异常（如剪贴板被占用）只记录日志，不让整个进程退出
        DispatcherUnhandledException += (_, args) =>
        {
            LogDebug($"Unhandled UI exception: {args.Exception}");
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogDebug($"Unobserved task exception: {args.Exception}");
            args.SetObserved();
        };

        var selfTestIndex = Array.IndexOf(e.Args, "--self-test");
        if (selfTestIndex >= 0)
        {
            var outputPath = selfTestIndex + 1 < e.Args.Length
                ? e.Args[selfTestIndex + 1]
                : Path.Combine(Path.GetTempPath(), "ditto-flow-self-test.json");

            var exitCode = Task.Run(() => SelfTestRunner.RunAsync(outputPath)).GetAwaiter().GetResult();
            Shutdown(exitCode);
            return;
        }

        var clipboardProbeIndex = Array.IndexOf(e.Args, "--clipboard-probe");
        if (clipboardProbeIndex >= 0)
        {
            var outputPath = clipboardProbeIndex + 1 < e.Args.Length
                ? e.Args[clipboardProbeIndex + 1]
                : Path.Combine(Path.GetTempPath(), "ditto-flow-clipboard-probe.json");
            // 剪贴板读写需要 STA：在 UI 线程上跑完再退出
            _ = Dispatcher.BeginInvoke(async () =>
            {
                var exitCode = 1;
                try { exitCode = await ClipboardProbe.RunAsync(outputPath); }
                catch (Exception exception) { LogDebug($"Clipboard probe failed: {exception}"); }
                Shutdown(exitCode);
            });
            return;
        }

        var renderPreviewIndex = Array.IndexOf(e.Args, "--render-preview");
        if (renderPreviewIndex >= 0 && renderPreviewIndex + 1 < e.Args.Length)
        {
            var outputPath = e.Args[renderPreviewIndex + 1];
            var showSettings = e.Args.Contains("--preview-settings", StringComparer.OrdinalIgnoreCase);
            var showCustomSettings = e.Args.Contains("--preview-custom", StringComparer.OrdinalIgnoreCase);
            var showRulesSettings = e.Args.Contains("--preview-rules", StringComparer.OrdinalIgnoreCase);
            var showSnippetEditor = e.Args.Contains("--preview-snippet", StringComparer.OrdinalIgnoreCase);
            var settingsPage = showRulesSettings ? "rules" : showCustomSettings ? "custom" : "general";
            var showQuickLook = e.Args.Contains("--preview-quicklook", StringComparer.OrdinalIgnoreCase);
            var showQr = e.Args.Contains("--preview-qr", StringComparer.OrdinalIgnoreCase);
            var previewLight = e.Args.Contains("--preview-light", StringComparer.OrdinalIgnoreCase);
            var previewDark = e.Args.Contains("--preview-dark", StringComparer.OrdinalIgnoreCase);
            var filterIndex = Array.IndexOf(e.Args, "--preview-filter");
            var previewFilter = filterIndex >= 0 && filterIndex + 1 < e.Args.Length ? e.Args[filterIndex + 1] : null;
            var previewWindow = new MainWindow(keepVisibleForQa: true)
            {
                Left = -20000,
                Top = -20000,
                ShowActivated = false
            };
            if (previewLight) previewWindow.SetPreviewTheme("light");
            else if (previewDark) previewWindow.SetPreviewTheme("dark");
            MainWindow = previewWindow;
            previewWindow.Show();
            _ = Dispatcher.BeginInvoke(async () =>
            {
                var exitCode = 0;
                try
                {
                    await previewWindow.RenderPreviewAsync(outputPath, showSettings || showRulesSettings, settingsPage, showQuickLook, showQr, previewFilter, showSnippetEditor);
                }
                catch (Exception exception)
                {
                    exitCode = 1;
                    await File.WriteAllTextAsync(outputPath + ".error.txt", exception.ToString());
                }
                finally
                {
                    previewWindow.AllowPreviewExit();
                    previewWindow.Close();
                    Shutdown(exitCode);
                }
            }, System.Windows.Threading.DispatcherPriority.Loaded);
            return;
        }

        _singleInstanceMutex = new Mutex(true, @"Local\DittoFlow.Singleton", out var isFirstInstance);
        _ownsMutex = isFirstInstance;
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DittoFlow.Show");
        LogDebug($"OnStartup args: '{string.Join(" ", e.Args)}', isFirstInstance: {isFirstInstance}");

        if (!isFirstInstance)
        {
            LogDebug("Second instance: signaling _showEvent and shutting down.");
            NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
            _showEvent.Set();
            Shutdown();
            return;
        }

        var keepVisibleForQa = e.Args.Contains("--qa", StringComparer.OrdinalIgnoreCase);
        var startInBackground = e.Args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        var window = new MainWindow(keepVisibleForQa);
        MainWindow = window;
        window.InitializeRuntime();

        _showRegistration = ThreadPool.RegisterWaitForSingleObject(
            _showEvent,
            (_, _) => {
                LogDebug("_showRegistration event received, invoking window.ShowPanel()");
                Dispatcher.Invoke(() => window.ShowPanel());
            },
            null,
            Timeout.Infinite,
            false);

        if (!startInBackground || keepVisibleForQa)
        {
            window.ShowPanel();
            if (keepVisibleForQa)
            {
                var qaSearchIndex = Array.IndexOf(e.Args, "--qa-search");
                if (qaSearchIndex >= 0 && qaSearchIndex + 1 < e.Args.Length)
                {
                    window.SetQaSearch(e.Args[qaSearchIndex + 1]);
                }
                else if (e.Args.Contains("--qa-command", StringComparer.OrdinalIgnoreCase))
                {
                    window.SetQaSearch(">");
                }
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showRegistration?.Unregister(null);
        _showEvent?.Dispose();
        if (_singleInstanceMutex is not null)
        {
            if (_ownsMutex)
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            _singleInstanceMutex.Dispose();
        }
        base.OnExit(e);
    }

    private static readonly bool IsDebugLoggingEnabled =
        string.Equals(Environment.GetEnvironmentVariable("DITTOFLOW_DEBUG"), "1", StringComparison.Ordinal);
    private static readonly ConcurrentQueue<string> DebugLogQueue = new();
    private static readonly AutoResetEvent DebugLogSignal = new(false);
    private static int _debugWriterStarted;

    internal static void LogDebug(string message)
    {
        if (!IsDebugLoggingEnabled) return;
        try
        {
            DebugLogQueue.Enqueue($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}]: {message}\r\n");
            EnsureDebugWriterStarted();
            DebugLogSignal.Set();
        }
        catch { }
    }

    private static void EnsureDebugWriterStarted()
    {
        if (Interlocked.CompareExchange(ref _debugWriterStarted, 1, 0) != 0) return;
        var thread = new Thread(DrainDebugLogLoop)
        {
            Name = "DittoFlowDebugLogger",
            IsBackground = true
        };
        thread.Start();
    }

    private static void DrainDebugLogLoop()
    {
        var logPath = Path.Combine(Path.GetTempPath(), "ditto-flow-debug.log");
        var batch = new System.Text.StringBuilder();
        while (true)
        {
            DebugLogSignal.WaitOne(500);
            try
            {
                batch.Clear();
                while (DebugLogQueue.TryDequeue(out var line))
                {
                    batch.Append(line);
                }
                if (batch.Length == 0) continue;
                var info = new FileInfo(logPath);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                {
                    File.Move(logPath, logPath + ".old", overwrite: true);
                }
                File.AppendAllText(logPath, batch.ToString());
            }
            catch { }
        }
    }
}
