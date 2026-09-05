[CmdletBinding()]
param(
    [string]$InstallDirectory = (Join-Path $env:LOCALAPPDATA 'Programs\IUH Schedule'),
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
                throw "IUH Schedule is still running and did not close gracefully: PID $($process.Id). Rollback was aborted to preserve unsaved state."
            }
        }
    }
}

$InstallDirectory = Resolve-FullPath $InstallDirectory
$installedExe = Join-Path $InstallDirectory 'IuhSchedule.App.exe'
$ownershipMarker = Join-Path $InstallDirectory 'install-owned.marker'
if (-not (Test-Path -LiteralPath $ownershipMarker -PathType Leaf)) {
    throw "Refusing rollback in an unowned installation directory: $InstallDirectory"
}
$backupDirectory = Join-Path $InstallDirectory 'Backups'
if (-not (Test-Path -LiteralPath $backupDirectory -PathType Container)) {
    throw "No rollback backups were found: $backupDirectory"
}

$backup = Get-ChildItem -LiteralPath $backupDirectory -Filter 'IuhSchedule.App.*.exe' -File |
    Sort-Object LastWriteTimeUtc -Descending |
    Select-Object -First 1
if (-not $backup) { throw "No rollback backups were found: $backupDirectory" }

$sidecar = "$($backup.FullName).sha256"
if (-not (Test-Path -LiteralPath $sidecar -PathType Leaf)) {
    throw "Rollback backup is missing its required hash sidecar: $sidecar"
}
if (Test-Path -LiteralPath $sidecar -PathType Leaf) {
    $line = Get-Content -LiteralPath $sidecar |
        Where-Object { $_ -match '^\s*([0-9A-Fa-f]{64})\s+' } |
        Select-Object -First 1
    if (-not $line) { throw "Rollback hash file is invalid: $sidecar" }
    $expectedHash = [regex]::Match($line, '^\s*([0-9A-Fa-f]{64})').Groups[1].Value.ToUpperInvariant()
    $actualHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $backup.FullName).Hash.ToUpperInvariant()
    if ($expectedHash -ne $actualHash) { throw "Rollback backup hash mismatch: $($backup.FullName)" }
}

Stop-InstalledProcess $installedExe
$stagingRoot = Join-Path ([IO.Path]::GetTempPath()) "iuh-schedule-rollback-$([Guid]::NewGuid().ToString('N'))"
try {
    New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
    $stagedExe = Join-Path $stagingRoot 'IuhSchedule.App.exe'
    Copy-Item -LiteralPath $backup.FullName -Destination $stagedExe -Force
    $swapPath = Join-Path $InstallDirectory ".IuhSchedule.App.rollback.$([Guid]::NewGuid().ToString('N')).tmp"
    Copy-Item -LiteralPath $stagedExe -Destination $swapPath -Force
    Move-Item -LiteralPath $swapPath -Destination $installedExe -Force
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $installedExe).Hash.ToUpperInvariant()
    Write-Output "Rolled back: $installedExe"
    Write-Output "Source backup: $($backup.FullName)"
    Write-Output "SHA256: $hash"
    if (-not $NoLaunch -and $env:IUH_SETUP_QUIET_TEST -ne '1') {
        Start-Process -FilePath $installedExe
    }
}
finally {
    if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
}
