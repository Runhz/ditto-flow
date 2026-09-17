using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using DataFormats = System.Windows.DataFormats;
using DataObject = System.Windows.DataObject;
using TextDataFormat = System.Windows.TextDataFormat;

namespace DittoFlow.Services;

public sealed class ClipboardWriter
{
    private readonly ClipRepository _repository;
    private readonly ClipboardMonitor _monitor;

    public ClipboardWriter(ClipRepository repository, ClipboardMonitor monitor)
    {
        _repository = repository;
        _monitor = monitor;
    }

    public async Task PasteClipAsync(long clipId, IntPtr targetWindow)
    {
        var formats = await _repository.GetFormatsAsync(clipId);
        if (formats.Count == 0) return;
        var dataObject = new DataObject();
        foreach (var format in formats)
        {
            if (format.Format == DataFormats.UnicodeText
                || format.Format == DataFormats.Text
                || format.Format == DataFormats.Html
                || format.Format == DataFormats.Rtf)
            {
                dataObject.SetData(format.Format, Encoding.UTF8.GetString(format.Data));
            }
            else if (format.Format == DataFormats.FileDrop)
            {
                var files = JsonSerializer.Deserialize<string[]>(format.Data) ?? [];
                var collection = new StringCollection();
                collection.AddRange(files.Where(File.Exists).ToArray());
                if (collection.Count > 0) dataObject.SetFileDropList(collection);
            }
            else if (format.Format is "PNG" or "CF_DIB" || format.Format == DataFormats.Bitmap)
            {
                var bitmap = ImageCodec.DecodeBitmap(format.Data, format.Format == "CF_DIB");
                if (bitmap is not null) dataObject.SetImage(bitmap);
                if (format.Format == "PNG") dataObject.SetData("PNG", new MemoryStream(format.Data, false));
            }
        }
        if (!await SetClipboardAsync(() => System.Windows.Clipboard.SetDataObject(dataObject, false))) return;
        if (!await ActivateTargetAsync(targetWindow)) return;
        SendControlV();
    }

    public async Task PasteTextAsync(string text, IntPtr targetWindow)
    {
        if (string.IsNullOrEmpty(text)) return;
        var dataObject = new DataObject();
        dataObject.SetText(text, TextDataFormat.UnicodeText);
        if (!await SetClipboardAsync(() => System.Windows.Clipboard.SetDataObject(dataObject, false))) return;
        if (!await ActivateTargetAsync(targetWindow, 220)) return;
        SendControlV();
    }

    private static async Task<bool> ActivateTargetAsync(IntPtr targetWindow, int firstDelayMilliseconds = 120)
    {
        if (targetWindow == IntPtr.Zero) return false;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            RestoreTarget(targetWindow);
            await Task.Delay(attempt == 0 ? firstDelayMilliseconds : 60);
            if (NativeMethods.GetForegroundWindow() == targetWindow) return true;
        }
        return false;
    }

    private static void RestoreTarget(IntPtr targetWindow)
    {
        if (targetWindow == IntPtr.Zero) return;
        if (NativeMethods.IsIconic(targetWindow))
        {
            NativeMethods.ShowWindowAsync(targetWindow, NativeMethods.SwRestore);
        }
        var targetThread = NativeMethods.GetWindowThreadProcessId(targetWindow, out _);
        var currentThread = NativeMethods.GetCurrentThreadId();
        var attached = targetThread != 0
                       && targetThread != currentThread
                       && NativeMethods.AttachThreadInput(currentThread, targetThread, true);
        try
        {
            NativeMethods.BringWindowToTop(targetWindow);
            NativeMethods.SetForegroundWindow(targetWindow);
        }
        finally
        {
            if (attached) NativeMethods.AttachThreadInput(currentThread, targetThread, false);
        }
    }

    private static uint SendControlV()
    {
        var inputs = new[]
        {
            Keyboard(NativeMethods.VkControl, false),
            Keyboard((ushort)NativeMethods.VkV, false),
            Keyboard((ushort)NativeMethods.VkV, true),
            Keyboard(NativeMethods.VkControl, true)
        };
        var sent = NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.Input>());
        if (sent == 0)
        {
            System.Windows.Forms.SendKeys.SendWait("^v");
            return 1;
        }
        return sent;
    }

    private async Task<bool> SetClipboardAsync(Action write)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                write();
                _monitor.IgnoreCurrentClipboardUpdate();
                return true;
            }
            catch (COMException) when (attempt < 7)
            {
                await Task.Delay(40 * (attempt + 1));
            }
        }
        return false;
    }

    private static NativeMethods.Input Keyboard(ushort virtualKey, bool keyUp) => new()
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
