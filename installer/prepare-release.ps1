<#
.SYNOPSIS
    Release packaging helper for Wyden Launcher (Windows x64).
    Publishes win-x64, packages portable ZIP, compiles Inno Setup installer (WydenSetup.iss),
    and writes SHA256SUMS.txt and latest.json for wydenmc.net / GitHub Releases.

.EXAMPLE
    # Self-contained installer (default recommended — .NET 10 bundled, zero .NET download):
    .\installer\prepare-release.ps1 -Version 0.1.0-beta -Mode BundledSelfContained

    # Framework-dependent installer (smaller, auto-downloads .NET 10 + VC++ if missing):
    .\installer\prepare-release.ps1 -Version 0.1.0-beta -Mode BundledFrameworkDependent

    # Thin online bootstrapper (downloads app ZIP from wydenmc.net + auto-installs dependencies):
    .\installer\prepare-release.ps1 -Version 0.1.0-beta -Mode WebBootstrapper
#>
[CmdletBinding()]
param(
    [string]$Version = '0.1.3-beta',
    [ValidateSet('BundledSelfContained', 'BundledFrameworkDependent', 'WebBootstrapper')]
    [string]$Mode = 'BundledSelfContained',
    [string]$BaseDownloadUrl = 'https://wydenmc.net/releases',
    [string]$ReleaseNotesUrl = 'https://wydenmc.net',
    [switch]$SkipInnoSetup,
    [switch]$RequireInnoSetup
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function ConvertTo-NumericVersion {
    param([string]$SemVer)
    $core = ($SemVer -split '[-+]')[0]
    $parts = @($core -split '\.' | Where-Object { $_ -match '^\d+$' })
    while ($parts.Count -lt 4) { $parts += '0' }
    return ($parts[0..3] -join '.')
}

function Find-InnoSetupCompiler {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    foreach ($candidate in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($candidate) -and (Test-Path $candidate)) {
            return $candidate
        }
    }
    $cmd = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($null -ne $cmd) {
        return $cmd.Source
    }
    return $null
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$uiProj = Join-Path $repoRoot 'src\Wyden.UI\Wyden.UI.csproj'
$stagingDir = Join-Path $PSScriptRoot 'staging\win-x64'
$outputDir = Join-Path $PSScriptRoot 'output'
$issPath = Join-Path $PSScriptRoot 'WydenSetup.iss'
$numericVersion = ConvertTo-NumericVersion -SemVer $Version
$channel = if ($Version -match 'beta|alpha|rc|preview') { 'beta' } else { 'stable' }

$dotnetExe = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnetExe)) {
    $dotnetExe = 'dotnet'
} else {
    $env:DOTNET_ROOT = Join-Path $env:USERPROFILE '.dotnet'
    $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
}

if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null
New-Item -ItemType Directory -Force -Path $outputDir | Out-Null

$selfContained = ($Mode -eq 'BundledSelfContained')
$publishArgs = @(
    'publish', $uiProj,
    '-c', 'Release',
    '-r', 'win-x64',
    "--self-contained:$($selfContained.ToString().ToLowerInvariant())",
    '-p:PublishReadyToRun=true',
    '-p:DebugType=none',
    '-p:DebugSymbols=false',
    "-p:Version=$Version",
    "-p:AssemblyVersion=$numericVersion",
    "-p:FileVersion=$numericVersion",
    '-o', $stagingDir
)

Write-Host "[Release] Publishing Wyden Launcher $Version ($Mode, PE=$numericVersion)..." -ForegroundColor Cyan
& $dotnetExe @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

# Create portable / web-bootstrapper ZIP archive
$zipName = "Wyden-$Version-win-x64.zip"
$zipPath = Join-Path $outputDir $zipName
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $stagingDir '*') -DestinationPath $zipPath -CompressionLevel Optimal

$zipHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$zipSize = (Get-Item $zipPath).Length
Write-Host "[Release] Created $zipPath ($zipSize bytes, SHA-256: $zipHash)" -ForegroundColor Green

# Optional / required Inno Setup compilation
$installerName = if ($Mode -eq 'WebBootstrapper') {
    "WydenSetup-$Version-online-x64.exe"
} else {
    "WydenSetup-$Version-win-x64.exe"
}
$installerPath = Join-Path $outputDir $installerName
$installerHash = $null
$installerSize = $null

if (-not $SkipInnoSetup) {
    $iscc = Find-InnoSetupCompiler
    if ($null -eq $iscc) {
        if ($RequireInnoSetup) {
            throw 'Inno Setup 6 (ISCC.exe) is required but was not found.'
        }
        Write-Warning 'Inno Setup 6 (ISCC.exe) not found. Skipping WydenSetup.exe compilation.'
    } else {
        if (Test-Path $installerPath) { Remove-Item $installerPath -Force }

        $isccArgs = @(
            "/DAppVersion=$Version",
            "/DAppNumericVersion=$numericVersion",
            "/DBaseDownloadUrl=$BaseDownloadUrl"
        )
        if ($Mode -eq 'BundledSelfContained') {
            $isccArgs += '/DSELF_CONTAINED'
        } elseif ($Mode -eq 'WebBootstrapper') {
            $isccArgs += '/DWEB_BOOTSTRAPPER'
            $isccArgs += "/DAppZipSha256=$zipHash"
        }
        $isccArgs += $issPath

        Write-Host "[Release] Compiling Inno Setup installer via $iscc ..." -ForegroundColor Cyan
        & $iscc @isccArgs
        if ($LASTEXITCODE -ne 0) { throw "ISCC.exe failed with exit code $LASTEXITCODE." }
        if (-not (Test-Path $installerPath)) {
            throw "ISCC.exe succeeded, but expected installer was not found at $installerPath."
        }

        $installerHash = (Get-FileHash -Path $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $installerSize = (Get-Item $installerPath).Length
        Write-Host "[Release] Created $installerPath ($installerSize bytes, SHA-256: $installerHash)" -ForegroundColor Green
    }
}

# Write SHA256SUMS.txt covering both portable ZIP and setup EXE (when built)
$checksumLines = @("$zipHash  $zipName")
if (-not [string]::IsNullOrWhiteSpace($installerHash)) {
    $checksumLines += "$installerHash  $installerName"
}
Set-Content -Path (Join-Path $outputDir 'SHA256SUMS.txt') -Value $checksumLines -Encoding UTF8

# Write latest.json manifest for wydenmc.net/releases/
$baseTrimmed = $BaseDownloadUrl.TrimEnd('/')
$manifestObj = [ordered]@{
    version         = $Version
    channel         = $channel
    publishedAt     = (Get-Date).ToUniversalTime().ToString('o')
    downloadUrl     = "$baseTrimmed/$Version/$zipName"
    sha256          = $zipHash
    sizeBytes       = $zipSize
    runtime         = if ($selfContained) { 'self-contained' } else { 'dotnet-desktop-10.0-x64' }
    releaseNotesUrl = $ReleaseNotesUrl
}
if (-not [string]::IsNullOrWhiteSpace($installerHash)) {
    $manifestObj['installerUrl'] = "$baseTrimmed/$Version/$installerName"
    $manifestObj['installerSha256'] = $installerHash
    $manifestObj['installerSizeBytes'] = $installerSize
}
$manifestObj | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $outputDir 'latest.json') -Encoding UTF8

Write-Host "[Release] Manifests written to $outputDir (SHA256SUMS.txt, latest.json)" -ForegroundColor Green
