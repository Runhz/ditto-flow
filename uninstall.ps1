param(
    [switch]$RemoveState
)

$ErrorActionPreference = 'Stop'
chcp 65001 > $null
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$installPath = Join-Path $env:LOCALAPPDATA 'Programs\DittoFlow'
$executablePath = Join-Path $installPath 'DittoFlow.exe'
$enginePath = Join-Path $installPath 'Engine\Ditto.exe'
$expectedPrefix = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs')) + [IO.Path]::DirectorySeparatorChar
$resolvedInstallPath = [IO.Path]::GetFullPath($installPath)
if (-not $resolvedInstallPath.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "拒绝删除意外路径：$resolvedInstallPath"
}

$runningFlow = Get-CimInstance Win32_Process -Filter "Name = 'DittoFlow.exe'" |
    Where-Object { $_.ExecutablePath -eq $executablePath }
foreach ($process in $runningFlow) {
    Stop-Process -Id $process.ProcessId -Force
}

if (Test-Path -LiteralPath $enginePath) {
    & $enginePath /Exit
}
$stopDeadline = [DateTime]::UtcNow.AddSeconds(10)
do {
    $engineProcesses = Get-CimInstance Win32_Process -Filter "Name = 'Ditto.exe'" |
        Where-Object { $_.ExecutablePath -eq $enginePath }
    if (-not $engineProcesses) {
        break
    }
    Start-Sleep -Milliseconds 100
} while ([DateTime]::UtcNow -lt $stopDeadline)
foreach ($process in $engineProcesses) {
    Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
}

$runRegistry = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
Remove-ItemProperty -Path $runRegistry -Name 'DittoFlow' -ErrorAction SilentlyContinue
Remove-Item -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\DittoFlow' -Recurse -Force -ErrorAction SilentlyContinue

$flowRegistry = 'HKCU:\Software\DittoFlow'
$flowSettings = Get-ItemProperty -Path $flowRegistry -ErrorAction SilentlyContinue
$originalDitto = 'C:\Program Files\Ditto\Ditto.exe'
if (Test-Path -LiteralPath $originalDitto) {
    $previousHotkey = if ($null -eq $flowSettings.PreviousDittoHotKey) { 578 } else { $flowSettings.PreviousDittoHotKey }
    $previousTray = if ($null -eq $flowSettings.PreviousDittoShowIconInSystemTray) { 1 } else { $flowSettings.PreviousDittoShowIconInSystemTray }
    New-ItemProperty -Path 'HKCU:\Software\Ditto' -Name 'DittoHotKey' -Value $previousHotkey -PropertyType DWord -Force | Out-Null
    New-ItemProperty -Path 'HKCU:\Software\Ditto' -Name 'ShowIconInSystemTray' -Value $previousTray -PropertyType DWord -Force | Out-Null
    if (-not [string]::IsNullOrWhiteSpace($flowSettings.PreviousDittoStartup)) {
        New-ItemProperty -Path $runRegistry -Name 'Ditto' -Value $flowSettings.PreviousDittoStartup -PropertyType String -Force | Out-Null
    }
}
else {
    Remove-ItemProperty -Path $runRegistry -Name 'Ditto' -ErrorAction SilentlyContinue
}

$startMenu = [Environment]::GetFolderPath([Environment+SpecialFolder]::StartMenu)
$shortcutPath = Join-Path $startMenu 'Programs\Ditto Flow.lnk'
Remove-Item -LiteralPath $shortcutPath -Force -ErrorAction SilentlyContinue

if (Test-Path -LiteralPath $resolvedInstallPath) {
    Remove-Item -LiteralPath $resolvedInstallPath -Recurse -Force
}

if ($RemoveState) {
    $statePath = Join-Path $env:APPDATA 'DittoFlow'
    $expectedStatePrefix = [IO.Path]::GetFullPath($env:APPDATA) + [IO.Path]::DirectorySeparatorChar
    $resolvedStatePath = [IO.Path]::GetFullPath($statePath)
    if (-not $resolvedStatePath.StartsWith($expectedStatePrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "拒绝删除意外状态路径：$resolvedStatePath"
    }
    Remove-Item -LiteralPath $resolvedStatePath -Recurse -Force -ErrorAction SilentlyContinue
}

Remove-Item -LiteralPath $flowRegistry -Recurse -Force -ErrorAction SilentlyContinue

if (Test-Path -LiteralPath $originalDitto) {
    Start-Process -FilePath $originalDitto -WindowStyle Hidden
    "Ditto Flow 已卸载；原版 Ditto 设置已恢复。"
}
else {
    "Ditto Flow 已卸载；剪贴板历史数据库已保留。"
}
