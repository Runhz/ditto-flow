param(
    [string]$PublishPath = (Join-Path $PSScriptRoot 'publish\win-x64-v2')
)

$ErrorActionPreference = 'Stop'
chcp 65001 > $null
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$installPath = Join-Path $env:LOCALAPPDATA 'Programs\DittoFlow'
$executablePath = Join-Path $installPath 'DittoFlow.exe'
$sourceExecutable = Join-Path $PublishPath 'DittoFlow.exe'
if (-not (Test-Path -LiteralPath $sourceExecutable)) {
    throw "找不到已发布的 DittoFlow.exe：$sourceExecutable"
}

$flowRegistry = 'HKCU:\Software\DittoFlow'
if (-not (Test-Path -LiteralPath $flowRegistry)) {
    New-Item -Path $flowRegistry | Out-Null
}
$dittoRegistry = 'HKCU:\Software\Ditto'
$runRegistry = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$dittoSettings = Get-ItemProperty -Path $dittoRegistry -ErrorAction SilentlyContinue
$flowSettings = Get-ItemProperty -Path $flowRegistry -ErrorAction SilentlyContinue
$runSettings = Get-ItemProperty -Path $runRegistry -ErrorAction SilentlyContinue

$currentHotkey = $dittoSettings.DittoHotKey
if ($null -ne $currentHotkey -and $null -eq $flowSettings.PreviousDittoHotKey) {
    New-ItemProperty -Path $flowRegistry -Name 'PreviousDittoHotKey' -Value $currentHotkey -PropertyType DWord -Force | Out-Null
}
$currentTraySetting = $dittoSettings.ShowIconInSystemTray
if ($null -eq $flowSettings.PreviousDittoShowIconInSystemTray) {
    $previousTraySetting = if ($null -eq $currentTraySetting) { 1 } else { [int]$currentTraySetting }
    New-ItemProperty -Path $flowRegistry -Name 'PreviousDittoShowIconInSystemTray' -Value $previousTraySetting -PropertyType DWord -Force | Out-Null
}
$currentDittoStartup = $runSettings.Ditto
if (-not [string]::IsNullOrWhiteSpace($currentDittoStartup) -and
    $null -eq $flowSettings.PreviousDittoStartup) {
    New-ItemProperty -Path $flowRegistry -Name 'PreviousDittoStartup' -Value $currentDittoStartup -PropertyType String -Force | Out-Null
}

$defaultDatabase = Join-Path $env:APPDATA 'Ditto\Ditto.db'
$savedDatabase = $flowSettings.DatabasePath
$configuredDatabase = $dittoSettings.DBPath3
if (-not [string]::IsNullOrWhiteSpace($savedDatabase) -and
    (Test-Path -LiteralPath $savedDatabase)) {
    $databasePath = [IO.Path]::GetFullPath($savedDatabase)
}
elseif (-not [string]::IsNullOrWhiteSpace($configuredDatabase) -and
        (Test-Path -LiteralPath $configuredDatabase)) {
    $configuredFile = Get-Item -LiteralPath $configuredDatabase
    $isFallbackDatabase = $configuredFile.Name -match '^Ditto_\d+\.db$'
    if ($isFallbackDatabase -and
        (Test-Path -LiteralPath $defaultDatabase) -and
        (Get-Item -LiteralPath $defaultDatabase).Length -gt $configuredFile.Length) {
        $databasePath = [IO.Path]::GetFullPath($defaultDatabase)
    }
    else {
        $databasePath = $configuredFile.FullName
    }
}
elseif (Test-Path -LiteralPath $defaultDatabase) {
    $databasePath = [IO.Path]::GetFullPath($defaultDatabase)
}
else {
    throw "找不到可复用的 Ditto 历史数据库。"
}
New-ItemProperty -Path $flowRegistry -Name 'DatabasePath' -Value $databasePath -PropertyType String -Force | Out-Null
if ($null -eq $flowSettings.AccentThemeV3Migrated) {
    New-ItemProperty -Path $flowRegistry -Name 'AccentTheme' -Value 'terracotta' -PropertyType String -Force | Out-Null
    New-ItemProperty -Path $flowRegistry -Name 'AccentThemeV3Migrated' -Value 1 -PropertyType DWord -Force | Out-Null
}

$runningFlow = Get-CimInstance Win32_Process -Filter "Name = 'DittoFlow.exe'" |
    Where-Object { $_.ExecutablePath -eq $executablePath }
foreach ($process in $runningFlow) {
    Stop-Process -Id $process.ProcessId -Force
}

$dittoProcesses = Get-CimInstance Win32_Process -Filter "Name = 'Ditto.exe'"
$dittoExecutables = $dittoProcesses.ExecutablePath |
    Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
    Sort-Object -Unique
foreach ($dittoExecutable in $dittoExecutables) {
    if (Test-Path -LiteralPath $dittoExecutable) {
        $resolvedDittoExecutable = [IO.Path]::GetFullPath($dittoExecutable)
        $embeddedEnginePrefix = [IO.Path]::GetFullPath($installPath) + [IO.Path]::DirectorySeparatorChar
        if ($null -eq $flowSettings.PreviousDittoExecutable -and
            -not $resolvedDittoExecutable.StartsWith($embeddedEnginePrefix, [StringComparison]::OrdinalIgnoreCase)) {
            New-ItemProperty -Path $flowRegistry -Name 'PreviousDittoExecutable' -Value $dittoExecutable -PropertyType String -Force | Out-Null
        }
        & $dittoExecutable /Exit
    }
}

$stopDeadline = [DateTime]::UtcNow.AddSeconds(10)
do {
    $remainingFlow = Get-CimInstance Win32_Process -Filter "Name = 'DittoFlow.exe'" |
        Where-Object { $_.ExecutablePath -eq $executablePath }
    $remainingDitto = Get-CimInstance Win32_Process -Filter "Name = 'Ditto.exe'"
    if (-not $remainingFlow -and -not $remainingDitto) {
        break
    }
    Start-Sleep -Milliseconds 100
} while ([DateTime]::UtcNow -lt $stopDeadline)

foreach ($process in @($remainingFlow) + @($remainingDitto)) {
    if ($null -ne $process) {
        Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
    }
}

$expectedInstallPrefix = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs')) + [IO.Path]::DirectorySeparatorChar
$resolvedInstallPath = [IO.Path]::GetFullPath($installPath)
if (-not $resolvedInstallPath.StartsWith($expectedInstallPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "拒绝清理意外的安装路径：$resolvedInstallPath"
}

if (Test-Path -LiteralPath $resolvedInstallPath) {
    $resolvedInstallRootPrefix = $resolvedInstallPath + [IO.Path]::DirectorySeparatorChar
    Get-ChildItem -LiteralPath $resolvedInstallPath -Force | ForEach-Object {
        $resolvedChild = [IO.Path]::GetFullPath($_.FullName)
        if (-not $resolvedChild.StartsWith($resolvedInstallRootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "拒绝删除意外路径：$resolvedChild"
        }
        Remove-Item -LiteralPath $resolvedChild -Recurse -Force
    }
}

New-Item -ItemType Directory -Force -Path $resolvedInstallPath | Out-Null
Get-ChildItem -LiteralPath $PublishPath -Force | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $resolvedInstallPath -Recurse -Force
}

New-ItemProperty -Path $dittoRegistry -Name 'DittoHotKey' -Value 0 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $dittoRegistry -Name 'ShowIconInSystemTray' -Value 0 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $dittoRegistry -Name 'DBPath3' -Value $databasePath -PropertyType String -Force | Out-Null
New-ItemProperty -Path $dittoRegistry -Name 'ConnectedToClipboard' -Value 0 -PropertyType DWord -Force | Out-Null
Remove-ItemProperty -Path $runRegistry -Name 'Ditto' -ErrorAction SilentlyContinue
New-ItemProperty -Path $runRegistry -Name 'DittoFlow' -Value "`"$executablePath`" --background" -PropertyType String -Force | Out-Null

$startMenu = [Environment]::GetFolderPath([Environment+SpecialFolder]::StartMenu)
$shortcutPath = Join-Path $startMenu 'Programs\Ditto Flow.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $executablePath
$shortcut.WorkingDirectory = $installPath
$shortcut.IconLocation = "$executablePath,0"
$shortcut.Description = 'Ditto Flow 一体化剪贴板'
$shortcut.Save()

$uninstallRegistry = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\DittoFlow'
if (-not (Test-Path -LiteralPath $uninstallRegistry)) {
    New-Item -Path $uninstallRegistry -Force | Out-Null
}
$uninstallScript = Join-Path $installPath 'uninstall.ps1'
$powershellPath = [Environment]::ProcessPath
$uninstallCommand = "`"$powershellPath`" -NoProfile -ExecutionPolicy Bypass -File `"$uninstallScript`""
$estimatedSize = [int][Math]::Ceiling(
    ((Get-ChildItem -LiteralPath $installPath -Recurse -File | Measure-Object Length -Sum).Sum) / 1KB)
New-ItemProperty -Path $uninstallRegistry -Name 'DisplayName' -Value 'Ditto Flow' -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallRegistry -Name 'DisplayVersion' -Value '3.0.0' -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallRegistry -Name 'Publisher' -Value 'Ditto Flow Local' -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallRegistry -Name 'InstallLocation' -Value $installPath -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallRegistry -Name 'DisplayIcon' -Value "$executablePath,0" -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallRegistry -Name 'UninstallString' -Value $uninstallCommand -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallRegistry -Name 'QuietUninstallString' -Value $uninstallCommand -PropertyType String -Force | Out-Null
New-ItemProperty -Path $uninstallRegistry -Name 'EstimatedSize' -Value $estimatedSize -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $uninstallRegistry -Name 'NoModify' -Value 1 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $uninstallRegistry -Name 'NoRepair' -Value 1 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $uninstallRegistry -Name 'InstallDate' -Value (Get-Date -Format 'yyyyMMdd') -PropertyType String -Force | Out-Null

if (-not ('DittoFlowShellNotify' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class DittoFlowShellNotify {
    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
}
'@
}
[DittoFlowShellNotify]::SHChangeNotify(0x08000000, 0x0000, [IntPtr]::Zero, [IntPtr]::Zero)

Start-Process -FilePath $executablePath -ArgumentList '--background' -WindowStyle Hidden

[pscustomobject]@{
    Installed = Test-Path -LiteralPath $executablePath
    InstallPath = $installPath
    StartupEnabled = (Get-ItemPropertyValue -Path $runRegistry -Name 'DittoFlow') -like '*DittoFlow.exe*'
    OriginalStartupRemoved = $null -eq (Get-ItemProperty -Path $runRegistry -Name 'Ditto' -ErrorAction SilentlyContinue)
    DittoHotkeyDisabled = (Get-ItemPropertyValue -Path $dittoRegistry -Name 'DittoHotKey') -eq 0
    NativeTrayHidden = (Get-ItemPropertyValue -Path $dittoRegistry -Name 'ShowIconInSystemTray') -eq 0
    DatabasePath = $databasePath
    LegacyClipboardDisconnected = (Get-ItemPropertyValue -Path $dittoRegistry -Name 'ConnectedToClipboard') -eq 0
    Shortcut = $shortcutPath
    UninstallEntry = $uninstallRegistry
}
