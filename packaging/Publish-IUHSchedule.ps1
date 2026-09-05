[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\publish\win-x64-current'),
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$allowedOutputRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts\publish')) + [IO.Path]::DirectorySeparatorChar
$output = if ([IO.Path]::IsPathRooted($OutputDirectory)) {
    [IO.Path]::GetFullPath($OutputDirectory)
} else {
    # Resolve relative output paths from the repository root, not from the
    # packaging script directory. This makes README commands predictable.
    [IO.Path]::GetFullPath((Join-Path $repoRoot $OutputDirectory))
}
$output = [IO.Path]::GetFullPath($output)
if (-not $output.StartsWith($allowedOutputRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw "OutputDirectory must stay under the repository artifacts\publish directory: $allowedOutputRoot"
}
if ($output -eq $repoRoot -or $output -eq [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts\publish'))) {
    throw 'OutputDirectory must be a child package directory, not the repository or publish root.'
}
if (Test-Path -LiteralPath $output) {
    if (-not $Force) { throw "Output already exists: $output. Use -Force only after checking the exact directory." }
    $marker = Join-Path $output 'package-owned.marker'
    if (-not (Test-Path -LiteralPath $marker -PathType Leaf)) {
        throw "Refusing recursive removal of an unowned output directory: $output"
    }
}

$staging = Join-Path ([IO.Path]::GetTempPath()) "iuh-schedule-publish-$([Guid]::NewGuid().ToString('N'))"
$packageParent = Split-Path -Parent $output
$packageStage = Join-Path $packageParent ".iuh-schedule-package-$([Guid]::NewGuid().ToString('N'))"
$previousOutput = Join-Path $packageParent ".iuh-schedule-previous-$([Guid]::NewGuid().ToString('N'))"
$swapped = $false
try {
    New-Item -ItemType Directory -Path $staging -Force | Out-Null
    & dotnet publish (Join-Path $repoRoot 'src\IuhSchedule.App\IuhSchedule.App.csproj') `
        -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=None -p:DebugSymbols=false -o $staging
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

    $publishedExe = Join-Path $staging 'IuhSchedule.App.exe'
    if (-not (Test-Path -LiteralPath $publishedExe)) { throw 'dotnet publish did not create IuhSchedule.App.exe.' }
    New-Item -ItemType Directory -Path $packageStage -Force | Out-Null
    Copy-Item -LiteralPath $publishedExe -Destination (Join-Path $packageStage 'IuhSchedule.App.exe')
    New-Item -ItemType File -Path (Join-Path $packageStage 'portable.flag') -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-IUHSchedule.ps1') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-IUHSchedule.cmd') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Uninstall-IUHSchedule.ps1') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Uninstall-IUHSchedule.cmd') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Rollback-IUHSchedule.ps1') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Verify-IUHSchedulePackage.ps1') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $repoRoot 'README.md') -Destination $packageStage
    Set-Content -LiteralPath (Join-Path $packageStage 'package-owned.marker') -Value 'IUH Schedule package output owned by Publish-IUHSchedule.ps1.' -Encoding ascii

    $sourceCommit = (& git -C $repoRoot rev-parse HEAD 2>$null | Select-Object -First 1)
    $sourceCommitExit = $LASTEXITCODE
    $sourceProject = Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $repoRoot 'src\IuhSchedule.App\IuhSchedule.App.csproj')
    $sourceFiles = @(
        Get-ChildItem -LiteralPath (Join-Path $repoRoot 'src') -File -Recurse
        Get-ChildItem -LiteralPath (Join-Path $repoRoot 'tools') -File -Recurse
        Get-ChildItem -LiteralPath (Join-Path $repoRoot 'tests') -File -Recurse
        Get-ChildItem -LiteralPath (Join-Path $repoRoot 'packaging') -File -Recurse
        Get-Item -LiteralPath (Join-Path $repoRoot 'README.md')
        Get-Item -LiteralPath (Join-Path $repoRoot 'Directory.Build.props')
        Get-Item -LiteralPath (Join-Path $repoRoot 'AGENTS.md')
        Get-Item -LiteralPath (Join-Path $repoRoot 'IuhSchedule.slnx')
    ) | Where-Object { $_.FullName -notmatch '[\\/]bin[\\/]|[\\/]obj[\\/]' } | Sort-Object FullName
    $fingerprintLines = foreach ($file in $sourceFiles) {
        $relative = [IO.Path]::GetRelativePath($repoRoot, $file.FullName).Replace('\', '/')
        $fileHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash.ToUpperInvariant()
        "$relative|$fileHash"
    }
    $fingerprintBytes = [Text.Encoding]::UTF8.GetBytes(($fingerprintLines -join "`n"))
    $sourceFingerprint = ([Security.Cryptography.SHA256]::HashData($fingerprintBytes) | ForEach-Object { $_.ToString('x2') }) -join ''
    [ordered]@{
        FormatVersion = 1
        PublishedAtUtc = (Get-Date).ToUniversalTime().ToString('O')
        SourceCommit = if ($sourceCommitExit -eq 0) { $sourceCommit } else { 'unavailable' }
        SourceProjectSha256 = $sourceProject.Hash
        SourceFingerprintSha256 = $sourceFingerprint.ToUpperInvariant()
        SelfContained = $true
        Runtime = 'win-x64'
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $packageStage 'package-manifest.json') -Encoding utf8

    $hash = Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $packageStage 'IuhSchedule.App.exe')
    "{0}  IuhSchedule.App.exe" -f $hash.Hash | Set-Content -LiteralPath (Join-Path $packageStage 'SHA256SUMS.txt') -Encoding ascii
    & (Join-Path $PSScriptRoot 'Verify-IUHSchedulePackage.ps1') -PackageDirectory $packageStage
    if ($LASTEXITCODE -ne 0) { throw "Package verification failed with exit code $LASTEXITCODE." }

    if (Test-Path -LiteralPath $output) {
        Move-Item -LiteralPath $output -Destination $previousOutput
    }
    try {
        Move-Item -LiteralPath $packageStage -Destination $output
        $swapped = $true
    }
    catch {
        if (Test-Path -LiteralPath $previousOutput) {
            Move-Item -LiteralPath $previousOutput -Destination $output
        }
        throw
    }
    if (Test-Path -LiteralPath $previousOutput) {
        Remove-Item -LiteralPath $previousOutput -Recurse -Force
    }
    Write-Output "Published: $output"
    Write-Output "SHA256: $($hash.Hash)"
}
finally {
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    if (Test-Path -LiteralPath $packageStage) { Remove-Item -LiteralPath $packageStage -Recurse -Force }
    if (-not $swapped -and (Test-Path -LiteralPath $previousOutput) -and -not (Test-Path -LiteralPath $output)) {
        Move-Item -LiteralPath $previousOutput -Destination $output
    }
}
