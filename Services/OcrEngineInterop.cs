using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DittoFlow.Services;

/// <summary>
/// 直接按 WinRT ABI 调用系统自带的 Windows.Media.Ocr（Win10+ 内置，离线、免费），
/// 不引入 Windows SDK 投影包（CsWinRT 投影会增加约 25MB 程序体积）。只在 --ocr-worker 子进程里使用。
/// vtable 槽位：IInspectable 占 0~5，接口自身方法从 6 开始，按 IDL 声明顺序排列。
/// </summary>
internal static unsafe partial class OcrEngineInterop
{
    private static readonly Guid IidOcrEngineStatics = new("5bffa85a-3384-3540-9940-699120d428a8");
    private static readonly Guid IidSoftwareBitmapStatics = new("df0385db-672f-4a9d-806e-c2442f343e86");
    private static readonly Guid IidCryptographicBufferStatics = new("320b7e22-3cb0-4cdf-8663-1d28910065eb");
    private static readonly Guid IidLanguageFactory = new("9b0252ac-0c27-44f8-b792-9793fb66c63e");
    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-C000-000000000046");
    private const int BitmapPixelFormatBgra8 = 87;
    private const int AsyncStatusStarted = 0;
    private const int AsyncStatusCompleted = 1;

    [DllImport("combase.dll")]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, in Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern char* WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    [GeneratedRegex(@"(?<=[⺀-鿿豈-﫿＀-￯　-〿])\s+(?=[⺀-鿿豈-﫿＀-￯　-〿])")]
    private static partial Regex CjkGapRegex();

    // 中文模型常把数字间的连字符认成“一”（2026 一 09 一 29），数字两侧的才替换，不影响正文里的“一”
    [GeneratedRegex(@"(?<=\d)\s*[一—–]\s*(?=\d)")]
    private static partial Regex DigitDashRegex();

    /// <summary>识别结果后处理：去掉中文字符间多余空格，修正数字间被误认的连字符。</summary>
    internal static string CleanLine(string line) =>
        DigitDashRegex().Replace(CjkGapRegex().Replace(line.Trim(), string.Empty), "-");

    private static IntPtr _engine;
    private static IntPtr _bitmapStatics;
    private static IntPtr _bufferStatics;

    public static int MaxImageDimension { get; private set; } = 4096;

    /// <summary>初始化 OCR 引擎：优先用户语言，其次简体中文、英文。返回 false 表示系统没有可用的识别语言包。</summary>
    public static bool Initialize()
    {
        _ = RoInitialize(1); // RO_INIT_MULTITHREADED：识别在线程池完成，本线程只轮询状态
        var engineStatics = GetFactory("Windows.Media.Ocr.OcrEngine", IidOcrEngineStatics);
        if (engineStatics == IntPtr.Zero) return false;
        try
        {
            uint maxDimension;
            if (GetUInt(engineStatics, 6, &maxDimension) >= 0 && maxDimension > 0)
                MaxImageDimension = (int)maxDimension;

            IntPtr engine;
            if (GetPtr(engineStatics, 10, &engine) < 0) engine = IntPtr.Zero;
            foreach (var tag in new[] { "zh-Hans-CN", "zh-Hans", "en-US" })
            {
                if (engine != IntPtr.Zero) break;
                engine = CreateEngineForLanguage(engineStatics, tag);
            }
            if (engine == IntPtr.Zero) return false;
            _engine = engine;
        }
        finally
        {
            Marshal.Release(engineStatics);
        }

        _bitmapStatics = GetFactory("Windows.Graphics.Imaging.SoftwareBitmap", IidSoftwareBitmapStatics);
        _bufferStatics = GetFactory("Windows.Security.Cryptography.CryptographicBuffer", IidCryptographicBufferStatics);
        return _bitmapStatics != IntPtr.Zero && _bufferStatics != IntPtr.Zero;
    }

    /// <summary>识别一张 BGRA8 图像，按行输出；中文字符之间的多余空格会被去掉。</summary>
    public static string Recognize(byte[] bgra, int width, int height, TimeSpan timeout)
    {
        IntPtr buffer = IntPtr.Zero, bitmap = IntPtr.Zero, operation = IntPtr.Zero, result = IntPtr.Zero, lines = IntPtr.Zero;
        try
        {
            fixed (byte* data = bgra)
            {
                var createBuffer = (delegate* unmanaged[Stdcall]<IntPtr, uint, byte*, IntPtr*, int>)Slot(_bufferStatics, 9);
                Check(createBuffer(_bufferStatics, (uint)bgra.Length, data, &buffer));
            }

            var createBitmap = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, int, IntPtr*, int>)Slot(_bitmapStatics, 9);
            Check(createBitmap(_bitmapStatics, buffer, BitmapPixelFormatBgra8, width, height, &bitmap));

            var recognize = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(_engine, 6);
            Check(recognize(_engine, bitmap, &operation));
            WaitForCompletion(operation, timeout);

            Check(GetPtr(operation, 8, &result));
            Check(GetPtr(result, 6, &lines));

            uint count;
            Check(GetUInt(lines, 7, &count));
            var text = new StringBuilder();
            for (uint index = 0; index < count; index++)
            {
                IntPtr line;
                var getAt = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(lines, 6);
                if (getAt(lines, index, &line) < 0 || line == IntPtr.Zero) continue;
                try
                {
                    IntPtr lineText;
                    if (GetPtr(line, 7, &lineText) < 0) continue;
                    var value = CleanLine(ReadHString(lineText));
                    if (value.Length == 0) continue;
                    if (text.Length > 0) text.Append('\n');
                    text.Append(value);
                }
                finally
                {
                    Marshal.Release(line);
                }
            }
            return text.ToString();
        }
        finally
        {
            Release(lines);
            Release(result);
            if (operation != IntPtr.Zero) CloseAsync(operation);
            Release(operation);
            Release(bitmap);
            Release(buffer);
        }
    }

    private static IntPtr CreateEngineForLanguage(IntPtr engineStatics, string tag)
    {
        var languageFactory = GetFactory("Windows.Globalization.Language", IidLanguageFactory);
        if (languageFactory == IntPtr.Zero) return IntPtr.Zero;
        IntPtr language = IntPtr.Zero, engine = IntPtr.Zero;
        _ = WindowsCreateString(tag, tag.Length, out var hstring);
        try
        {
            var createLanguage = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(languageFactory, 6);
            if (createLanguage(languageFactory, hstring, &language) < 0 || language == IntPtr.Zero) return IntPtr.Zero;
            var tryCreate = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(engineStatics, 9);
            return tryCreate(engineStatics, language, &engine) >= 0 ? engine : IntPtr.Zero;
        }
        finally
        {
            _ = WindowsDeleteString(hstring);
            Release(language);
            Marshal.Release(languageFactory);
        }
    }

    private static void WaitForCompletion(IntPtr operation, TimeSpan timeout)
    {
        var asyncInfo = QueryInterface(operation, IidAsyncInfo);
        try
        {
            var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            while (true)
            {
                int status;
                Check(GetInt(asyncInfo, 7, &status));
                if (status == AsyncStatusCompleted) return;
                if (status != AsyncStatusStarted)
                {
                    int errorCode;
                    _ = GetInt(asyncInfo, 8, &errorCode);
                    throw new COMException("OCR 识别失败", errorCode);
                }
                if (Environment.TickCount64 > deadline)
                {
                    _ = ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(asyncInfo, 9))(asyncInfo);
                    throw new TimeoutException("OCR 识别超时");
                }
                Thread.Sleep(15);
            }
        }
        finally
        {
            Marshal.Release(asyncInfo);
        }
    }

    private static void CloseAsync(IntPtr operation)
    {
        var asyncInfo = QueryInterface(operation, IidAsyncInfo);
        if (asyncInfo == IntPtr.Zero) return;
        _ = ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(asyncInfo, 10))(asyncInfo);
        Marshal.Release(asyncInfo);
    }

    private static IntPtr GetFactory(string className, Guid iid)
    {
        if (WindowsCreateString(className, className.Length, out var hstring) < 0) return IntPtr.Zero;
        try
        {
            return RoGetActivationFactory(hstring, in iid, out var factory) >= 0 ? factory : IntPtr.Zero;
        }
        finally
        {
            _ = WindowsDeleteString(hstring);
        }
    }

    private static IntPtr QueryInterface(IntPtr instance, Guid iid)
    {
        IntPtr result;
        var queryInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(instance, 0);
        return queryInterface(instance, &iid, &result) >= 0 ? result : IntPtr.Zero;
    }

    private static string ReadHString(IntPtr hstring)
    {
        if (hstring == IntPtr.Zero) return string.Empty;
        try
        {
            var raw = WindowsGetStringRawBuffer(hstring, out var length);
            return raw is null ? string.Empty : new string(raw, 0, (int)length);
        }
        finally
        {
            _ = WindowsDeleteString(hstring);
        }
    }

    // 只有一个 out 参数的属性读取（get_Xxx）
    private static int GetPtr(IntPtr instance, int slot, IntPtr* value) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(instance, slot))(instance, value);

    private static int GetUInt(IntPtr instance, int slot, uint* value) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(instance, slot))(instance, value);

    private static int GetInt(IntPtr instance, int slot, int* value) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(instance, slot))(instance, value);

    private static IntPtr Slot(IntPtr instance, int slot) => (*(IntPtr**)instance)[slot];

    private static void Check(int hresult)
    {
        if (hresult < 0) Marshal.ThrowExceptionForHR(hresult);
    }

    private static void Release(IntPtr instance)
    {
        if (instance != IntPtr.Zero) Marshal.Release(instance);
    }
}
