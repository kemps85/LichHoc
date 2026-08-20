$ErrorActionPreference = 'Stop'

$installDirectory = Join-Path $env:LOCALAPPDATA 'Programs\IUH Schedule'
$startMenuDirectory = Join-Path ([Environment]::GetFolderPath('Programs')) 'IUH Schedule'
$desktopShortcut = Join-Path ([Environment]::GetFolderPath('Desktop')) 'IUH Schedule.lnk'

Get-Process -Name 'IuhSchedule.App' -ErrorAction SilentlyContinue | Stop-Process -Force
Get-ScheduledTask -TaskPath '\IUH Schedule\' -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false

if (Test-Path -LiteralPath $desktopShortcut) {
    Remove-Item -LiteralPath $desktopShortcut -Force
}
if (Test-Path -LiteralPath $startMenuDirectory) {
    Remove-Item -LiteralPath $startMenuDirectory -Recurse -Force
}
if (Test-Path -LiteralPath $installDirectory) {
    Remove-Item -LiteralPath $installDirectory -Recurse -Force
}

Add-Type -AssemblyName PresentationFramework
[System.Windows.MessageBox]::Show('Đã gỡ IUH Schedule. Dữ liệu lịch vẫn được giữ tại %LOCALAPPDATA%\IUHSchedule.', 'IUH Schedule', 'OK', 'Information') | Out-Null

