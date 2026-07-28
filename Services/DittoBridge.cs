using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;

namespace DittoFlow.Services;

public sealed class DittoBridge
{
    private const string FlowRegistryPath = @"HKEY_CURRENT_USER\Software\DittoFlow";
    private const string DittoRegistryPath = @"HKEY_CURRENT_USER\Software\Ditto";
    private readonly string _dittoExePath;
    private readonly string _databasePath;

    public DittoBridge(string dittoExePath, string databasePath)
    {
        _dittoExePath = dittoExePath;
        _databasePath = databasePath;
        IsRecordingPaused = Convert.ToInt32(
            Registry.GetValue(FlowRegistryPath, "RecordingPaused", 0)) == 1;
    }

    public bool IsRecordingPaused { get; private set; }

    public async Task PasteClipAsync(long clipId, IntPtr targetWindow)
    {
        EnsureEngineRunningAndHidden();
        RestoreTarget(targetWindow);
        await Task.Delay(90);
        StartDitto($"/Paste:{clipId}");
    }

    public async Task PasteTextAsync(string text, IntPtr targetWindow)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        System.Windows.Clipboard.SetText(text, System.Windows.TextDataFormat.UnicodeText);
        RestoreTarget(targetWindow);
        await Task.Delay(90);
        SendControlV();
    }

    public void ToggleRecording()
    {
        EnsureEngineRunningAndHidden();
        IsRecordingPaused = !IsRecordingPaused;
        Registry.SetValue(
            FlowRegistryPath,
            "RecordingPaused",
            IsRecordingPaused ? 1 : 0,
            RegistryValueKind.DWord);
        StartDitto(IsRecordingPaused ? "/Disconnect" : "/Connect");
    }

    public void EnsureEngineRunningAndHidden()
    {
        Registry.SetValue(
            DittoRegistryPath,
            "DBPath3",
            _databasePath,
            RegistryValueKind.String);
        Registry.SetValue(
            DittoRegistryPath,
            "ShowIconInSystemTray",
            0,
            RegistryValueKind.DWord);
        Registry.SetValue(
            DittoRegistryPath,
            "ConnectedToClipboard",
            IsRecordingPaused ? 0 : 1,
            RegistryValueKind.DWord);

        var process = FindEngineProcess();
        if (process is null)
        {
            process = StartDitto(string.Empty);
            try
            {
                process?.WaitForInputIdle(5000);
            }
            catch
            {
                // The engine can still initialize without exposing an input-idle state.
            }
        }

        if (process is null)
        {
            return;
        }

        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (HideNativeTrayIcon(process.Id))
            {
                return;
            }

            Thread.Sleep(100);
        }
    }

    public void RestartEngine()
    {
        var processes = FindEngineProcesses().ToArray();
        if (processes.Length > 0)
        {
            StartDitto("/Exit");
            foreach (var process in processes)
            {
                try
                {
                    if (!process.WaitForExit(5000))
                    {
                        process.Kill();
                        process.WaitForExit(3000);
                    }
                }
                catch
                {
                    // A process may exit between enumeration and shutdown.
                }
            }
        }

        EnsureEngineRunningAndHidden();
        StartDitto(IsRecordingPaused ? "/Disconnect" : "/Connect");
    }

    private Process? StartDitto(string arguments)
    {
        return Process.Start(new ProcessStartInfo
        {
            FileName = _dittoExePath,
            Arguments = arguments,
            UseShellExecute = true
        });
    }

    private static void RestoreTarget(IntPtr targetWindow)
    {
        if (targetWindow == IntPtr.Zero)
        {
            return;
        }

        if (NativeMethods.IsIconic(targetWindow))
        {
            NativeMethods.ShowWindowAsync(targetWindow, NativeMethods.SwRestore);
        }
        NativeMethods.SetForegroundWindow(targetWindow);
    }

    private Process? FindEngineProcess() => FindEngineProcesses().FirstOrDefault();

    private IEnumerable<Process> FindEngineProcesses()
    {
        foreach (var process in Process.GetProcessesByName("Ditto"))
        {
            string? processPath = null;
            try
            {
                processPath = process.MainModule?.FileName;
            }
            catch
            {
                // Access can race with process shutdown.
            }

            if (string.Equals(
                    processPath,
                    _dittoExePath,
                    StringComparison.OrdinalIgnoreCase))
            {
                yield return process;
            }
            else
            {
                process.Dispose();
            }
        }
    }

    private static bool HideNativeTrayIcon(int processId)
    {
        var posted = false;
        NativeMethods.EnumWindows((window, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(window, out var windowProcessId);
            if (windowProcessId == processId)
            {
                posted |= NativeMethods.PostMessage(
                    window,
                    NativeMethods.WmShowDittoTrayIcon,
                    IntPtr.Zero,
                    IntPtr.Zero);
            }

            return true;
        }, IntPtr.Zero);
        return posted;
    }

    private static void SendControlV()
    {
        var inputs = new[]
        {
            Keyboard(NativeMethods.VkControl, false),
            Keyboard((ushort)NativeMethods.VkV, false),
            Keyboard((ushort)NativeMethods.VkV, true),
            Keyboard(NativeMethods.VkControl, true)
        };
        NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.Input>());
    }

    private static NativeMethods.Input Keyboard(ushort virtualKey, bool keyUp) =>
        new()
        {
            Type = NativeMethods.InputKeyboard,
            Union = new NativeMethods.InputUnion
            {
                Keyboard = new NativeMethods.KeyboardInput
                {
                    VirtualKey = virtualKey,
                    Flags = keyUp ? NativeMethods.KeyeventfKeyup : 0
                }
            }
        };
}
