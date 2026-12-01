using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DataFormats = System.Windows.DataFormats;

namespace DittoFlow.Services;

public sealed class ClipboardWriter
{
    public const string InternalClipboardMarker = "DittoFlow_Internal_Source";
    private readonly ClipRepository _repository;
    private readonly ClipboardMonitor _monitor;

    /// <summary>剪贴板所有者窗口。OpenClipboard(NULL) 后 EmptyClipboard 会把所有者置空，官方文档说明此时 SetClipboardData 可能失败。</summary>
    public IntPtr OwnerWindow { get; set; }

    /// <summary>粘贴没能完成（剪贴板被占用、目标窗口切不回去）。参数是给用户看的提示。</summary>
    public event Action<string>? PasteFailed;

    /// <summary>一个剪贴板格式及其完整字节（Win32 立即渲染，不走 OLE 延迟渲染）。</summary>
    internal readonly record struct NativeEntry(uint Format, byte[] Data);

    public ClipboardWriter(ClipRepository repository, ClipboardMonitor monitor)
    {
        _repository = repository;
        _monitor = monitor;
    }

    // ---------- 构建剪贴板数据 ----------
    // 全部用 Win32 立即渲染写入：数据在 CloseClipboard 前就已交给系统。
    // 以前用 WPF Clipboard.SetDataObject（OLE 延迟渲染），其他剪贴板监听程序收到更新后来取数据时
    // 要回调本进程渲染，而 UI 线程正卡在 OleFlushClipboard 的重试里，双方互等，表现为粘贴卡住约 9 秒后失败。

    internal static NativeEntry TextEntry(uint format, string text, Encoding encoding)
    {
        var terminator = encoding == Encoding.Unicode ? 2 : 1;
        var bytes = new byte[encoding.GetByteCount(text) + terminator];
        encoding.GetBytes(text, 0, text.Length, bytes, 0);
        return new NativeEntry(format, bytes);
    }

    internal static NativeEntry UnicodeTextEntry(string text) => TextEntry(NativeMethods.CfUnicodeText, text, Encoding.Unicode);

    private static NativeEntry MarkerEntry() => new(NativeMethods.RegisterClipboardFormat(InternalClipboardMarker), [1]);

    /// <summary>CF_HDROP：DROPFILES 头（20 字节，fWide=1）+ 以 \0 分隔、\0\0 结尾的 UTF-16 路径。</summary>
    internal static NativeEntry FileDropEntry(IReadOnlyList<string> paths)
    {
        var list = string.Concat(paths.Select(path => path + '\0')) + '\0';
        var bytes = new byte[20 + list.Length * 2];
        BitConverter.GetBytes(20).CopyTo(bytes, 0);   // pFiles：路径列表偏移
        BitConverter.GetBytes(1).CopyTo(bytes, 16);   // fWide
        Encoding.Unicode.GetBytes(list, 0, list.Length, bytes, 20);
        return new NativeEntry(NativeMethods.CfHdrop, bytes);
    }

    /// <summary>告诉资源管理器这是“复制”而不是“剪切”（DROPEFFECT_COPY）。</summary>
    private static NativeEntry DropEffectCopyEntry() =>
        new(NativeMethods.RegisterClipboardFormat("Preferred DropEffect"), BitConverter.GetBytes(1));

    private static IEnumerable<NativeEntry> FileEntries(IReadOnlyList<string> paths)
    {
        yield return FileDropEntry(paths);
        yield return DropEffectCopyEntry();
    }

    /// <summary>把一条记录存下的全部格式还原成剪贴板条目（文本、HTML、RTF、文件、图片可同时存在）。</summary>
    internal async Task<List<NativeEntry>> BuildEntriesAsync(long clipId)
    {
        var formats = await _repository.GetFormatsAsync(clipId);
        var entries = new List<NativeEntry>();
        byte[]? png = null, dib = null, encodedImage = null;
        foreach (var format in formats)
        {
            if (format.Format == DataFormats.UnicodeText || format.Format == DataFormats.Text)
            {
                // 只写 CF_UNICODETEXT，CF_TEXT / CF_OEMTEXT 由系统自动合成
                if (!entries.Any(entry => entry.Format == NativeMethods.CfUnicodeText))
                    entries.Add(UnicodeTextEntry(Encoding.UTF8.GetString(format.Data)));
            }
            else if (format.Format == DataFormats.Html || format.Format == DataFormats.Rtf)
            {
                // 采集时按 UTF-8 解码保存，原样写回 UTF-8 字节即可还原（CF_HTML 头里的偏移也按 UTF-8 计算）
                entries.Add(TextEntry(NativeMethods.RegisterClipboardFormat(format.Format), Encoding.UTF8.GetString(format.Data), Encoding.UTF8));
            }
            else if (format.Format == DataFormats.FileDrop)
            {
                var files = (JsonSerializer.Deserialize<string[]>(format.Data) ?? [])
                    .Where(path => File.Exists(path) || Directory.Exists(path)).ToArray();
                if (files.Length > 0) entries.AddRange(FileEntries(files));
            }
            else if (format.Format == "PNG") png = format.Data;
            else if (format.Format is "CF_DIB" or "DeviceIndependentBitmap") dib = format.Data;
            else if (format.Format == DataFormats.Bitmap) encodedImage = format.Data;
        }

        if (png is not null || dib is not null || encodedImage is not null)
        {
            // PNG ↔ DIB 转换对大截图很重，放到线程池
            var (dibBytes, pngBytes) = await Task.Run(() => PrepareNativeImage(png, dib, encodedImage));
            if (dibBytes.Length > 0) entries.Add(new NativeEntry(NativeMethods.CfDib, dibBytes));
            if (pngBytes.Length > 0) entries.Add(new NativeEntry(NativeMethods.RegisterClipboardFormat("PNG"), pngBytes));
        }
        return entries;
    }

    public async Task<bool> CopyAsFileAsync(long clipId)
    {
        var entries = await BuildEntriesAsync(clipId);
        var imgData = await _repository.GetImageDataAsync(clipId);
        if (imgData is not null)
        {
            var pngBytes = await Task.Run(() =>
            {
                if (string.Equals(imgData.Format, "PNG", StringComparison.OrdinalIgnoreCase))
                {
                    return imgData.Data;
                }
                if (imgData.Format is "CF_DIB" or "DeviceIndependentBitmap" or "Bitmap")
                {
                    var isDib = imgData.Format is "CF_DIB" or "DeviceIndependentBitmap";
                    var bitmap = ImageCodec.DecodeBitmap(imgData.Data, isDib: isDib)
                                 ?? (!isDib ? ImageCodec.DecodeBitmap(imgData.Data, isDib: true) : null);
                    return bitmap is not null ? ImageCodec.EncodePng(bitmap) : [];
                }
                return [];
            });
            if (pngBytes.Length > 0)
            {
                var cacheDir = Path.Combine(Path.GetTempPath(), "DittoFlow", "Cache");
                Directory.CreateDirectory(cacheDir);
                var tempFile = Path.Combine(cacheDir, $"clip_{clipId}.png");
                await File.WriteAllBytesAsync(tempFile, pngBytes);
                var dropEffect = NativeMethods.RegisterClipboardFormat("Preferred DropEffect");
                entries.RemoveAll(entry => entry.Format == NativeMethods.CfHdrop || entry.Format == dropEffect);
                entries.AddRange(FileEntries([tempFile]));
            }
        }
        return entries.Count > 0 && await WriteNativeAsync(entries);
    }

    public async Task<bool> WriteClipToClipboardAsync(long clipId)
    {
        var entries = await BuildEntriesAsync(clipId);
        return entries.Count > 0 && await WriteNativeAsync(entries);
    }

    private static (byte[] Dib, byte[] Png) PrepareNativeImage(byte[]? png, byte[]? dib, byte[]? encoded)
    {
        if (png is not null && dib is not null) return (dib, png);
        if (dib is not null) return (dib, ImageCodec.CreatePngFromDib(dib));
        var bitmap = ImageCodec.DecodeBitmap(png ?? encoded!, false);
        if (bitmap is null) return ([], png ?? []);
        return (ImageCodec.CreateDibBytes(bitmap), png ?? ImageCodec.EncodePng(bitmap));
    }

    /// <summary>
    /// 一次性写入全部格式。剪贴板被别的程序占用时短暂重试（共约 1.6 秒），仍失败就记录占用者并返回 false，
    /// 不会像 OLE 那样把 UI 线程卡住好几秒。必须在 UI 线程调用（剪贴板所有者是主窗口）。
    /// </summary>
    internal async Task<bool> WriteNativeAsync(IEnumerable<NativeEntry> source)
    {
        var entries = source.Where(entry => entry.Format != 0 && entry.Data.Length > 0).ToList();
        if (entries.Count == 0) return false;
        entries.Add(MarkerEntry());
        var markerFormat = entries[^1].Format;

        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (NativeMethods.OpenClipboard(OwnerWindow))
            {
                try
                {
                    NativeMethods.EmptyClipboard();
                    var written = false;
                    foreach (var entry in entries)
                    {
                        if (SetGlobalData(entry.Format, entry.Data) && entry.Format != markerFormat) written = true;
                    }
                    if (!written) return false;
                    // 关闭前记下序号：随后到来的 WM_CLIPBOARDUPDATE 会被识别为自己写的，不再重复入库
                    _monitor.IgnoreCurrentClipboardUpdate();
                    return true;
                }
                finally
                {
                    NativeMethods.CloseClipboard();
                }
            }
            await Task.Delay(Math.Min(30 * (attempt + 1), 250));
        }
        App.LogDebug($"Clipboard write failed: clipboard held by {NativeMethods.DescribeWindow(NativeMethods.GetOpenClipboardWindow())}");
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
        if (!await WriteClipToClipboardAsync(clipId)) { PasteFailed?.Invoke("剪贴板正被其他程序占用，请稍后再试"); return; }
        await ActivateAndPasteAsync(targetWindow, 120);
    }

    public async Task<bool> CopyClipAsync(long clipId)
    {
        return await WriteClipToClipboardAsync(clipId);
    }

    public async Task PasteTextAsync(string text, IntPtr targetWindow)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!await WriteNativeAsync([UnicodeTextEntry(text)])) { PasteFailed?.Invoke("剪贴板正被其他程序占用，请稍后再试"); return; }
        await ActivateAndPasteAsync(targetWindow, 220);
    }

    public async Task<bool> CopyTextAsync(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return await WriteNativeAsync([UnicodeTextEntry(text)]);
    }

    public async Task PasteFilesAsync(IEnumerable<string> filePaths, IntPtr targetWindow)
    {
        var paths = filePaths.Where(path => File.Exists(path) || Directory.Exists(path)).ToList();
        if (paths.Count == 0) return;
        var entries = FileEntries(paths).Append(UnicodeTextEntry(string.Join(Environment.NewLine, paths)));
        if (!await WriteNativeAsync(entries)) { PasteFailed?.Invoke("剪贴板正被其他程序占用，请稍后再试"); return; }
        await ActivateAndPasteAsync(targetWindow, 220);
    }

    private async Task ActivateAndPasteAsync(IntPtr targetWindow, int firstDelayMilliseconds)
    {
        if (await ActivateTargetAsync(targetWindow, firstDelayMilliseconds))
        {
            SendControlV();
            return;
        }
        App.LogDebug($"Paste target not activated: target={NativeMethods.DescribeWindow(targetWindow)}, foreground={NativeMethods.DescribeWindow(NativeMethods.GetForegroundWindow())}");
        PasteFailed?.Invoke("没能切回目标窗口，内容已复制，可按 Ctrl+V 粘贴");
    }

    private static async Task<bool> ActivateTargetAsync(IntPtr targetWindow, int firstDelayMilliseconds = 120)
    {
        if (targetWindow == IntPtr.Zero || !NativeMethods.IsWindow(targetWindow)) return false;
        NativeMethods.GetWindowThreadProcessId(targetWindow, out var targetProcess);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            RestoreTarget(targetWindow);
            await Task.Delay(attempt == 0 ? firstDelayMilliseconds : 60);
            var foreground = NativeMethods.GetForegroundWindow();
            if (foreground == targetWindow) return true;
            // 目标程序把焦点交给了自己的另一个顶层窗口（对话框、UWP 外框等）也算切回成功
            if (foreground != IntPtr.Zero)
            {
                NativeMethods.GetWindowThreadProcessId(foreground, out var foregroundProcess);
                if (foregroundProcess != 0 && foregroundProcess == targetProcess) return true;
            }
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
