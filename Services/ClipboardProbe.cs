using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Interop;
using DittoFlow.Models;
using DataFormats = System.Windows.DataFormats;

namespace DittoFlow.Services;

/// <summary>
/// 手动验证用（--clipboard-probe）：走真实的 ClipboardWriter 写入文本 / 富文本 / 图片 / 文件，
/// 再以 OLE（WPF）读取方式校验其他程序能拿到正确内容；模拟剪贴板被别的程序占住，确认快速失败而不是卡住。
/// 结束时还原运行前的剪贴板内容。不发送任何按键。
/// </summary>
internal static class ClipboardProbe
{
    [DllImport("user32.dll")] private static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(IntPtr hMem);

    public static async Task<int> RunAsync(string outputPath)
    {
        var checks = new Dictionary<string, object>();
        var testDirectory = Path.Combine(Path.GetTempPath(), $"ditto-flow-probe-{Guid.NewGuid():N}");
        using var owner = new HwndSource(new HwndSourceParameters("DittoFlowClipboardProbe") { Width = 0, Height = 0, WindowStyle = 0 });
        var repository = new ClipRepository(Path.Combine(testDirectory, "probe.db"));
        var writer = new ClipboardWriter(repository, new ClipboardMonitor()) { OwnerWindow = owner.Handle };
        var saved = SaveClipboard();
        var busyHolder = string.Empty;
        try
        {
            var timer = Stopwatch.StartNew();
            const string text = "中文 Text ✓\r\n第二行";
            var copied = await writer.CopyTextAsync(text);
            var textMs = timer.ElapsedMilliseconds;
            checks["text_round_trip"] = copied && Read(() => System.Windows.Clipboard.GetText()) == text
                                        && IsClipboardFormatAvailable(1) // CF_TEXT 由系统合成
                                        && Read(() => System.Windows.Clipboard.ContainsData(ClipboardWriter.InternalClipboardMarker));

            var html = "Version:0.9\r\nStartHTML:-1\r\nEndHTML:-1\r\nStartFragment:-1\r\nEndFragment:-1\r\n<b>粗体</b>";
            var richFormats = new List<ClipboardFormatData>
            {
                new(DataFormats.Html, Encoding.UTF8.GetBytes(html)),
                new(DataFormats.Rtf, Encoding.UTF8.GetBytes(@"{\rtf1\ansi {\b bold}}")),
                new(DataFormats.UnicodeText, Encoding.UTF8.GetBytes("粗体 bold"))
            };
            var rich = await AddAsync(repository, "粗体 bold", ClipKind.Text, richFormats);
            timer.Restart();
            var richOk = await writer.WriteClipToClipboardAsync(rich);
            var richMs = timer.ElapsedMilliseconds;
            checks["rich_text_round_trip"] = richOk && Read(() => System.Windows.Clipboard.GetText()) == "粗体 bold"
                                             && Convert.ToString(Read(() => System.Windows.Clipboard.GetData(DataFormats.Html)))?.Contains("<b>粗体</b>") == true
                                             && Convert.ToString(Read(() => System.Windows.Clipboard.GetData(DataFormats.Rtf)))?.Contains(@"{\b bold}") == true;

            var png = SelfTestRunner.RenderPng(320, 80);
            var image = await AddAsync(repository, string.Empty, ClipKind.Image, [new("PNG", png)]);
            timer.Restart();
            var imageOk = await writer.WriteClipToClipboardAsync(image);
            var imageMs = timer.ElapsedMilliseconds;
            checks["image_round_trip"] = imageOk && Read(() => System.Windows.Clipboard.ContainsImage())
                                         && Read(() => System.Windows.Clipboard.GetImage()?.PixelWidth) == 320
                                         && Read(() => System.Windows.Clipboard.ContainsData("PNG"));

            string[] paths = [@"C:\Windows\win.ini", @"C:\Windows\System32"];
            var file = await AddAsync(repository, string.Join(Environment.NewLine, paths), ClipKind.File,
                [new(DataFormats.FileDrop, JsonSerializer.SerializeToUtf8Bytes(paths))]);
            var fileOk = await writer.WriteClipToClipboardAsync(file);
            var dropped = Read(() => System.Windows.Clipboard.GetFileDropList().Cast<string>().ToArray());
            checks["file_drop_round_trip"] = fileOk && dropped.SequenceEqual(paths);

            checks["write_is_fast"] = textMs < 200 && richMs < 200 && imageMs < 300
                ? true
                : (object)$"slow: text {textMs}ms, rich {richMs}ms, image {imageMs}ms";

            // 别的程序占住剪贴板 2.5 秒：应在 2 秒内放弃并返回 false（旧实现会卡住约 9 秒），释放后恢复正常
            using var held = new ManualResetEventSlim();
            var holderOpened = false;
            var holderStillOpen = false;
            var holderWindowDuringHold = IntPtr.Zero;
            var holder = new Thread(() =>
            {
                // 用本线程自己的窗口打开剪贴板，和其他程序占用时的状态一致
                var window = new System.Windows.Forms.NativeWindow();
                window.CreateHandle(new System.Windows.Forms.CreateParams());
                for (var attempt = 0; attempt < 200 && !holderOpened; attempt++)
                {
                    holderOpened = NativeMethods.OpenClipboard(window.Handle);
                    if (!holderOpened) Thread.Sleep(10);
                }
                held.Set();
                if (!holderOpened) return;
                holderWindowDuringHold = NativeMethods.GetOpenClipboardWindow();
                Thread.Sleep(2500);
                holderStillOpen = NativeMethods.CloseClipboard();
                window.DestroyHandle();
            });
            holder.Start();
            held.Wait();
            timer.Restart();
            var busyResult = await writer.CopyTextAsync("busy");
            var busyMs = timer.ElapsedMilliseconds;
            holder.Join();
            busyHolder = NativeMethods.DescribeWindow(holderWindowDuringHold);
            checks["busy_clipboard_fails_fast"] = holderOpened && !busyResult && busyMs < 2000 ? true : (object)$"held={holderOpened}, closeOk={holderStillOpen}, result={busyResult}, {busyMs}ms";
            checks["recovers_after_busy"] = await writer.CopyTextAsync("恢复") && Read(() => System.Windows.Clipboard.GetText()) == "恢复";
        }
        catch (Exception exception)
        {
            checks["error"] = exception.ToString();
        }
        finally
        {
            checks["restored_original_clipboard"] = await RestoreAsync(writer, saved, owner.Handle);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(testDirectory, true); } catch { }
        }

        var passed = checks.Values.All(value => value is true);
        checks["observed_clipboard_readers"] = Holders.ToArray();
        checks["held_by_during_busy_test"] = busyHolder;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        await File.WriteAllTextAsync(outputPath,
            JsonSerializer.Serialize(new { passed, checks }, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }),
            new UTF8Encoding(false));
        return passed ? 0 : 1;
    }

    /// <summary>
    /// 其他剪贴板监听程序（系统剪贴板历史、截图工具、浏览器等）每次内容变化后都会短暂打开剪贴板读取，
    /// 紧接着读会撞上 CLIPBRD_E_CANT_OPEN：像普通粘贴目标一样稍等重试，并记录是谁占着。
    /// </summary>
    private static readonly List<string> Holders = [];

    private static T Read<T>(Func<T> read)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return read(); }
            catch (COMException) when (attempt < 40)
            {
                var holder = NativeMethods.DescribeWindow(NativeMethods.GetOpenClipboardWindow());
                if (!Holders.Contains(holder)) Holders.Add(holder);
                Thread.Sleep(25);
            }
        }
    }

    private static async Task<long> AddAsync(ClipRepository repository, string text, ClipKind kind, List<ClipboardFormatData> formats) =>
        (await repository.AddSnapshotAsync(
            new ClipboardSnapshot(text, kind, "probe", formats, DateTimeOffset.Now, ClipboardMonitor.ComputeHash(formats)), 500)).Id;

    /// <summary>保存当前剪贴板里所有基于内存块的格式（位图/图元文件等 GDI 句柄格式跳过，CF_DIB 会保留图片）。</summary>
    private static List<ClipboardWriter.NativeEntry> SaveClipboard()
    {
        var entries = new List<ClipboardWriter.NativeEntry>();
        for (var attempt = 0; attempt < 10 && !NativeMethods.OpenClipboard(IntPtr.Zero); attempt++) Thread.Sleep(50);
        try
        {
            for (var format = EnumClipboardFormats(0); format != 0; format = EnumClipboardFormats(format))
            {
                if (format is 2 or 3 or 9 or 14 or 0x0080 or 0x008E || format is >= 0x0200 and <= 0x02FF || format is >= 0x0300 and <= 0x03FF) continue;
                if (format is 1 or 7 or 16 or 17) continue; // CF_TEXT/OEMTEXT/LOCALE/DIBV5：系统会再合成
                var handle = GetClipboardData(format);
                if (handle == IntPtr.Zero) continue;
                var size = (int)GlobalSize(handle);
                var pointer = NativeMethods.GlobalLock(handle);
                if (pointer == IntPtr.Zero || size <= 0) continue;
                try
                {
                    var bytes = new byte[size];
                    Marshal.Copy(pointer, bytes, 0, size);
                    entries.Add(new ClipboardWriter.NativeEntry(format, bytes));
                }
                finally { NativeMethods.GlobalUnlock(handle); }
            }
        }
        finally { NativeMethods.CloseClipboard(); }
        return entries;
    }

    private static async Task<bool> RestoreAsync(ClipboardWriter writer, List<ClipboardWriter.NativeEntry> saved, IntPtr owner)
    {
        if (saved.Count > 0) return await writer.WriteNativeAsync(saved);
        if (!NativeMethods.OpenClipboard(owner)) return false;
        NativeMethods.EmptyClipboard();
        NativeMethods.CloseClipboard();
        return true;
    }
}
