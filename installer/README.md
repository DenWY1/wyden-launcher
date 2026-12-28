# Wyden Launcher - Installer & Dependency Bootstrapper

This directory contains the Windows distribution pipeline for **Wyden Launcher `0.2.0-beta`**.

## Files

- `WydenSetup.iss` - Inno Setup 6.2+ installer script with built-in dependency checks, proper UAC elevation for missing system runtimes, and single-instance mutex awareness (`Local\WydenLauncher_SingleInstance_v1`):
  - Checks **Microsoft Visual C++ 2015-2022 Redistributable (x64)** (`https://aka.ms/vs/17/release/vc_redist.x64.exe`) and requests UAC (`ShellExec('runas')` + post-install verification) only if missing.
  - Checks **.NET 10.0 Desktop Runtime (x64)** across `Program Files\dotnet`, `%LocalAppData%\Microsoft\dotnet`, `%USERPROFILE%\.dotnet`, and `DOTNET_ROOT` (skipped entirely in `SELF_CONTAINED` builds).
  - Supports **Russian** and **English**, displays the **GPL-3.0** license (`../LICENSE`), embeds `wyden.ico`, sets PE version metadata, installs per-user by default without requiring admin rights, preserves existing desktop shortcut placement on upgrades, and keeps `%AppData%\Wyden` on uninstall unless the user explicitly confirms removal.
  - Java runtimes (Azul Zulu / Eclipse Temurin 8, 11, 16, 17, 21, and 25) are downloaded automatically by the launcher itself per Minecraft version.
- `WydenBootstrapper.ps1` - Standalone PowerShell bootstrapper suitable for hosting at `https://wydenmc.net/install.ps1` (skips `.NET 10` install when `latest.json` reports `self-contained`, requests UAC for VC++ only when missing, verifies SHA-256, extracts Wyden, and creates shortcuts).
- `prepare-release.ps1` - Build script that publishes `win-x64`, packages `Wyden-<version>-win-x64.zip`, compiles `WydenSetup-<version>-win-x64.exe` via `ISCC.exe`, and generates `SHA256SUMS.txt` and `latest.json` (including both `installerUrl` and `downloadUrl`).

## Hosting Layout for `wydenmc.net`

Publish the files from `installer/output/` to:

```text
https://wydenmc.net/releases/latest.json
https://wydenmc.net/releases/0.2.0-beta/WydenSetup-0.2.0-beta-win-x64.exe
https://wydenmc.net/releases/0.2.0-beta/Wyden-0.2.0-beta-win-x64.zip
https://wydenmc.net/releases/0.2.0-beta/SHA256SUMS.txt
https://wydenmc.net/install.ps1   (copy of WydenBootstrapper.ps1)
```

## Building Locally

Install [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`), then run:

```powershell
# 1. Recommended for beta: self-contained offline installer (.NET 10 bundled inside)
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\prepare-release.ps1 -Version 0.2.0-beta -Mode BundledSelfContained

# 2. Compact framework-dependent installer (auto-downloads .NET 10 + VC++ if missing)
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\prepare-release.ps1 -Version 0.2.0-beta -Mode BundledFrameworkDependent

# 3. Thin online web-bootstrapper (fetches ZIP from wydenmc.net + installs missing runtimes)
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\prepare-release.ps1 -Version 0.2.0-beta -Mode WebBootstrapper
```
