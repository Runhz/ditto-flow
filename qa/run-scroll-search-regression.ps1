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
public static class ScrollQaNative {
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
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

function Wait-Until {
    param([scriptblock]$Condition, [string]$Label, [int]$TimeoutMilliseconds = 10000)
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMilliseconds)
    do {
        $value = & $Condition
        if ($null -ne $value -and $value -ne $false) { return $value }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "等待 ${Label} 超时。"
}

$flowExecutable = Join-Path $env:LOCALAPPDATA 'Programs\DittoFlow\DittoFlow.exe'
if (-not (Test-Path -LiteralPath $flowExecutable)) { throw "找不到安装版：$flowExecutable" }
$existing = Get-Process -Name DittoFlow -ErrorAction SilentlyContinue | Select-Object -First 1
if ($null -eq $existing) {
    Start-Process -FilePath $flowExecutable -ArgumentList '--background' -WindowStyle Hidden | Out-Null
    $existing = Wait-Until -Label 'DittoFlow 进程' { Get-Process -Name DittoFlow -ErrorAction SilentlyContinue | Select-Object -First 1 }
}
Start-Process -FilePath $flowExecutable | Out-Null

$handle = Wait-Until -Label 'Ditto Flow 窗口' {
    $candidate = [ScrollQaNative]::FindWindow([uint32]$existing.Id)
    if ($candidate -ne [IntPtr]::Zero -and [ScrollQaNative]::IsWindowVisible($candidate)) { $candidate }
}
$root = [Windows.Automation.AutomationElement]::FromHandle($handle)
Start-Sleep -Milliseconds 400
$listCondition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::List)
$scrollObject = $null
$list = $null
$lists = $root.FindAll([Windows.Automation.TreeScope]::Descendants, $listCondition)
foreach ($candidateList in $lists) {
    $candidatePattern = $null
    if ($candidateList.TryGetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern, [ref]$candidatePattern)) {
        $list = $candidateList
        $scrollObject = $candidatePattern
        break
    }
}
if ($null -eq $list) {
    throw '历史列表不支持自动化滚动。'
}
$scroll = [Windows.Automation.ScrollPattern]$scrollObject
for ($index = 0; $index -lt 8 -and $scroll.Current.VerticalScrollPercent -lt 40; $index++) {
    $scroll.Scroll([Windows.Automation.ScrollAmount]::NoAmount, [Windows.Automation.ScrollAmount]::LargeIncrement)
    Start-Sleep -Milliseconds 150
}
$before = $scroll.Current.VerticalScrollPercent
if ($before -lt 10) { throw "未能向下滚动历史列表：$before" }

$sample = "滚动搜索回归-$([Guid]::NewGuid().ToString('N'))"
Set-Clipboard -Value $sample
Start-Sleep -Milliseconds 1200
$after = $scroll.Current.VerticalScrollPercent
if ($after -lt 10) { throw "复制新内容后列表跳回顶部：$before -> $after" }

$editCondition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)
$searchBox = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $editCondition)
$valuePattern = [Windows.Automation.ValuePattern]$searchBox.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
$valuePattern.SetValue($sample)
$found = Wait-Until -Label '新记录搜索结果' {
    $nameCondition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $sample)
    $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $nameCondition)
}

$dittoCount = @(Get-Process -Name Ditto -ErrorAction SilentlyContinue).Count
$flowCount = @(Get-Process -Name DittoFlow -ErrorAction SilentlyContinue).Count
[pscustomobject]@{
    Passed = $null -ne $found -and $after -ge 10 -and $dittoCount -eq 0 -and $flowCount -eq 1
    ScrollBeforeCopy = $before
    ScrollAfterCopy = $after
    SearchFound = $null -ne $found
    DittoProcesses = $dittoCount
    DittoFlowProcesses = $flowCount
}
