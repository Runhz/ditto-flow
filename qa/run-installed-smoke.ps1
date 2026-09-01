param(
    [string]$ExpectedText = '890064',
    [ValidateSet('粘贴', '纯文本粘贴')]
    [string]$PasteButtonName = '粘贴',
    [switch]$Maximized
)

$ErrorActionPreference = 'Stop'
chcp 65001 > $null
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class SmokeNative
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    public static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extraInfo);

    public const uint LeftDown = 0x0002;
    public const uint LeftUp = 0x0004;
    public const uint KeyUp = 0x0002;

    public static IntPtr FindDittoFlowWindow(uint processId)
    {
        IntPtr result = IntPtr.Zero;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out uint windowProcessId);
            if (windowProcessId != processId)
            {
                return true;
            }

            var title = new StringBuilder(256);
            GetWindowText(window, title, title.Capacity);
            if (title.ToString() == "Ditto Flow")
            {
                result = window;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }
}
'@

function Wait-Until {
    param(
        [scriptblock]$Condition,
        [string]$Label = '条件',
        [int]$TimeoutMilliseconds = 10000,
        [int]$PollMilliseconds = 100
    )

    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMilliseconds)
    do {
        $value = & $Condition
        if ($null -ne $value -and $value -ne $false) {
            return $value
        }
        Start-Sleep -Milliseconds $PollMilliseconds
    } while ([DateTime]::UtcNow -lt $deadline)

    throw "等待 ${Label} 超时（$TimeoutMilliseconds 毫秒）。"
}

$flowExecutable = Join-Path $env:LOCALAPPDATA 'Programs\DittoFlow\DittoFlow.exe'
if (-not (Test-Path -LiteralPath $flowExecutable)) {
    throw "找不到安装版 DittoFlow.exe：$flowExecutable"
}

$targetScript = Join-Path $PSScriptRoot 'paste-target.ps1'
$powershellExecutable = (Get-Process -Id $PID).Path
$targetArguments = @('-NoProfile', '-File', $targetScript)
if ($Maximized) {
    $targetArguments += '-Maximized'
}
$target = Start-Process -FilePath $powershellExecutable `
    -ArgumentList $targetArguments `
    -PassThru
try {
    $targetHandle = Wait-Until -Label '粘贴测试窗口' {
        $target.Refresh()
        if ($target.MainWindowHandle -ne [IntPtr]::Zero) {
            $target.MainWindowHandle
        }
    }
    $flowProcess = Get-Process -Name DittoFlow -ErrorAction Stop | Select-Object -First 1
    $flowHandle = [SmokeNative]::FindDittoFlowWindow([uint32]$flowProcess.Id)
    if ($flowHandle -eq [IntPtr]::Zero) {
        throw "找不到 Ditto Flow 原生窗口。"
    }

    $targetRect = [SmokeNative+Rect]::new()
    [SmokeNative]::GetWindowRect($targetHandle, [ref]$targetRect) | Out-Null
    $wasMaximized = [SmokeNative]::IsZoomed($targetHandle)
    [SmokeNative]::keybd_event(0x12, 0, 0, [UIntPtr]::Zero)
    [SmokeNative]::keybd_event(0x12, 0, [SmokeNative]::KeyUp, [UIntPtr]::Zero)
    [SmokeNative]::BringWindowToTop($targetHandle) | Out-Null
    [SmokeNative]::SetForegroundWindow($targetHandle) | Out-Null
    $targetX = [int]($targetRect.Left + [Math]::Min(220, ($targetRect.Right - $targetRect.Left) / 2))
    $targetY = [int]($targetRect.Top + 24)
    [SmokeNative]::SetCursorPos($targetX, $targetY) | Out-Null
    [SmokeNative]::mouse_event([SmokeNative]::LeftDown, 0, 0, 0, [UIntPtr]::Zero)
    [SmokeNative]::mouse_event([SmokeNative]::LeftUp, 0, 0, 0, [UIntPtr]::Zero)
    Wait-Until -Label '粘贴测试窗口成为前台' {
        [SmokeNative]::BringWindowToTop($targetHandle) | Out-Null
        [SmokeNative]::SetForegroundWindow($targetHandle) | Out-Null
        if ([SmokeNative]::GetForegroundWindow() -eq $targetHandle) { $true }
    } | Out-Null
    Start-Sleep -Milliseconds 350
    Start-Process -FilePath $flowExecutable | Out-Null

    $flowRoot = Wait-Until -Label 'Ditto Flow 主窗口' {
        $candidate = [Windows.Automation.AutomationElement]::FromHandle($flowHandle)
        if ($null -ne $candidate -and -not $candidate.Current.IsOffscreen) { $candidate }
    }
    [SmokeNative]::ShowWindow($flowHandle, 5) | Out-Null
    [SmokeNative]::BringWindowToTop($flowHandle) | Out-Null
    [SmokeNative]::SetForegroundWindow($flowHandle) | Out-Null
    Start-Sleep -Milliseconds 400
    $flowRoot = [Windows.Automation.AutomationElement]::FromHandle($flowHandle)
    $editCondition = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::ControlTypeProperty,
        [Windows.Automation.ControlType]::Edit
    )
    $searchBox = Wait-Until -Label '搜索框' {
        $flowRoot.FindFirst([Windows.Automation.TreeScope]::Descendants, $editCondition)
    }
    $valuePattern = $searchBox.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $valuePattern.SetValue($ExpectedText)

    $clipText = Wait-Until -Label "历史记录 $ExpectedText" {
        $nameCondition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::NameProperty,
            $ExpectedText
        )
        $flowRoot.FindFirst([Windows.Automation.TreeScope]::Descendants, $nameCondition)
    }
    Start-Sleep -Milliseconds 350

    $pasteCondition = New-Object Windows.Automation.AndCondition(
        [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ControlTypeProperty,
            [Windows.Automation.ControlType]::Button),
        [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::NameProperty,
            $PasteButtonName))
    $pasteButton = $flowRoot.FindFirst([Windows.Automation.TreeScope]::Descendants, $pasteCondition)
    if ($null -eq $pasteButton) { throw "找不到选中记录的${PasteButtonName}按钮。" }
    $invokePattern = [Windows.Automation.InvokePattern]$pasteButton.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
    $invokePattern.Invoke()

    $actualText = Wait-Until -Label '测试窗口文本' {
        $targetRoot = [Windows.Automation.AutomationElement]::FromHandle($targetHandle)
        $editCondition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ControlTypeProperty,
            [Windows.Automation.ControlType]::Edit
        )
        $editor = $targetRoot.FindFirst([Windows.Automation.TreeScope]::Descendants, $editCondition)
        if ($null -eq $editor) { return $null }
        $pattern = $editor.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        $value = $pattern.Current.Value.TrimEnd("`r", "`n")
        if ($value.Length -gt 0) { $value }
    }

    $isMaximized = [SmokeNative]::IsZoomed($targetHandle)
    [pscustomobject]@{
        Passed = $actualText -eq $ExpectedText -and (-not $Maximized -or ($wasMaximized -and $isMaximized))
        Expected = $ExpectedText
        Actual = $actualText
        PasteMode = $PasteButtonName
        Source = 'Ditto Flow 独立历史记录'
        Destination = '独立 Windows 文本窗口'
        RequestedMaximized = [bool]$Maximized
        WasMaximized = $wasMaximized
        RemainedMaximized = $isMaximized
    }
}
finally {
    if ($null -ne $target -and -not $target.HasExited) {
        Stop-Process -Id $target.Id -Force -ErrorAction SilentlyContinue
    }
}
