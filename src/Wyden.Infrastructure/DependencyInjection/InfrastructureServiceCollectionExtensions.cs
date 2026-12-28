using Wyden.Core.Interfaces;
using Wyden.Infrastructure.AI;
using Wyden.Infrastructure.Auth;
using Wyden.Infrastructure.Backup;
using Wyden.Infrastructure.Catalog;
using Wyden.Infrastructure.Diagnostics;
using Wyden.Infrastructure.Downloads;
using Wyden.Infrastructure.Import;
using Wyden.Infrastructure.Java;
using Wyden.Infrastructure.Loaders;
using Wyden.Infrastructure.Minecraft;
using Wyden.Infrastructure.Mods;
using Wyden.Infrastructure.Networking;
using Wyden.Infrastructure.Presence;
using Wyden.Infrastructure.Security;
using Wyden.Infrastructure.Services;
using Wyden.Infrastructure.Storage;
using Wyden.Infrastructure.Sync;
using Microsoft.Extensions.DependencyInjection;

namespace Wyden.Infrastructure.DependencyInjection;

public static class InfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddWydenInfrastructure(this IServiceCollection services)
    {
        services.AddSingleton<IPathService, PathService>();
        services.AddSingleton<ISecretProtector, WindowsDpapiSecretProtector>();
        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        services.AddSingleton<ISeasonalService, SeasonalService>();
        services.AddSingleton<IUpdateCheckService, UpdateCheckService>();
        services.AddSingleton<IHttpClientFactoryService, ProxyHttpClientFactoryService>();
        services.AddSingleton<ILauncherDatabase, SqliteLauncherDatabase>();
        services.AddSingleton<IInstanceRepository, SqliteInstanceRepository>();
        services.AddSingleton<IAccountRepository, SqliteAccountRepository>();
        services.AddSingleton<ISkinRepository, SqliteSkinRepository>();
        services.AddSingleton<IServerRepository, SqliteServerRepository>();
        services.AddSingleton<IServerPinger, MinecraftServerPinger>();

        // Asset pool, hardlink storage, instance manifests, and Discord Rich Presence
        services.AddSingleton<IFileLinkService, WindowsFileLinkService>();
        services.AddSingleton<IAssetPoolService, AssetPoolService>();
        services.AddSingleton<IInstanceManifestService, InstanceManifestService>();
        services.AddSingleton<IPresenceService, DiscordRichPresenceService>();

        // Downloads, Mojang version catalog, Java runtime manager, and launcher pipeline
        services.AddSingleton<IDownloadManager, DownloadManager>();
        services.AddSingleton<IMinecraftVersionCatalog, MojangVersionCatalog>();
        services.AddSingleton<IJavaManager, AdoptiumJavaManager>();
        services.AddSingleton<IGameLauncher, VanillaGameLauncher>();

        // Mod loader installers and local mod management
        services.AddSingleton<ForgeInstallerProcessor>();
        services.AddSingleton<IModLoaderInstaller, FabricModLoaderInstaller>();
        services.AddSingleton<IModLoaderInstaller, QuiltModLoaderInstaller>();
        services.AddSingleton<IModLoaderInstaller, ForgeModLoaderInstaller>();
        services.AddSingleton<IModLoaderInstaller, NeoForgeModLoaderInstaller>();
        services.AddSingleton<IModLoaderService, ModLoaderService>();
        services.AddSingleton<IModRepository, SqliteModRepository>();
        services.AddSingleton<IModManagementService, ModManagementService>();

        // Authentication providers, profile services, skins, and capes
        services.AddSingleton<IMicrosoftAuthService, MicrosoftAuthService>();
        services.AddSingleton<IAuthProvider>(sp => sp.GetRequiredService<IMicrosoftAuthService>());
        services.AddSingleton<IYggdrasilAuthService, YggdrasilAuthService>();
        services.AddSingleton<IAuthSessionService, AuthSessionService>();
        services.AddSingleton<IMinecraftProfileService, MinecraftProfileService>();

        // Modrinth and CurseForge content catalog
        services.AddSingleton<ModrinthCatalogProvider>();
        services.AddSingleton<CurseForgeCatalogProvider>();
        services.AddSingleton<IModPlatformClient>(sp => sp.GetRequiredService<ModrinthCatalogProvider>());
        services.AddSingleton<IModPlatformClient>(sp => sp.GetRequiredService<CurseForgeCatalogProvider>());
        services.AddSingleton<IContentCatalogService, ContentCatalogService>();
        services.AddSingleton<ISkinModService, SkinModService>();

        // Settings sync, external launcher importer, backups, instance snapshots, and local server hosting
        services.AddSingleton<ISettingsSyncService, SettingsSyncService>();
        services.AddSingleton<IInstanceImporter, InstanceImporterService>();
        services.AddSingleton<IBackupService, BackupService>();
        services.AddSingleton<IInstanceSnapshotService, InstanceSnapshotService>();
        services.AddSingleton<ILocalServerHostService, Wyden.Infrastructure.ServerHost.LocalServerHostService>();

        // Crash diagnostics, mod bisect, and optional OpenAI-compatible assistant
        services.AddSingleton<ICrashAnalyzer, OfflineCrashAnalyzer>();
        services.AddSingleton<IModBisectService, ModBisectService>();
        services.AddSingleton<IAiAssistantClient, OpenAiCompatibleAssistantClient>();

        return services;
    }
}
