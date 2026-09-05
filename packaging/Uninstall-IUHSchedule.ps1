[CmdletBinding()]
param(
    [string]$InstallDirectory = (Join-Path $env:LOCALAPPDATA 'Programs\IUH Schedule'),
    [string]$ToolsDirectory = (Join-Path $env:LOCALAPPDATA 'IUHSchedule\Tools'),
    [string]$StartMenuDirectory = (Join-Path ([Environment]::GetFolderPath('Programs')) 'IUH Schedule'),
    [string]$DesktopDirectory = [Environment]::GetFolderPath('Desktop'),
    [switch]$NoMessage
)

$ErrorActionPreference = 'Stop'

function Resolve-FullPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'A required path was empty.' }
    return [IO.Path]::GetFullPath($Path)
}

function Stop-InstalledProcess([string]$ExecutablePath) {
    $expected = [IO.Path]::GetFullPath($ExecutablePath)
    $processes = @(
        Get-Process -Name 'IuhSchedule.App' -ErrorAction SilentlyContinue |
            ForEach-Object {
                try {
                    if ($_.Path -and ([IO.Path]::GetFullPath($_.Path) -ieq $expected)) { $_ }
                } catch { }
            }
    )
    foreach ($process in $processes) {
        try { $process.CloseMainWindow() | Out-Null } catch { }
    }
    if ($processes.Count -gt 0) {
        for ($attempt = 0; $attempt -lt 10; $attempt++) {
            if (@($processes | Where-Object { -not $_.HasExited }).Count -eq 0) { break }
            Start-Sleep -Milliseconds 500
        }
        foreach ($process in $processes) {
            if (-not $process.HasExited) {
                throw "IUH Schedule is still running and did not close gracefully: PID $($process.Id). Uninstall was aborted to preserve unsaved state."
            }
        }
    }
}

$InstallDirectory = Resolve-FullPath $InstallDirectory
$ToolsDirectory = Resolve-FullPath $ToolsDirectory
$StartMenuDirectory = Resolve-FullPath $StartMenuDirectory
$DesktopDirectory = Resolve-FullPath $DesktopDirectory
$installedExe = Join-Path $InstallDirectory 'IuhSchedule.App.exe'
$ownershipMarker = Join-Path $InstallDirectory 'install-owned.marker'
if (-not (Test-Path -LiteralPath $ownershipMarker -PathType Leaf)) {
    throw "Refusing to remove an unowned installation directory: $InstallDirectory"
}
Stop-InstalledProcess $installedExe

# Only remove tasks that point to this exact installed executable. Portable
# copies and other installations keep their own profile tasks.
try {
    Get-ScheduledTask -ErrorAction Stop |
        Where-Object {
            $_.TaskPath -like '\IUH Schedule\Profile-*\' -and
            (@($_.Actions) | Where-Object {
                $_.Execute -and ([IO.Path]::GetFullPath($_.Execute) -ieq [IO.Path]::GetFullPath($installedExe))
            }).Count -gt 0
        } |
        Unregister-ScheduledTask -Confirm:$false -ErrorAction Stop
} catch {
    throw "Could not enumerate or remove IUH Schedule tasks safely: $($_.Exception.Message)"
}

foreach ($shortcut in @(
    (Join-Path $DesktopDirectory 'IUH Schedule.lnk'),
    (Join-Path $StartMenuDirectory 'IUH Schedule.lnk'),
    (Join-Path $StartMenuDirectory 'Uninstall IUH Schedule.lnk')
)) {
    if (Test-Path -LiteralPath $shortcut -PathType Leaf) { Remove-Item -LiteralPath $shortcut -Force }
}
if (Test-Path -LiteralPath $StartMenuDirectory -PathType Container) {
    if (@(Get-ChildItem -LiteralPath $StartMenuDirectory -Force).Count -eq 0) {
        Remove-Item -LiteralPath $StartMenuDirectory -Force
    }
}
if (Test-Path -LiteralPath $InstallDirectory -PathType Container) {
    foreach ($ownedFile in @('IuhSchedule.App.exe', 'install-owned.marker')) {
        $ownedPath = Join-Path $InstallDirectory $ownedFile
        if (Test-Path -LiteralPath $ownedPath -PathType Leaf) { Remove-Item -LiteralPath $ownedPath -Force }
    }
    if (@(Get-ChildItem -LiteralPath $InstallDirectory -Force).Count -eq 0) {
        Remove-Item -LiteralPath $InstallDirectory -Force
    }
}
# Tools are app-owned, while the parent IUHSchedule directory also contains
# user data and is intentionally preserved. Remove only known app files.
foreach ($toolName in @('Uninstall-IUHSchedule.cmd', 'Uninstall-IUHSchedule.ps1', 'Rollback-IUHSchedule.ps1', 'package-manifest.json')) {
    $toolPath = Join-Path $ToolsDirectory $toolName
    if (Test-Path -LiteralPath $toolPath -PathType Leaf) { Remove-Item -LiteralPath $toolPath -Force }
}
if (Test-Path -LiteralPath $ToolsDirectory -PathType Container) {
    $remainingTools = Get-ChildItem -LiteralPath $ToolsDirectory -Force
    if (@($remainingTools).Count -eq 0) { Remove-Item -LiteralPath $ToolsDirectory -Force }
}

Write-Output "Uninstalled: $InstallDirectory"
Write-Output 'User data was preserved.'
if (-not $NoMessage) {
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show('IUH Schedule was uninstalled. User schedule data was kept.', 'IUH Schedule', 'OK', 'Information') | Out-Null
}
