[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PackageDirectory
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($PackageDirectory)
if (-not (Test-Path -LiteralPath $root -PathType Container)) { throw "Package directory does not exist: $root" }

$required = @(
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
foreach ($name in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $root $name) -PathType Leaf)) { throw "Required file missing: $name" }
}

$allowed = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($name in $required) { [void]$allowed.Add($name) }
foreach ($entry in Get-ChildItem -LiteralPath $root -Force -Recurse) {
    if ($entry.PSIsContainer) { throw "Package contains an unexpected directory: $($entry.FullName)" }
    $relative = $entry.FullName.Substring($root.Length).TrimStart('\', '/').Replace('\', '/')
    if (-not $allowed.Contains($relative)) { throw "Package contains an unexpected file: $relative" }
    if ($relative -match '(^|/)(Data|Backups|ThemeAssets|ImportedFiles|ImportedThemes)(/|$)|iuh-schedule\.db(-wal|-shm)?$|userdata|reminder-sync') {
        throw "Package contains personal UserData: $relative"
    }
}

$exe = Join-Path $root 'IuhSchedule.App.exe'
$size = (Get-Item -LiteralPath $exe).Length
if ($size -lt 10MB) { throw "Executable is unexpectedly small: $size bytes." }
$expected = (Get-Content -LiteralPath (Join-Path $root 'SHA256SUMS.txt') -Raw).Trim().Split()[0].ToUpperInvariant()
if ($expected -notmatch '^[0-9A-F]{64}$') { throw 'SHA256SUMS.txt does not contain a valid executable hash.' }
$actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash.ToUpperInvariant()
if ($expected -ne $actual) { throw 'SHA256SUMS.txt does not match the executable.' }

$manifest = Get-Content -LiteralPath (Join-Path $root 'package-manifest.json') -Raw | ConvertFrom-Json
if ($manifest.FormatVersion -ne 1 -or $manifest.Runtime -ne 'win-x64' -or $manifest.SelfContained -ne $true) {
    throw 'package-manifest.json is not a supported self-contained win-x64 manifest.'
}
if ($manifest.SourceProjectSha256 -notmatch '^[0-9A-Fa-f]{64}$') { throw 'package-manifest.json has no source project hash.' }
if ($manifest.SourceFingerprintSha256 -notmatch '^[0-9A-Fa-f]{64}$') { throw 'package-manifest.json has no complete source fingerprint.' }

Write-Output "Package OK: $root"
Write-Output "Executable bytes: $size"
Write-Output "SHA256: $actual"
