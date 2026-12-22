# Wyden Launcher

A native Windows Minecraft launcher written in C# (.NET 10) and Avalonia UI. Everything renders on Skia - no Electron, no WebView bloat.

Website: https://wydenmc.net

## What's in it

**Instances & loaders**
Installs Vanilla, Fabric, Forge, and NeoForge with strict Minecraft/loader version checks. You can group packs into collections, reorder them via drag-and-drop, clone setups, or export only specific files to `.mrpack` / `.zip`. Deleting an instance sends it to the Recycle Bin instead of wiping it permanently.

**Modrinth & CurseForge**
Browse mods, modpacks, resource packs, shaders, and datapacks directly inside the launcher. Dependencies get pulled automatically. You can swap versions anytime, update in one click, and filter by category, client/server side, or open-source license.

**Accounts & Java**
Supports Microsoft login via Device Code OAuth (you can plug in your own Azure App Client ID if you want), Ely.by / Yggdrasil through `authlib-injector`, and offline profiles. Tokens and API keys stay encrypted locally with Windows DPAPI. Java doesn't need manual setup either - the launcher reads Mojang's metadata and grabs a portable Eclipse Temurin build for whatever version the pack asks for.

**Skins, worlds & sync**
Skins and capes render in 3D straight on Skia (Classic/Slim arms, overlay layers, plus equipping or hiding Microsoft capes). You can sync specific `options.txt` keys and `servers.dat` across packs, ping servers and jump right in, back up worlds to ZIP, and view screenshots from every instance in one place.

**Import & debugging**
If you're moving from Prism/MultiMC, Modrinth App, CurseForge, ATLauncher, TLauncher, or a plain `.minecraft` folder, you can import your setups directly. When something crashes, there's a live log console, an offline crash analyzer, and an optional OpenAI-compatible helper (Ollama, LM Studio, or an external API - off by default).

## Coming soon

Local Minecraft server hosting panel and online social features (friends, presence, chat).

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
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\prepare-release.ps1 -Version 0.1.3-beta -Mode BundledSelfContained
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
