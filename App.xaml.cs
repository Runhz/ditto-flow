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

        base.OnStartup(e);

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

        var renderPreviewIndex = Array.IndexOf(e.Args, "--render-preview");
        if (renderPreviewIndex >= 0 && renderPreviewIndex + 1 < e.Args.Length)
        {
            var outputPath = e.Args[renderPreviewIndex + 1];
            var showSettings = e.Args.Contains("--preview-settings", StringComparer.OrdinalIgnoreCase);
            var showCustomSettings = e.Args.Contains("--preview-custom", StringComparer.OrdinalIgnoreCase);
            var previewWindow = new MainWindow(keepVisibleForQa: true)
            {
                Left = -20000,
                Top = -20000,
                ShowActivated = false
            };
            MainWindow = previewWindow;
            previewWindow.Show();
            _ = Dispatcher.BeginInvoke(async () =>
            {
                var exitCode = 0;
                try
                {
                    await previewWindow.RenderPreviewAsync(outputPath, showSettings, showCustomSettings);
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

        if (!isFirstInstance)
        {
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
            (_, _) => Dispatcher.Invoke(() => window.ShowPanel()),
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
}
