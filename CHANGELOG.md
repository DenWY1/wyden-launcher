# Changelog

All notable changes to **Wyden Launcher** are documented in this file.

## [0.1.1-beta] — Fast First Launch, Instant Block Icons & In-App Updates

### Added
- **In-App Update Checker & Installer:** Automatic background update checks with `wydenmc.net` primary manifest and GitHub Releases API fallback (`DenWY1/wyden-launcher`), TitleBar update badge when a newer version is available, streaming download with live progress and mandatory SHA-256 verification, and clean one-click handoff to `WydenSetup.exe` (releasing the single-instance mutex before exit).
- **16×16 Procedural Isometric Block Icons:** All 41 Minecraft block icons now render immediately on a brand-new PC even before the first Minecraft launch, while seamlessly upgrading to real `client.jar` textures (scanned across Wyden and external launchers) as soon as any client is available.
- **Full Instance Deletion & Redesigned Large Tiles:** Safe deletion with confirmation dialog and optional Windows Recycle Bin checkbox across all 3 view modes (Large Tiles, Compact Grid, List) and inside Instance Settings; cleaner vertical gallery layout for Large Tiles.

### Improved
- **Dramatically Faster First Launch:** Reuses existing 64-bit Java runtimes installed on the system or bundled inside Official Minecraft Launcher, Modrinth App, Prism/MultiMC, CurseForge, ATLauncher, and TLauncher without re-downloading Adoptium unnecessarily (and resolves `ProgramFiles` paths dynamically without hardcoded drive letters).
- **Zero-Redownload Cache Seeding:** Automatically hardlinks/copies matching `client.jar`, libraries, and asset objects from existing local launcher caches, plus raises parallel asset download concurrency (`12–24`) for large fresh-PC downloads.
- **Clean-PC Polish:** Dynamic version labels across the TitleBar, Settings, and Minecraft launch tokens (zero stale hardcoded versions), clean empty-state handling in the Catalog install modal when no instances exist yet, and GitHub Releases marked as full Release builds.

## [0.1.0-beta] — Initial Public Beta

### Added
- **Core & Launch Engine:** Native Windows x64 client built on .NET 10 and Avalonia UI (Skia, zero WebView/Electron). Full launch support for **Vanilla**, **Fabric**, **Forge**, and **NeoForge** with automatic Eclipse Temurin Java (8 / 17 / 21+) download and management.
- **Instances & Content Management:** Isolated instance folders, custom collections, smooth drag-and-drop ordering, cloning, selective `.mrpack` / `.zip` export, and full management of Mods, Resource Packs, Shaders, **Datapacks** (per-world and instance-level), Worlds (with ZIP backups/restore), and Logs.
- **Modrinth & CurseForge Catalog:** Unified catalog supporting Mods, Modpacks, Resource Packs, Shaders, and Datapacks with paged (`25` / `50` / `100`) or infinite browsing, category/environment/open-source filters, automatic required dependencies, one-click updates, mod version switching, and manual fallback for blocked CurseForge files.
- **Accounts, 3D Skins & Capes:** Microsoft Live Device Code OAuth (with optional Custom Azure App Client ID), Ely.by & custom Yggdrasil (`authlib-injector`), and Offline profiles; native 3D Skia character showcase with 360° rotation, Slim/Classic models, overlay layers, and Microsoft Capes API support. All tokens and API keys are encrypted via Windows DPAPI.
- **Settings Sync, Servers, Screenshots & Diagnostics:** Key-level safe `options.txt` & `servers.dat` sync across instances, Minecraft Server List Ping with quick join and drag-and-drop server ordering, cross-instance screenshots gallery, external launcher importer (Prism/MultiMC, Modrinth App, CurseForge, ATLauncher, TLauncher, `.minecraft`), offline crash analyzer, and optional OpenAI-compatible AI assistant.
- **Stability & Release Readiness:** Single-instance guard, rotating `logs/launcher.log` crash logger, window geometry persistence, pre-launch disk space and RAM safety guards, update check against `wydenmc.net/releases/latest.json`, PerMonitorV2 DPI & long-path Windows manifest, self-contained Windows x64 Inno Setup installer (`WydenSetup.exe`) + portable ZIP + PowerShell bootstrapper, and full Russian/English localization.
