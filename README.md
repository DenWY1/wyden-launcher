# Wyden Launcher

A native Windows Minecraft launcher written in C# (.NET 10) and Avalonia UI. Everything renders on Skia - no Electron, no WebView bloat.

Website: https://wydenmc.net

## What's in it

**Instances & loaders**
Installs Vanilla, Fabric, Quilt, Forge, and NeoForge with strict Minecraft/loader version checks. You can group packs into collections, reorder them via drag-and-drop, clone setups, take instant snapshots for one-click rollback, or export only specific files to `.mrpack` / `.zip`. Deleted instances can optionally be moved to the Recycle Bin instead of being wiped permanently.

**Modrinth & CurseForge**
Browse mods, modpacks, resource packs, shaders, and datapacks directly inside the launcher. Dependencies get pulled automatically. You can swap versions anytime, update in one click, and filter by category, client/server side, or open-source license.

**Accounts & Java**
Supports Microsoft login via Device Code OAuth (you can plug in your own Azure App Client ID if you want), Ely.by / Yggdrasil through `authlib-injector`, and offline profiles. Tokens and API keys stay encrypted locally with Windows DPAPI. Java doesn't need manual setup either - the launcher reads Mojang's metadata and grabs a portable OpenJDK build (Java 8, 11, 16, 17, 21, or 25 via Azul Zulu with Eclipse Temurin fallback) for whatever version the pack asks for.

**Skins, worlds & sync**
Skins and capes render in 3D straight on Skia (Classic/Slim arms, overlay layers, plus equipping or hiding Microsoft capes). You can sync specific `options.txt` keys and `servers.dat` across packs, ping servers and jump right in, back up worlds to ZIP, view screenshots from every instance in one place, and show your live session in Discord Rich Presence.

**Import & debugging**
If you're moving from Prism/MultiMC, Modrinth App, CurseForge, ATLauncher, TLauncher, or a plain `.minecraft` folder, you can import your setups directly. When something crashes, there's a live log console, an offline crash analyzer, step-by-step Mod Bisect to isolate broken mods, and an optional OpenAI-compatible helper (Ollama, LM Studio, or an external API - off by default).

**Local servers (Developer Mode)**
Run local Minecraft servers directly on your PC across 15 cores (Vanilla, Paper, Purpur, Spigot, Folia, Fabric, Quilt, Forge, NeoForge, plus hybrid plugin+mod cores like Mohist, Youer, Banner, and Arclight) with a live console, file manager, syntax-highlighted config editor, version-aware `server.properties`, core-filtered plugin/mod catalog, and hot ZIP world backups.

## Coming soon

Online social features (friends, presence, chat) and cloud sync.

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
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) *(optional, only needed to compile `WydenSetup.exe`)*

### Build, Test & Run
```powershell
dotnet build Wyden.sln -c Debug
dotnet test Wyden.sln -c Debug
dotnet run --project src/Wyden.UI/Wyden.UI.csproj
```

### Packaging a Windows Release
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\prepare-release.ps1 -Version 0.2.0-beta -Mode BundledSelfContained
```

To use a custom CurseForge API key in local development, enable **Developer Mode** and enter your key in **Settings → Integrations → Use custom CurseForge API Key**, copy `Directory.Build.secrets.props.example` to `Directory.Build.secrets.props` (git-ignored), or set the `CURSEFORGE_API_KEY` / `WYDEN_CURSEFORGE_API_KEY` environment variable.

## Licensing

- **Client application (this repository):** Licensed under the **GNU General Public License v3.0 (GPL-3.0)**, see [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
- **Backend / server services:** Online infrastructure hosted under `wydenmc.net` (future sync, social, and server services) is **All Rights Reserved (ARR)** and is not part of this repository.

## Legal Notice

Wyden Launcher is an independent project and is not affiliated with, endorsed by, or associated with Mojang AB or Microsoft Corporation. Minecraft is a trademark of Mojang Synergies AB.
