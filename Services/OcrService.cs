using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace DittoFlow.Services;

/// <summary>
/// 图片文字识别（离线）。识别放在 "DittoFlow.exe --ocr-worker" 子进程里低优先级执行，
/// 处理完积压就退出：主进程不加载 WinRT OCR 模型，常驻内存不受影响。
/// 协议（stdin/stdout 二进制）：子进程先回 1 字节状态（1 可用 / 0 不可用）；
/// 之后每张图 父→子 [byte isDib][int32 长度][图片字节]，子→父 [int32 长度][UTF-8 文本]。
/// </summary>
public sealed class OcrService : IDisposable
{
    public const string WorkerArgument = "--ocr-worker";
    private const int BatchSize = 20;
    private const int MaxCrashes = 3;
    private const int MaxImageBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan PerImageTimeout = TimeSpan.FromSeconds(60);

    private readonly ClipRepository _repository;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _scheduleCts;
    private volatile bool _rerunRequested;
    private volatile bool _unavailable;
    private int _crashes;
    private bool _disposed;

    public OcrService(ClipRepository repository)
    {
        _repository = repository;
    }

    /// <summary>某张图识别完成（clipId, 文本）。在线程池线程上触发。</summary>
    public event Action<long, string>? Recognized;

    /// <summary>一批识别结束（处理过至少一张图）。原图字节数组已不再使用，宿主可借机整理内存。</summary>
    public event Action? BatchCompleted;

    /// <summary>系统没有 OCR 语言包或子进程反复崩溃时为 false，本次运行不再尝试。</summary>
    public bool IsAvailable => !_unavailable;

    /// <summary>防抖调度：连续截图时只在最后一张之后 delay 再统一处理。</summary>
    public void Schedule(TimeSpan delay)
    {
        if (_unavailable || _disposed) return;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _scheduleCts, cts)?.Cancel();
        _ = Task.Delay(delay, cts.Token).ContinueWith(
            _ => RunPendingAsync(),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default).Unwrap();
    }

    /// <summary>识别所有 ocr_text 为 NULL 的图片，返回本次处理的张数。</summary>
    public async Task<int> RunPendingAsync(CancellationToken cancellationToken = default)
    {
        if (_unavailable || _disposed) return 0;
        if (!await _gate.WaitAsync(0, cancellationToken))
        {
            // 正在跑：让当前循环结束前再查一遍，保证新图不会漏掉
            _rerunRequested = true;
            return 0;
        }

        var processed = 0;
        WorkerProcess? worker = null;
        try
        {
            do
            {
                _rerunRequested = false;
                while (!cancellationToken.IsCancellationRequested && !_disposed)
                {
                    var ids = await _repository.GetPendingOcrIdsAsync(BatchSize);
                    if (ids.Count == 0) break;
                    foreach (var id in ids)
                    {
                        if (cancellationToken.IsCancellationRequested || _disposed) return processed;
                        var image = await _repository.GetImageDataAsync(id, cancellationToken);
                        if (image is null || image.Data.Length == 0 || image.Data.Length > MaxImageBytes)
                        {
                            await _repository.SetOcrTextAsync(id, string.Empty);
                            continue;
                        }

                        worker ??= await WorkerProcess.StartAsync();
                        if (worker is null)
                        {
                            _unavailable = true;
                            return processed;
                        }

                        string text;
                        try
                        {
                            text = await worker.RecognizeAsync(image.Data, image.Format == "CF_DIB", PerImageTimeout, cancellationToken);
                        }
                        catch (Exception ex) when (ex is IOException or EndOfStreamException or OperationCanceledException or InvalidOperationException)
                        {
                            if (cancellationToken.IsCancellationRequested) return processed;
                            // 子进程崩溃/超时：这张图记为空文本避免反复卡住，重启子进程继续
                            App.LogDebug($"OCR worker failed on clip {id}: {ex.Message}");
                            worker.Dispose();
                            worker = null;
                            await _repository.SetOcrTextAsync(id, string.Empty);
                            if (++_crashes >= MaxCrashes)
                            {
                                _unavailable = true;
                                return processed;
                            }
                            continue;
                        }

                        await _repository.SetOcrTextAsync(id, text);
                        processed++;
                        if (text.Length > 0) Recognized?.Invoke(id, text);
                    }
                }
            }
            while (_rerunRequested && !cancellationToken.IsCancellationRequested && !_disposed);
            return processed;
        }
        finally
        {
            worker?.Dispose();
            _gate.Release();
            if (processed > 0) BatchCompleted?.Invoke();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Exchange(ref _scheduleCts, null)?.Cancel();
    }

    /// <summary>子进程入口：由 App.OnStartup 在单实例检查之前调用，返回进程退出码。</summary>
    public static int RunWorker()
    {
        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
            // 调整优先级失败不影响识别
        }

        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        // WinRT 调用放到线程池（MTA）；图片解码留在当前 STA 线程（WPF 成像）
        var available = Task.Run(OcrEngineInterop.Initialize).GetAwaiter().GetResult();
        output.WriteByte(available ? (byte)1 : (byte)0);
        output.Flush();
        if (!available) return 0;

        var header = new byte[5];
        while (true)
        {
            try
            {
                input.ReadExactly(header);
            }
            catch (EndOfStreamException)
            {
                return 0; // 主进程关闭了 stdin（或已退出）
            }

            var isDib = header[0] != 0;
            var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
            if (length <= 0 || length > MaxImageBytes) return 1;
            var bytes = new byte[length];
            input.ReadExactly(bytes);

            var text = string.Empty;
            try
            {
                var maxSide = Math.Min(OcrEngineInterop.MaxImageDimension, 4000);
                var pixels = ImageCodec.DecodeForOcr(bytes, isDib, maxSide, out var width, out var height);
                if (pixels is not null && width >= 8 && height >= 8)
                {
                    text = Task.Run(() => OcrEngineInterop.Recognize(pixels, width, height, TimeSpan.FromSeconds(45)))
                        .GetAwaiter().GetResult();
                }
            }
            catch
            {
                // 单张失败返回空文本，主进程据此记录，不会重复识别
            }

            var payload = Encoding.UTF8.GetBytes(text);
            var lengthPrefix = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, payload.Length);
            output.Write(lengthPrefix);
            output.Write(payload);
            output.Flush();
        }
    }

    private sealed class WorkerProcess : IDisposable
    {
        private readonly Process _process;
        private readonly Stream _input;
        private readonly Stream _output;

        private WorkerProcess(Process process)
        {
            _process = process;
            _input = process.StandardInput.BaseStream;
            _output = process.StandardOutput.BaseStream;
        }

        public static async Task<WorkerProcess?> StartAsync()
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrEmpty(path)) return null;
            Process? process = null;
            try
            {
                process = Process.Start(new ProcessStartInfo(path, WorkerArgument)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                });
                if (process is null) return null;
                var worker = new WorkerProcess(process);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var status = new byte[1];
                await worker._output.ReadExactlyAsync(status, timeout.Token);
                if (status[0] == 1) return worker;
                App.LogDebug("OCR unavailable: no recognizer language installed.");
                worker.Dispose();
                return null;
            }
            catch (Exception ex)
            {
                App.LogDebug($"OCR worker start failed: {ex.Message}");
                try { process?.Kill(); } catch { }
                process?.Dispose();
                return null;
            }
        }

        public async Task<string> RecognizeAsync(byte[] image, bool isDib, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            var header = new byte[5];
            header[0] = isDib ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), image.Length);
            await _input.WriteAsync(header, cts.Token);
            await _input.WriteAsync(image, cts.Token);
            await _input.FlushAsync(cts.Token);

            var lengthPrefix = new byte[4];
            await _output.ReadExactlyAsync(lengthPrefix, cts.Token);
            var length = BinaryPrimitives.ReadInt32LittleEndian(lengthPrefix);
            if (length < 0 || length > 16 * 1024 * 1024) throw new InvalidOperationException("OCR 回复长度异常");
            var payload = new byte[length];
            await _output.ReadExactlyAsync(payload, cts.Token);
            return Encoding.UTF8.GetString(payload);
        }

        public void Dispose()
        {
            try
            {
                _input.Close(); // 子进程读到 EOF 后自行退出
                if (!_process.WaitForExit(5000)) _process.Kill();
            }
            catch
            {
                try { _process.Kill(); } catch { }
            }
            _process.Dispose();
        }
    }
}
