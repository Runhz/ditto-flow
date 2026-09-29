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
    public const string InternalClipboardMarker = "DittoFlow_Internal_Source";
    private readonly ClipRepository _repository;
    private readonly ClipboardMonitor _monitor;

    /// <summary>剪贴板所有者窗口。OpenClipboard(NULL) 后 EmptyClipboard 会把所有者置空，官方文档说明此时 SetClipboardData 可能失败。</summary>
    public IntPtr OwnerWindow { get; set; }

    public ClipboardWriter(ClipRepository repository, ClipboardMonitor monitor)
    {
        _repository = repository;
        _monitor = monitor;
    }

    public async Task<DataObject?> BuildDataObjectAsync(long clipId)
    {
        var formats = await _repository.GetFormatsAsync(clipId);
        if (formats.Count == 0) return null;
        var dataObject = new DataObject();
        dataObject.SetData(InternalClipboardMarker, "1");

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
                // 解码与转码在线程池完成（位图已冻结，可跨线程），DataObject 仍在调用线程组装
                var isDib = format.Format == "CF_DIB";
                var (bitmap, dibBytes, encodedPng) = await Task.Run(() =>
                {
                    var decoded = ImageCodec.DecodeBitmap(format.Data, isDib);
                    if (decoded is null) return ((System.Windows.Media.Imaging.BitmapSource?)null, Array.Empty<byte>(), (byte[]?)null);
                    return (decoded, ImageCodec.CreateDibBytes(decoded), format.Format == "PNG" ? null : ImageCodec.EncodePng(decoded));
                });
                if (bitmap is not null)
                {
                    dataObject.SetImage(bitmap);
                    if (dibBytes.Length > 0)
                    {
                        dataObject.SetData(DataFormats.Dib, new MemoryStream(dibBytes));
                        dataObject.SetData("DeviceIndependentBitmap", new MemoryStream(dibBytes));
                    }
                }
                var pngBytes = format.Format == "PNG" ? format.Data : encodedPng;
                if (pngBytes is not null)
                {
                    dataObject.SetData("PNG", new MemoryStream(pngBytes));
                }
            }
        }
        return dataObject;
    }

    public async Task<DataObject?> BuildFileDataObjectAsync(long clipId)
    {
        var dataObject = await BuildDataObjectAsync(clipId);
        if (dataObject is null) return null;
        var imgData = await _repository.GetImageDataAsync(clipId);
        if (imgData is not null)
        {
            var pngBytes = imgData.Format == "CF_DIB" ? ImageCodec.CreatePngFromDib(imgData.Data) : imgData.Data;
            if (pngBytes.Length > 0)
            {
                var cacheDir = Path.Combine(Path.GetTempPath(), "DittoFlow", "Cache");
                Directory.CreateDirectory(cacheDir);
                var tempFile = Path.Combine(cacheDir, $"clip_{clipId}.png");
                await File.WriteAllBytesAsync(tempFile, pngBytes);
                var fileDropList = new StringCollection { tempFile };
                dataObject.SetFileDropList(fileDropList);
            }
        }
        return dataObject;
    }

    public async Task<bool> CopyAsFileAsync(long clipId)
    {
        var dataObject = await BuildFileDataObjectAsync(clipId);
        if (dataObject is null) return false;
        return await SetClipboardAsync(() => System.Windows.Clipboard.SetDataObject(dataObject, true));
    }

    public async Task<bool> WriteClipToClipboardAsync(long clipId)
    {
        var formats = await _repository.GetFormatsAsync(clipId);
        if (formats.Count == 0) return false;

        var pngEntry = formats.FirstOrDefault(f => f.Format == "PNG");
        var dibEntry = formats.FirstOrDefault(f => f.Format is "CF_DIB" or "DeviceIndependentBitmap");

        // Excel/Word 等复制内容会同时附带位图，这类混合内容必须走完整 DataObject，
        // 否则只写图片会丢掉文本/HTML/RTF/文件，粘到记事本里什么都没有
        var hasNonImageFormats = formats.Any(f => f.Format == DataFormats.UnicodeText
                                                  || f.Format == DataFormats.Text
                                                  || f.Format == DataFormats.Html
                                                  || f.Format == DataFormats.Rtf
                                                  || f.Format == DataFormats.FileDrop);
        if (!hasNonImageFormats && (pngEntry is not null || dibEntry is not null))
        {
            // PNG ↔ DIB 转换对大截图很重，放到线程池；只有打开/写入剪贴板留在 UI 线程
            var (dibBytes, pngBytes) = await Task.Run(() => PrepareNativeImage(pngEntry?.Data, dibEntry?.Data));
            if (pngBytes.Length > 0 || dibBytes.Length > 0)
            {
                return await SetNativeImageClipboardAsync(dibBytes, pngBytes);
            }
        }

        var dataObject = await BuildDataObjectAsync(clipId);
        if (dataObject is null) return false;
        return await SetClipboardAsync(() => System.Windows.Clipboard.SetDataObject(dataObject, true));
    }

    private static (byte[] Dib, byte[] Png) PrepareNativeImage(byte[]? png, byte[]? dib)
    {
        if (png is not null && dib is not null) return (dib, png);
        if (png is not null)
        {
            var bitmap = ImageCodec.DecodeBitmap(png, false);
            return (bitmap is not null ? ImageCodec.CreateDibBytes(bitmap) : [], png);
        }
        return (dib!, ImageCodec.CreatePngFromDib(dib!));
    }

    private async Task<bool> SetNativeImageClipboardAsync(byte[] dibBytes, byte[] pngBytes)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (NativeMethods.OpenClipboard(OwnerWindow))
            {
                try
                {
                    NativeMethods.EmptyClipboard();
                    var imageWritten = SetGlobalData(NativeMethods.CfDib, dibBytes);
                    var pngFormat = NativeMethods.RegisterClipboardFormat("PNG");
                    if (pngFormat != 0 && SetGlobalData(pngFormat, pngBytes)) imageWritten = true;
                    var markerFormat = NativeMethods.RegisterClipboardFormat(InternalClipboardMarker);
                    if (markerFormat != 0) SetGlobalData(markerFormat, [1]);

                    if (!imageWritten) return false;
                    _monitor.IgnoreCurrentClipboardUpdate();
                    return true;
                }
                finally
                {
                    NativeMethods.CloseClipboard();
                }
            }
            await Task.Delay(40 * (attempt + 1));
        }
        return false;
    }

    /// <summary>把字节写成一块可移动全局内存交给剪贴板；成功后内存归剪贴板所有，失败时自行释放。</summary>
    private static bool SetGlobalData(uint format, byte[] bytes)
    {
        if (bytes.Length == 0) return false;
        var handle = NativeMethods.GlobalAlloc(NativeMethods.GmemMoveable, (nuint)bytes.Length);
        if (handle == IntPtr.Zero) return false;
        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            NativeMethods.GlobalFree(handle);
            return false;
        }
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        NativeMethods.GlobalUnlock(handle);
        if (NativeMethods.SetClipboardData(format, handle) != IntPtr.Zero) return true;
        NativeMethods.GlobalFree(handle);
        return false;
    }

    /// <summary>
    /// 复制任意条目：片段模板先展开变量（{日期}{剪贴板}…）再按纯文本写入，普通记录保留全部原格式。
    /// </summary>
    public async Task<bool> CopyItemAsync(Models.ClipItem item)
    {
        if (!item.IsSnippet) return await WriteClipToClipboardAsync(item.Id);
        return await CopyTextAsync(await ExpandSnippetAsync(item.Id));
    }

    /// <summary>
    /// 粘贴任意条目。rule 来自目标程序的粘贴规则（如终端）：纯文本 = 丢弃 RTF/HTML 等格式；
    /// 去首尾空白 = 避免多余换行在终端里直接回车执行。规则只作用于文字类记录，图片/文件照常粘贴。
    /// </summary>
    public async Task PasteItemAsync(Models.ClipItem item, IntPtr targetWindow, PasteRule rule = PasteRule.None)
    {
        var isText = item.Kind is not (Models.ClipKind.Image or Models.ClipKind.File);
        if (!item.IsSnippet && (!isText || rule == PasteRule.None))
        {
            await PasteClipAsync(item.Id, targetWindow);
            return;
        }

        var text = item.IsSnippet
            ? await ExpandSnippetAsync(item.Id)
            : item.IsTextTruncated ? await _repository.GetTextAsync(item.Id) : item.Text;
        var original = text;
        if (rule.HasFlag(PasteRule.Trim)) text = text.Trim();
        if (!item.IsSnippet && !rule.HasFlag(PasteRule.PlainText) && text.Length == original.Length)
        {
            // 只去空白但文本未变：保留原格式粘贴
            await PasteClipAsync(item.Id, targetWindow);
            return;
        }
        await PasteTextAsync(text, targetWindow);
    }

    public async Task<string> ExpandSnippetAsync(long clipId)
    {
        var template = await _repository.GetTextAsync(clipId);
        return SnippetExpander.Expand(template, DateTime.Now, ReadClipboardText);
    }

    private static string ReadClipboardText()
    {
        try
        {
            return System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : string.Empty;
        }
        catch (COMException)
        {
            return string.Empty;
        }
    }

    public async Task PasteClipAsync(long clipId, IntPtr targetWindow)
    {
        if (!await WriteClipToClipboardAsync(clipId)) return;
        if (!await ActivateTargetAsync(targetWindow)) return;
        SendControlV();
    }

    public async Task<bool> CopyClipAsync(long clipId)
    {
        return await WriteClipToClipboardAsync(clipId);
    }

    public async Task PasteTextAsync(string text, IntPtr targetWindow)
    {
        if (string.IsNullOrEmpty(text)) return;
        var dataObject = new DataObject();
        dataObject.SetData(InternalClipboardMarker, "1");
        dataObject.SetText(text, TextDataFormat.UnicodeText);
        if (!await SetClipboardAsync(() => System.Windows.Clipboard.SetDataObject(dataObject, true))) return;
        if (!await ActivateTargetAsync(targetWindow, 220)) return;
        SendControlV();
    }

    public async Task<bool> CopyTextAsync(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var dataObject = new DataObject();
        dataObject.SetData(InternalClipboardMarker, "1");
        dataObject.SetText(text, TextDataFormat.UnicodeText);
        return await SetClipboardAsync(() => System.Windows.Clipboard.SetDataObject(dataObject, true));
    }

    public async Task PasteFilesAsync(IEnumerable<string> filePaths, IntPtr targetWindow)
    {
        var sc = new System.Collections.Specialized.StringCollection();
        foreach (var f in filePaths)
        {
            if (File.Exists(f) || Directory.Exists(f)) sc.Add(f);
        }
        if (sc.Count == 0) return;
        var dataObject = new DataObject();
        dataObject.SetData(InternalClipboardMarker, "1");
        dataObject.SetFileDropList(sc);
        dataObject.SetText(string.Join(Environment.NewLine, sc.Cast<string>()), TextDataFormat.UnicodeText);
        if (!await SetClipboardAsync(() => System.Windows.Clipboard.SetDataObject(dataObject, true))) return;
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
            catch (COMException exception)
            {
                // 剪贴板被其他程序长期占用：返回失败交给调用方提示，而不是把异常抛到 async void 里导致进程崩溃
                App.LogDebug($"SetClipboard failed: {exception.Message}");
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
