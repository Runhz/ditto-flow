param(
    [Parameter(Mandatory)]
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
chcp 65001 > $null
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class CaptureNative {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    public static IntPtr FindWindow(uint processId) {
        IntPtr result = IntPtr.Zero;
        EnumWindows((window, _) => {
            GetWindowThreadProcessId(window, out uint candidate);
            if (candidate != processId) return true;
            var title = new StringBuilder(256);
            GetWindowText(window, title, title.Capacity);
            if (title.ToString() == "Ditto Flow") { result = window; return false; }
            return true;
        }, IntPtr.Zero);
        return result;
    }
}
'@

$exe = Join-Path $env:LOCALAPPDATA 'Programs\DittoFlow\DittoFlow.exe'
Start-Process -FilePath $exe | Out-Null
$deadline = [DateTime]::UtcNow.AddSeconds(10)
do {
    Start-Sleep -Milliseconds 150
    $process = Get-Process DittoFlow -ErrorAction SilentlyContinue | Select-Object -First 1
    $handle = if ($null -eq $process) { [IntPtr]::Zero } else { [CaptureNative]::FindWindow([uint32]$process.Id) }
} while (($handle -eq [IntPtr]::Zero -or -not [CaptureNative]::IsWindowVisible($handle)) -and [DateTime]::UtcNow -lt $deadline)
if ($handle -eq [IntPtr]::Zero) { throw '找不到 Ditto Flow 窗口。' }
[CaptureNative]::ShowWindow($handle, 5) | Out-Null
[CaptureNative]::SetForegroundWindow($handle) | Out-Null
Start-Sleep -Milliseconds 400
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

function Save-Window {
    param([string]$Name)
    $rect = [CaptureNative+RECT]::new()
    [CaptureNative]::GetWindowRect($handle, [ref]$rect) | Out-Null
    $width = $rect.Right - $rect.Left
    $height = $rect.Bottom - $rect.Top
    $bitmap = [System.Drawing.Bitmap]::new($width, $height)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, [System.Drawing.Size]::new($width, $height))
        $path = Join-Path $OutputDirectory $Name
        $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        $path
    }
    finally {
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}

$mainPath = Save-Window '01-current-main.png'
$root = [Windows.Automation.AutomationElement]::FromHandle($handle)
$buttonCondition = New-Object Windows.Automation.AndCondition(
    [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::ControlTypeProperty,
        [Windows.Automation.ControlType]::Button),
    [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::NameProperty,
        '设置'))
$settings = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $buttonCondition)
if ($null -eq $settings) { throw '找不到设置按钮。' }
$invoke = [Windows.Automation.InvokePattern]$settings.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
$invoke.Invoke()
Start-Sleep -Milliseconds 350
$settingsPath = Save-Window '02-current-settings.png'
[pscustomobject]@{ Main = $mainPath; Settings = $settingsPath }
