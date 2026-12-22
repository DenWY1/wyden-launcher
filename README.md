# Wyden Launcher

Native Windows desktop launcher for Minecraft built with C#, .NET 10, and Avalonia UI (Skia rendering, zero Electron/WebView).

**Website:** [wydenmc.net](https://wydenmc.net)

## Features

- **Instances & Mod Loaders:** Vanilla, Fabric, Forge, and NeoForge installation with strict Minecraft/loader version compatibility, collections, smooth drag-and-drop ordering, cloning, safe deletion (Recycle Bin), and selective `.mrpack` / `.zip` export.
- **Mod & Content Catalog:** Modrinth API v2 and CurseForge Core API search covering Mods, Modpacks, Resource Packs, Shaders, and **Datapacks** with paged (`25` / `50` / `100`) or infinite feed browsing, category/environment/open-source filters, automatic dependency installation, version switching, and one-click updates.
- **Native 3D Character Viewport:** Interactive 360° skin and cape renderer built directly on Skia (Classic/Slim arm models, overlay layers, Microsoft Capes API equip/hide).
- **Accounts:** Microsoft Live Device Code OAuth (with optional custom Azure App Client ID), Ely.by / Yggdrasil (`authlib-injector`), and offline profiles. Tokens and API keys are encrypted at rest via Windows DPAPI.
- **Automatic Java Management:** Detects required Java major versions from Mojang metadata and downloads portable Eclipse Temurin (Adoptium) builds on demand.
- **Settings Sync, Servers, Backups & Importer:** Key-level `options.txt` and `servers.dat` sync across instances, live server pinging with quick join and drag-and-drop reordering, ZIP world backups, cross-instance screenshots gallery, and import from Prism/MultiMC, Modrinth App, CurseForge, ATLauncher, TLauncher, and `.minecraft`.
- **Diagnostics:** Live game log console, rule-based offline crash analyzer, rotating `launcher.log`, and an optional OpenAI-compatible assistant (Ollama, LM Studio, or external API; disabled by default).
- **Coming Soon:** Local Minecraft server hosting panel and online social features (friends, presence, chat).

## Repository Structure

```text
src/
  Wyden.Core/            Domain models and service interfaces (no UI dependencies)
  Wyden.Infrastructure/  Launch pipeline, loaders, catalog APIs, auth, SQLite, backups, diagnostics
  Wyden.UI/              Avalonia UI views, ViewModels, themes, localization (RU/EN), 3D renderer
tests/
  Wyden.Tests/           xUnit test suite (security, sync, compatibility, crash analysis, updater)
installer/               Windows Inno Setup installer, PowerShell bootstrapper, and release scripts
```

## Building from Source

### Requirements
- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) *(optional — only needed to compile `WydenSetup.exe`)*

### Build, Test & Run
```powershell
dotnet build Wyden.sln -c Debug
dotnet test Wyden.sln -c Debug
dotnet run --project src/Wyden.UI/Wyden.UI.csproj
```

### Packaging a Windows Release
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\prepare-release.ps1 -Version 0.1.0-beta -Mode BundledSelfContained
```

To use CurseForge API features in local development, enter your key in **Settings → Integrations → Use custom CurseForge API Key**, copy `Directory.Build.secrets.props.example` to `Directory.Build.secrets.props` (git-ignored), or set the `CURSEFORGE_API_KEY` / `WYDEN_CURSEFORGE_API_KEY` environment variable.

## Code Signing

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

See [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md) for our release build provenance, signing scope, team roles, privacy policy, and verification instructions.

## Licensing

- **Client application (this repository):** Licensed under the **GNU General Public License v3.0 (GPL-3.0)** — see [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
- **Backend / server services:** Online infrastructure hosted under `wydenmc.net` (future sync, social, and server services) is **All Rights Reserved (ARR)** and is not part of this repository.

## Legal Notice

Wyden Launcher is an independent project and is not affiliated with, endorsed by, or associated with Mojang AB or Microsoft Corporation. Minecraft is a trademark of Mojang Synergies AB.
