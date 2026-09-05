[CmdletBinding()]
param(
    [string]$InstallDirectory = (Join-Path $env:LOCALAPPDATA 'Programs\IUH Schedule'),
    [string]$ToolsDirectory = (Join-Path $env:LOCALAPPDATA 'IUHSchedule\Tools'),
    [string]$StartMenuDirectory = (Join-Path ([Environment]::GetFolderPath('Programs')) 'IUH Schedule'),
    [string]$DesktopDirectory = [Environment]::GetFolderPath('Desktop'),
    [switch]$NoLaunch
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
                throw "IUH Schedule is still running and did not close gracefully: PID $($process.Id). Installation was aborted to preserve unsaved state."
            }
        }
    }
}

$sourceExe = Join-Path $PSScriptRoot 'IuhSchedule.App.exe'
if (-not (Test-Path -LiteralPath $sourceExe -PathType Leaf)) {
    throw 'IuhSchedule.App.exe was not found in this package.'
}
$packageMarker = Join-Path $PSScriptRoot 'package-owned.marker'
if (-not (Test-Path -LiteralPath $packageMarker -PathType Leaf)) {
    throw 'Package ownership marker is missing; refusing installation from an unverified directory.'
}
$requiredPackageFiles = @('Uninstall-IUHSchedule.cmd', 'Uninstall-IUHSchedule.ps1', 'Rollback-IUHSchedule.ps1', 'package-manifest.json')
$requiredToolFiles = @('Uninstall-IUHSchedule.cmd', 'Uninstall-IUHSchedule.ps1', 'Rollback-IUHSchedule.ps1')
foreach ($name in $requiredPackageFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot $name) -PathType Leaf)) {
        throw "Package file missing: $name"
    }
}
$requiredPayloadFiles = @(
    'IuhSchedule.App.exe',
    'portable.flag',
    'README.md',
    'SHA256SUMS.txt',
    'package-owned.marker',
    'package-manifest.json',
    'Install-IUHSchedule.ps1',
    'Install-IUHSchedule.cmd',
    'Uninstall-IUHSchedule.ps1',
    'Uninstall-IUHSchedule.cmd',
    'Rollback-IUHSchedule.ps1',
    'Verify-IUHSchedulePackage.ps1'
)
foreach ($name in $requiredPayloadFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot $name) -PathType Leaf)) {
        throw "Package payload file missing: $name"
    }
}
$allowedPayload = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($name in $requiredPayloadFiles) { [void]$allowedPayload.Add($name) }
foreach ($entry in Get-ChildItem -LiteralPath $PSScriptRoot -Force -Recurse) {
    if ($entry.PSIsContainer) { throw "Package contains an unexpected directory: $($entry.FullName)" }
    $entryDirectory = [IO.Path]::GetFullPath($entry.DirectoryName).TrimEnd('\', '/')
    $packageDirectory = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\', '/')
    if (-not [StringComparer]::OrdinalIgnoreCase.Equals($entryDirectory, $packageDirectory)) {
        throw "Package contains an unexpected directory: $($entry.FullName)"
    }
    $relative = $entry.Name
    if (-not $allowedPayload.Contains($relative)) { throw "Package contains an unexpected file: $relative" }
}

$InstallDirectory = Resolve-FullPath $InstallDirectory
$ToolsDirectory = Resolve-FullPath $ToolsDirectory
$StartMenuDirectory = Resolve-FullPath $StartMenuDirectory
$DesktopDirectory = Resolve-FullPath $DesktopDirectory
$installedExe = Join-Path $InstallDirectory 'IuhSchedule.App.exe'
$sourceHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $sourceExe).Hash.ToUpperInvariant()

$manifest = Join-Path $PSScriptRoot 'SHA256SUMS.txt'
$line = Get-Content -LiteralPath $manifest |
    Where-Object { $_ -match '^\s*([0-9A-Fa-f]{64})\s+IuhSchedule\.App\.exe\s*$' } |
    Select-Object -First 1
if (-not $line) { throw 'SHA256SUMS.txt does not contain an executable entry.' }
$expectedHash = [regex]::Match($line, '^\s*([0-9A-Fa-f]{64})').Groups[1].Value.ToUpperInvariant()
if ($expectedHash -ne $sourceHash) { throw 'Package executable hash does not match SHA256SUMS.txt.' }
$packageManifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'package-manifest.json') -Raw | ConvertFrom-Json
if (($packageManifest.FormatVersion -ne 1) -or ($packageManifest.Runtime -ne 'win-x64') -or ($packageManifest.SelfContained -ne $true) -or ($packageManifest.SourceProjectSha256 -notmatch '^[0-9A-Fa-f]{64}$') -or ($packageManifest.SourceFingerprintSha256 -notmatch '^[0-9A-Fa-f]{64}$')) {
    throw 'package-manifest.json is invalid or incomplete.'
}

$stagingRoot = Join-Path ([IO.Path]::GetTempPath()) "iuh-schedule-install-$([Guid]::NewGuid().ToString('N'))"
$backupPath = $null
try {
    New-Item -ItemType Directory -Path $InstallDirectory -Force | Out-Null
    New-Item -ItemType Directory -Path $ToolsDirectory -Force | Out-Null
    New-Item -ItemType Directory -Path $StartMenuDirectory -Force | Out-Null
    New-Item -ItemType Directory -Path $DesktopDirectory -Force | Out-Null
    New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null

    $stagedExe = Join-Path $stagingRoot 'IuhSchedule.App.exe'
    Copy-Item -LiteralPath $sourceExe -Destination $stagedExe -Force
    $stagedHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $stagedExe).Hash.ToUpperInvariant()
    if ($stagedHash -ne $sourceHash) { throw 'Staged executable hash changed during copy.' }

    Stop-InstalledProcess $installedExe

    if (Test-Path -LiteralPath $installedExe -PathType Leaf) {
        $backupDirectory = Join-Path $InstallDirectory 'Backups'
        New-Item -ItemType Directory -Path $backupDirectory -Force | Out-Null
        $stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmssfff')
        $backupPath = Join-Path $backupDirectory "IuhSchedule.App.$stamp.exe"
        Copy-Item -LiteralPath $installedExe -Destination $backupPath -Force
        $backupHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $backupPath).Hash.ToUpperInvariant()
        "$backupHash  $(Split-Path -Leaf $backupPath)" | Set-Content -LiteralPath "$backupPath.sha256" -Encoding ascii
    }

    $swapPath = Join-Path $InstallDirectory ".IuhSchedule.App.$([Guid]::NewGuid().ToString('N')).tmp"
    Copy-Item -LiteralPath $stagedExe -Destination $swapPath -Force
    try {
        Move-Item -LiteralPath $swapPath -Destination $installedExe -Force
    } catch {
        if ($backupPath -and (Test-Path -LiteralPath $backupPath -PathType Leaf)) {
            Copy-Item -LiteralPath $backupPath -Destination $installedExe -Force
        }
        throw
    }

    foreach ($name in $requiredToolFiles) {
        $sourceTool = Join-Path $PSScriptRoot $name
        Copy-Item -LiteralPath $sourceTool -Destination $ToolsDirectory -Force
    }
    [ordered]@{
        FormatVersion = 1
        InstalledAtUtc = (Get-Date).ToUniversalTime().ToString('O')
        ExecutableSha256 = $sourceHash
        InstallDirectory = $InstallDirectory
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $InstallDirectory 'install-owned.marker') -Encoding utf8

    $shell = New-Object -ComObject WScript.Shell
    function New-IuhShortcut([string]$ShortcutPath, [string]$TargetPath, [string]$Arguments = '') {
        $shortcut = $shell.CreateShortcut($ShortcutPath)
        $shortcut.TargetPath = $TargetPath
        $shortcut.Arguments = $Arguments
        $shortcut.WorkingDirectory = Split-Path -Parent $TargetPath
        $shortcut.IconLocation = "$TargetPath,0"
        $shortcut.Save()
    }
    New-IuhShortcut (Join-Path $StartMenuDirectory 'IUH Schedule.lnk') $installedExe
    New-IuhShortcut (Join-Path $DesktopDirectory 'IUH Schedule.lnk') $installedExe
    $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $uninstallScript = Join-Path $ToolsDirectory 'Uninstall-IUHSchedule.ps1'
    $uninstallArguments = "-NoProfile -ExecutionPolicy Bypass -File `"$uninstallScript`" -InstallDirectory `"$InstallDirectory`" -ToolsDirectory `"$ToolsDirectory`" -StartMenuDirectory `"$StartMenuDirectory`" -DesktopDirectory `"$DesktopDirectory`""
    New-IuhShortcut (Join-Path $StartMenuDirectory 'Uninstall IUH Schedule.lnk') $windowsPowerShell $uninstallArguments

    if ($backupPath) { Write-Output "Previous version backup: $backupPath" }
    Write-Output "Installed: $installedExe"
    Write-Output "SHA256: $sourceHash"
    if (-not $NoLaunch -and $env:IUH_SETUP_QUIET_TEST -ne '1') {
        Start-Process -FilePath $installedExe
    }
}
finally {
    if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
}
