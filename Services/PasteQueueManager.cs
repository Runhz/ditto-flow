using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;
using DittoFlow.Models;

namespace DittoFlow.Services;

public class PasteQueueManager : IDisposable
{
    private readonly ClipboardWriter _writer;
    private readonly Dispatcher _dispatcher;
    private readonly List<ClipItem> _items = [];
    private int _currentIndex;
    private bool _isActive;
    private IntPtr _hookHandle = IntPtr.Zero;
    private NativeMethods.LowLevelKeyboardProc? _proc;
    private bool _advancing;

    public event Action<int, int, ClipItem>? StepChanged;
    public event Action<int>? Completed;
    public event Action? Cancelled;

    public bool IsActive => _isActive;
    public int CurrentIndex => _currentIndex;
    public int TotalCount => _items.Count;
    public ClipItem? CurrentItem => _currentIndex < _items.Count ? _items[_currentIndex] : null;

    public PasteQueueManager(ClipboardWriter writer, Dispatcher dispatcher)
    {
        _writer = writer;
        _dispatcher = dispatcher;
    }

    public async Task StartQueueAsync(IEnumerable<ClipItem> items)
    {
        StopHook();
        _items.Clear();
        _items.AddRange(items);
        if (_items.Count == 0) return;

        _currentIndex = 0;
        _isActive = true;
        _advancing = false;

        InstallHook();

        // Write first item to clipboard
        await _writer.CopyClipAsync(_items[0].Id);
        StepChanged?.Invoke(1, _items.Count, _items[0]);
    }

    private void InstallHook()
    {
        if (_hookHandle != IntPtr.Zero) return;

        _proc = HookCallback;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        var hMod = NativeMethods.GetModuleHandle(curModule?.ModuleName);
        _hookHandle = NativeMethods.SetWindowsHookEx(NativeMethods.WhKeyboardLl, _proc, hMod, 0);
    }

    private void StopHook()
    {
        if (_hookHandle != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
        _proc = null;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _isActive)
        {
            int msg = wParam.ToInt32();
            if (msg is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown)
            {
                var kbd = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                if (kbd.vkCode == NativeMethods.VkEscape)
                {
                    _dispatcher.BeginInvoke(Cancel);
                }
                // LLKHF_INJECTED(0x10)：忽略程序自身 SendInput 模拟的按键，只响应用户真实按下的 Ctrl+V
                else if (kbd.vkCode == NativeMethods.VkV && (kbd.flags & 0x10) == 0)
                {
                    bool ctrlDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VkControl) & 0x8000) != 0;
                    if (ctrlDown && !_advancing)
                    {
                        _advancing = true;
                        // Allow Ctrl+V to pass through to the active application, then advance queue
                        _dispatcher.BeginInvoke(async () =>
                        {
                            try
                            {
                                await Task.Delay(110);
                                await AdvanceNextAsync();
                            }
                            catch (Exception exception) { App.LogDebug($"PasteQueue advance failed: {exception.Message}"); }
                            finally { _advancing = false; }
                        });
                    }
                }
            }
        }
        return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private async Task AdvanceNextAsync()
    {
        if (!_isActive) return;

        _currentIndex++;
        if (_currentIndex < _items.Count)
        {
            var nextItem = _items[_currentIndex];
            await _writer.CopyClipAsync(nextItem.Id);
            StepChanged?.Invoke(_currentIndex + 1, _items.Count, nextItem);
        }
        else
        {
            _isActive = false;
            StopHook();
            Completed?.Invoke(_items.Count);
        }
    }

    public void Cancel()
    {
        if (!_isActive) return;
        _isActive = false;
        StopHook();
        Cancelled?.Invoke();
    }

    public void Dispose()
    {
        Cancel();
        GC.SuppressFinalize(this);
    }
}
