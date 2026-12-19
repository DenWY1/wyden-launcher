<#
.SYNOPSIS
    Wyden Launcher Windows x64 Bootstrapper.
    Checks and installs required runtimes (VC++ Redistributable x64, and .NET 10 Desktop Runtime x64 when needed),
    downloads Wyden Launcher from wydenmc.net, verifies SHA-256, and creates shortcuts.

.NOTES
    Intended to be hosted at https://wydenmc.net/install.ps1 once the website is live.
    Does not require administrator privileges when installing .NET into user scope (or when the release is self-contained).
#>
[CmdletBinding()]
param(
    [string]$ManifestUrl = 'https://wydenmc.net/releases/latest.json',
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\Wyden'),
    [switch]$NoDesktopShortcut,
    [switch]$LaunchAfterInstall
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-DotNet10DesktopInstalled {
    $candidates = @(
        (Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App'),
        (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\shared\Microsoft.WindowsDesktop.App'),
        (Join-Path $env:USERPROFILE '.dotnet\shared\Microsoft.WindowsDesktop.App')
    )
    if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
        $candidates += (Join-Path $env:DOTNET_ROOT 'shared\Microsoft.WindowsDesktop.App')
    }
    foreach ($dir in $candidates) {
        if (Test-Path $dir) {
            $match = Get-ChildItem -Path $dir -Directory -Filter '10.0.*' -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($null -ne $match) { return $true }
        }
    }
    return $false
}

function Test-VcRedistX64Installed {
    $keyPath = 'HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64'
    if (Test-Path $keyPath) {
        $val = (Get-ItemProperty -Path $keyPath -Name Installed -ErrorAction SilentlyContinue).Installed
        return ($val -eq 1)
    }
    return $false
}

function Install-DotNet10DesktopUserScope {
    Write-Host '[Wyden] Downloading .NET 10 Desktop Runtime (x64)...' -ForegroundColor Cyan
    $tempScript = Join-Path $env:TEMP 'wyden-dotnet-install.ps1'
    $dotnetDir = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
    Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $tempScript -UseBasicParsing
    & $tempScript -Channel '10.0' -Runtime 'windowsdesktop' -Architecture 'x64' -InstallDir $dotnetDir -NoPath
    Remove-Item $tempScript -Force -ErrorAction SilentlyContinue

    $currentUserRoot = [Environment]::GetEnvironmentVariable('DOTNET_ROOT', 'User')
    if ([string]::IsNullOrWhiteSpace($currentUserRoot)) {
        [Environment]::SetEnvironmentVariable('DOTNET_ROOT', $dotnetDir, 'User')
    }
    Write-Host "[Wyden] .NET 10 Desktop Runtime installed to $dotnetDir" -ForegroundColor Green
}

function Install-VcRedistIfMissing {
    if (Test-VcRedistX64Installed) {
        Write-Host '[Wyden] Microsoft Visual C++ Redistributable (x64): OK' -ForegroundColor DarkGray
        return
    }

    Write-Host '[Wyden] Downloading Visual C++ Redistributable (x64)...' -ForegroundColor Cyan
    $vcExe = Join-Path $env:TEMP 'wyden-vc_redist.x64.exe'
    Invoke-WebRequest -Uri 'https://aka.ms/vs/17/release/vc_redist.x64.exe' -OutFile $vcExe -UseBasicParsing
    try {
        if (Test-IsAdministrator) {
            $proc = Start-Process -FilePath $vcExe -ArgumentList '/install', '/quiet', '/norestart' -Wait -PassThru
        } else {
            Write-Host '[Wyden] Requesting administrator permission (UAC) for Visual C++ Redistributable...' -ForegroundColor Yellow
            $proc = Start-Process -FilePath $vcExe -ArgumentList '/install', '/passive', '/norestart' -Verb RunAs -Wait -PassThru
        }
        if ($proc.ExitCode -notin @(0, 1638, 3010)) {
            throw "Visual C++ Redistributable installer failed with exit code $($proc.ExitCode)."
        }
    } finally {
        Remove-Item $vcExe -Force -ErrorAction SilentlyContinue
    }
    Write-Host '[Wyden] Visual C++ Redistributable (x64) installed.' -ForegroundColor Green
}

function New-WydenShortcut {
    param(
        [string]$ShortcutPath,
        [string]$TargetExe,
        [string]$WorkingDir
    )
    $shell = New-Object -ComObject WScript.Shell
    $sc = $shell.CreateShortcut($ShortcutPath)
    $sc.TargetPath = $TargetExe
    $sc.WorkingDirectory = $WorkingDir
    $sc.IconLocation = "$TargetExe,0"
    $sc.Description = 'Wyden Launcher for Minecraft'
    $sc.Save()
}

Write-Host '=== Wyden Launcher Bootstrapper ===' -ForegroundColor White

# 1. Fetch release manifest from wydenmc.net first (so we know whether the release is self-contained)
Write-Host "[Wyden] Checking latest release at $ManifestUrl ..." -ForegroundColor Cyan
$manifest = Invoke-RestMethod -Uri $ManifestUrl -UseBasicParsing
if ([string]::IsNullOrWhiteSpace($manifest.downloadUrl)) {
    throw 'Release manifest does not contain a valid downloadUrl.'
}

$isSelfContained = ($manifest.PSObject.Properties.Name -contains 'runtime') -and ($manifest.runtime -eq 'self-contained')

# 2. Verify / install system dependencies
Install-VcRedistIfMissing
if (-not $isSelfContained) {
    if (-not (Test-DotNet10DesktopInstalled)) {
        Install-DotNet10DesktopUserScope
    } else {
        Write-Host '[Wyden] .NET 10 Desktop Runtime (x64): OK' -ForegroundColor DarkGray
    }
} else {
    Write-Host '[Wyden] Self-contained release: external .NET 10 runtime not required.' -ForegroundColor DarkGray
}

# 3. Download portable ZIP archive
$version = if ($manifest.version) { $manifest.version } else { 'latest' }
$zipPath = Join-Path $env:TEMP "Wyden-$version-win-x64.zip"

Write-Host "[Wyden] Downloading Wyden Launcher $version ..." -ForegroundColor Cyan
Invoke-WebRequest -Uri $manifest.downloadUrl -OutFile $zipPath -UseBasicParsing

# 4. Verify SHA-256 checksum
if (-not [string]::IsNullOrWhiteSpace($manifest.sha256)) {
    $actualHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $expectedHash = $manifest.sha256.Trim().ToLowerInvariant()
    if ($actualHash -ne $expectedHash) {
        Remove-Item $zipPath -Force -ErrorAction SilentlyContinue
        throw "SHA-256 verification failed! Expected $expectedHash, got $actualHash."
    }
    Write-Host '[Wyden] SHA-256 integrity check passed.' -ForegroundColor Green
}

# 5. Stop running instance & extract safely
Get-Process -Name 'WyDen' -ErrorAction SilentlyContinue | Stop-Process -Force
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Expand-Archive -LiteralPath $zipPath -DestinationPath $InstallDir -Force
Remove-Item $zipPath -Force -ErrorAction SilentlyContinue

$exePath = Join-Path $InstallDir 'WyDen.exe'
if (-not (Test-Path $exePath)) {
    throw "Installation completed, but $exePath was not found."
}

# 6. Create Start Menu and optional Desktop shortcuts
$startMenuDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Wyden'
New-Item -ItemType Directory -Force -Path $startMenuDir | Out-Null
New-WydenShortcut -ShortcutPath (Join-Path $startMenuDir 'Wyden Launcher.lnk') -TargetExe $exePath -WorkingDir $InstallDir

if (-not $NoDesktopShortcut) {
    $desktopDir = [Environment]::GetFolderPath('Desktop')
    New-WydenShortcut -ShortcutPath (Join-Path $desktopDir 'Wyden Launcher.lnk') -TargetExe $exePath -WorkingDir $InstallDir
}

Write-Host "[Wyden] Wyden Launcher $version installed to $InstallDir" -ForegroundColor Green

if ($LaunchAfterInstall) {
    Start-Process -FilePath $exePath -WorkingDirectory $InstallDir
}
