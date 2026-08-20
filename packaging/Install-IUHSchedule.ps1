$ErrorActionPreference = 'Stop'

$sourceExe = Join-Path $PSScriptRoot 'IuhSchedule.App.exe'
if (-not (Test-Path -LiteralPath $sourceExe)) {
    throw 'Không tìm thấy IuhSchedule.App.exe trong gói cài đặt.'
}

Get-Process -Name 'IuhSchedule.App' -ErrorAction SilentlyContinue | Stop-Process -Force

$installDirectory = Join-Path $env:LOCALAPPDATA 'Programs\IUH Schedule'
$toolsDirectory = Join-Path $env:LOCALAPPDATA 'IUHSchedule\Tools'
$startMenuDirectory = Join-Path ([Environment]::GetFolderPath('Programs')) 'IUH Schedule'
$desktopDirectory = [Environment]::GetFolderPath('Desktop')

New-Item -ItemType Directory -Path $installDirectory -Force | Out-Null
New-Item -ItemType Directory -Path $toolsDirectory -Force | Out-Null
New-Item -ItemType Directory -Path $startMenuDirectory -Force | Out-Null

$installedExe = Join-Path $installDirectory 'IuhSchedule.App.exe'
Copy-Item -LiteralPath $sourceExe -Destination $installedExe -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Uninstall-IUHSchedule.cmd') -Destination $toolsDirectory -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Uninstall-IUHSchedule.ps1') -Destination $toolsDirectory -Force

$shell = New-Object -ComObject WScript.Shell
function New-IuhShortcut([string]$shortcutPath, [string]$targetPath, [string]$arguments = '') {
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $targetPath
    $shortcut.Arguments = $arguments
    $workingDirectory = Split-Path -Parent $targetPath
    $shortcut.WorkingDirectory = if ([string]::IsNullOrWhiteSpace($workingDirectory)) { $installDirectory } else { $workingDirectory }
    $shortcut.IconLocation = "$installedExe,0"
    $shortcut.Save()
}

New-IuhShortcut (Join-Path $startMenuDirectory 'IUH Schedule.lnk') $installedExe
New-IuhShortcut (Join-Path $desktopDirectory 'IUH Schedule.lnk') $installedExe
$windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
New-IuhShortcut (Join-Path $startMenuDirectory 'Go cai dat IUH Schedule.lnk') $windowsPowerShell "-NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $toolsDirectory 'Uninstall-IUHSchedule.ps1')`""

if ($env:IUH_SETUP_QUIET_TEST -ne '1') {
    Start-Process -FilePath $installedExe
}





