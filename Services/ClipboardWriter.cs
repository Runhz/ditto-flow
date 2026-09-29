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
                var bitmap = ImageCodec.DecodeBitmap(format.Data, format.Format == "CF_DIB");
                if (bitmap is not null)
                {
                    dataObject.SetImage(bitmap);
                    var dibBytes = ImageCodec.CreateDibBytes(bitmap);
                    if (dibBytes.Length > 0)
                    {
                        dataObject.SetData(DataFormats.Dib, new MemoryStream(dibBytes));
                        dataObject.SetData("DeviceIndependentBitmap", new MemoryStream(dibBytes));
                    }
                }
                var pngBytes = format.Format == "PNG" ? format.Data : bitmap is not null ? ImageCodec.EncodePng(bitmap) : null;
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
            byte[] pngBytes;
            byte[] dibBytes;

            if (pngEntry is not null && dibEntry is not null)
            {
                pngBytes = pngEntry.Data;
                dibBytes = dibEntry.Data;
            }
            else if (pngEntry is not null)
            {
                pngBytes = pngEntry.Data;
                var bitmap = ImageCodec.DecodeBitmap(pngBytes, false);
                dibBytes = bitmap is not null ? ImageCodec.CreateDibBytes(bitmap) : [];
            }
            else
            {
                dibBytes = dibEntry!.Data;
                pngBytes = ImageCodec.CreatePngFromDib(dibBytes);
            }

            if (pngBytes.Length > 0 || dibBytes.Length > 0)
            {
                return await SetNativeImageClipboardAsync(dibBytes, pngBytes);
            }
        }

        var dataObject = await BuildDataObjectAsync(clipId);
        if (dataObject is null) return false;
        return await SetClipboardAsync(() => System.Windows.Clipboard.SetDataObject(dataObject, true));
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
                    var imageWritten = false;

                    if (dibBytes.Length > 0)
                    {
                        var hDib = NativeMethods.GlobalAlloc(NativeMethods.GmemMoveable, (nuint)dibBytes.Length);
                        if (hDib != IntPtr.Zero)
                        {
                            var ptr = NativeMethods.GlobalLock(hDib);
                            if (ptr != IntPtr.Zero)
                            {
                                Marshal.Copy(dibBytes, 0, ptr, dibBytes.Length);
                                NativeMethods.GlobalUnlock(hDib);
                                if (NativeMethods.SetClipboardData(NativeMethods.CfDib, hDib) == IntPtr.Zero)
                                {
                                    NativeMethods.GlobalFree(hDib);
                                }
                                else imageWritten = true;
                            }
                            else
                            {
                                NativeMethods.GlobalFree(hDib);
                            }
                        }
                    }

                    if (pngBytes.Length > 0)
                    {
                        var pngFmt = NativeMethods.RegisterClipboardFormat("PNG");
                        if (pngFmt != 0)
                        {
                            var hPng = NativeMethods.GlobalAlloc(NativeMethods.GmemMoveable, (nuint)pngBytes.Length);
                            if (hPng != IntPtr.Zero)
                            {
                                var ptr = NativeMethods.GlobalLock(hPng);
                                if (ptr != IntPtr.Zero)
                                {
                                    Marshal.Copy(pngBytes, 0, ptr, pngBytes.Length);
                                    NativeMethods.GlobalUnlock(hPng);
                                    if (NativeMethods.SetClipboardData(pngFmt, hPng) == IntPtr.Zero)
                                    {
                                        NativeMethods.GlobalFree(hPng);
                                    }
                                    else imageWritten = true;
                                }
                                else
                                {
                                    NativeMethods.GlobalFree(hPng);
                                }
                            }
                        }
                    }

                    var markerFmt = NativeMethods.RegisterClipboardFormat(InternalClipboardMarker);
                    if (markerFmt != 0)
                    {
                        byte[] marker = [1];
                        var hMarker = NativeMethods.GlobalAlloc(NativeMethods.GmemMoveable, (nuint)marker.Length);
                        if (hMarker != IntPtr.Zero)
                        {
                            var ptr = NativeMethods.GlobalLock(hMarker);
                            if (ptr != IntPtr.Zero)
                            {
                                Marshal.Copy(marker, 0, ptr, marker.Length);
                                NativeMethods.GlobalUnlock(hMarker);
                                if (NativeMethods.SetClipboardData(markerFmt, hMarker) == IntPtr.Zero)
                                {
                                    NativeMethods.GlobalFree(hMarker);
                                }
                            }
                            else
                            {
                                NativeMethods.GlobalFree(hMarker);
                            }
                        }
                    }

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
