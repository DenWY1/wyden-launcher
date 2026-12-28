using System.Text.Json.Nodes;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Catalog;
using Wyden.Infrastructure.Mods;
using Wyden.Infrastructure.Networking;
using Wyden.Infrastructure.Security;
using Wyden.Infrastructure.Services;
using Wyden.Infrastructure.Storage;
using Xunit;

namespace Wyden.Tests;

public sealed class SkinModServiceTests
{
    [Fact]
    public void CustomSkinLoaderConfig_OrdersElyByAndPreservesCustomEntries()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wyden-csl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfgPath = Path.Combine(tempDir, "CustomSkinLoader.json");
            File.WriteAllText(cfgPath, """
            {
              "enableTransparentSkin": true,
              "cacheExpiry": 60,
              "loadlist": [
                { "name": "Mojang", "type": "MojangAPI", "apiRoot": "https://api.mojang.com/", "sessionRoot": "https://sessionserver.mojang.com/" },
                { "name": "LittleSkin", "type": "CustomSkinAPI", "root": "https://littleskin.cn/csl/" }
              ]
            }
            """);

            SkinModService.UpdateCustomSkinLoaderConfigForElyBy(cfgPath);

            var root = JsonNode.Parse(File.ReadAllText(cfgPath))!.AsObject();
            Assert.Equal(60, root["cacheExpiry"]!.GetValue<int>());

            var loadlist = root["loadlist"]!.AsArray();
            Assert.Equal(3, loadlist.Count);
            Assert.Equal("ElyBy", loadlist[0]!["name"]!.GetValue<string>());
            Assert.Equal("ElyByAPI", loadlist[0]!["type"]!.GetValue<string>());
            Assert.Equal("http://skinsystem.ely.by/textures/", loadlist[0]!["root"]!.GetValue<string>());
            Assert.Equal("Mojang", loadlist[1]!["name"]!.GetValue<string>());
            Assert.Equal("LittleSkin", loadlist[2]!["name"]!.GetValue<string>());

            // Switching to LocalSkin puts LocalSkin first with exact model
            SkinModService.UpdateCustomSkinLoaderConfigForLocalSkin(cfgPath, "slim");
            var rootLocal = JsonNode.Parse(File.ReadAllText(cfgPath))!.AsObject();
            var listLocal = rootLocal["loadlist"]!.AsArray();
            Assert.Equal("LocalSkin", listLocal[0]!["name"]!.GetValue<string>());
            Assert.Equal("Legacy", listLocal[0]!["type"]!.GetValue<string>());
            Assert.Equal("LocalSkin/skins/{USERNAME}.png", listLocal[0]!["skin"]!.GetValue<string>());
            Assert.Equal("slim", listLocal[0]!["model"]!.GetValue<string>());
            Assert.Equal("Mojang", listLocal[1]!["name"]!.GetValue<string>());

            // Switching to Microsoft prioritizes Mojang again
            SkinModService.UpdateCustomSkinLoaderConfigForMojang(cfgPath);
            var rootMs = JsonNode.Parse(File.ReadAllText(cfgPath))!.AsObject();
            Assert.Equal("Mojang", rootMs["loadlist"]!.AsArray()[0]!["name"]!.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task InspectAndPrepare_HandlesElyByVanillaModdedAndOfflineLocalSkin()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wyden-skinmod-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var pathService = new TestPathService(tempRoot);
            pathService.EnsureDirectoriesExist();

            var settingsStore = new JsonSettingsStore(pathService);
            await settingsStore.LoadAsync();
            var db = new SqliteLauncherDatabase(pathService);
            await db.InitializeAsync();

            var skinRepo = new SqliteSkinRepository(db);
            var modRepo = new SqliteModRepository(db);
            var protector = new WindowsDpapiSecretProtector();
            var httpFactory = new ProxyHttpClientFactoryService(protector);
            var fileLink = new WindowsFileLinkService();
            var assetPool = new AssetPoolService(pathService, httpFactory);
            var manifest = new InstanceManifestService(pathService, modRepo);
            var modMgmt = new ModManagementService(pathService, modRepo, assetPool, fileLink, manifest);
            var modrinth = new ModrinthCatalogProvider(httpFactory);
            var curseForge = new CurseForgeCatalogProvider(httpFactory, settingsStore, protector, pathService);
            var instRepo = new SqliteInstanceRepository(db);
            var catalog = new ContentCatalogService(modrinth, curseForge, assetPool, fileLink, pathService, httpFactory, modRepo, instRepo, manifest);

            var service = new SkinModService(pathService, modMgmt, catalog, modrinth, skinRepo, settingsStore);

            var vanillaInst = new Instance { Id = "inst-v", Name = "Vanilla121", FolderName = "Vanilla121", MinecraftVersion = "1.21.4", LoaderType = ModLoaderType.Vanilla };
            var fabricInst = new Instance { Id = "inst-f", Name = "Fabric121", FolderName = "Fabric121", MinecraftVersion = "1.21.4", LoaderType = ModLoaderType.Fabric };

            var msAcc = new Account { Id = "acc-ms", Username = "SteveMS", AccountType = AccountType.Microsoft };
            var elyAcc = new Account { Id = "acc-ely", Username = "DenEly", AccountType = AccountType.ElyBy };
            var offAcc = new Account { Id = "acc-off", Username = "DenOff", AccountType = AccountType.Offline, SkinVariant = SkinModelVariant.Slim };

            // Microsoft never needs skin mod prompt
            Assert.Equal(SkinModRequirementKind.None, (await service.InspectBeforeLaunchAsync(fabricInst, msAcc)).Kind);

            // Ely.by on Vanilla -> VanillaUnsupported (no mod install prompt)
            var elyVanilla = await service.InspectBeforeLaunchAsync(vanillaInst, elyAcc);
            Assert.Equal(SkinModRequirementKind.VanillaUnsupported, elyVanilla.Kind);
            Assert.NotNull(elyVanilla.SuppressionKey);

            // Dismissing Vanilla prompt does NOT dismiss Fabric prompt
            await service.DismissPromptAsync(elyVanilla.SuppressionKey!);
            Assert.True(service.IsPromptDismissed(elyVanilla.SuppressionKey));

            // Ely.by on Fabric without mod -> MissingOnModded
            var elyFabricMissing = await service.InspectBeforeLaunchAsync(fabricInst, elyAcc);
            Assert.Equal(SkinModRequirementKind.MissingOnModded, elyFabricMissing.Kind);
            Assert.False(service.IsPromptDismissed(elyFabricMissing.SuppressionKey));

            // Disabled CustomSkinLoader.jar.disabled -> DisabledOnModded
            var modsDir = pathService.GetInstanceModsDirectory(fabricInst.EffectiveFolderKey);
            Directory.CreateDirectory(modsDir);
            var disabledJar = Path.Combine(modsDir, "CustomSkinLoader_Fabric-14.21.jar.disabled");
            await File.WriteAllBytesAsync(disabledJar, [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);

            var elyFabricDisabled = await service.InspectBeforeLaunchAsync(fabricInst, elyAcc);
            Assert.Equal(SkinModRequirementKind.DisabledOnModded, elyFabricDisabled.Kind);
            Assert.NotNull(elyFabricDisabled.DisabledModEntry);

            // Offline without custom skin -> None
            Assert.Equal(SkinModRequirementKind.None, (await service.InspectBeforeLaunchAsync(vanillaInst, offAcc)).Kind);
            Assert.Equal(SkinModRequirementKind.None, (await service.InspectBeforeLaunchAsync(fabricInst, offAcc)).Kind);

            // Offline WITH custom skin PNG
            var customPng = Path.Combine(pathService.SkinsDirectory, "my-skin.png");
            Directory.CreateDirectory(pathService.SkinsDirectory);
            await File.WriteAllBytesAsync(customPng, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            await skinRepo.UpsertAsync(new SkinItem { Id = "skin-1", Name = "MySkin", FilePath = customPng, Variant = SkinModelVariant.Slim });
            offAcc.ActiveSkinId = "skin-1";

            // Offline + custom skin + Vanilla -> VanillaUnsupported
            var offVanilla = await service.InspectBeforeLaunchAsync(vanillaInst, offAcc);
            Assert.Equal(SkinModRequirementKind.VanillaUnsupported, offVanilla.Kind);

            // Enable CSL via service -> Ready + copies LocalSkin PNG + writes slim model
            var enableRes = await service.InstallOrEnableCustomSkinLoaderAsync(fabricInst, offAcc, elyFabricDisabled.DisabledModEntry);
            Assert.True(enableRes.Succeeded);

            var offFabricReady = await service.InspectBeforeLaunchAsync(fabricInst, offAcc);
            Assert.Equal(SkinModRequirementKind.Ready, offFabricReady.Kind);

            var gameDir = pathService.GetInstanceGameDirectory(fabricInst.EffectiveFolderKey);
            var syncedPng = Path.Combine(gameDir, "CustomSkinLoader", "LocalSkin", "skins", "DenOff.png");
            var cslJson = Path.Combine(gameDir, "CustomSkinLoader", "CustomSkinLoader.json");
            Assert.True(File.Exists(syncedPng));
            Assert.True(File.Exists(cslJson));
            var parsed = JsonNode.Parse(await File.ReadAllTextAsync(cslJson))!.AsObject();
            Assert.Equal("LocalSkin", parsed["loadlist"]!.AsArray()[0]!["name"]!.GetValue<string>());
            Assert.Equal("slim", parsed["loadlist"]!.AsArray()[0]!["model"]!.GetValue<string>());

            // Switching offline user back to built-in Steve cleans up stale LocalSkin PNG
            offAcc.ActiveSkinId = "builtin:steve";
            await service.PrepareSkinModConfigBeforeLaunchAsync(fabricInst, offAcc);
            Assert.False(File.Exists(syncedPng));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }

    private sealed class TestPathService : IPathService
    {
        public TestPathService(string root) => RootDirectory = root;

        public string RootDirectory { get; }
        public string DatabaseFilePath => Path.Combine(RootDirectory, "wyden.db");
        public string SettingsFilePath => Path.Combine(RootDirectory, "settings.json");
        public string SyncProfileFilePath => Path.Combine(RootDirectory, "sync.json");
        public string InstancesDirectory => Path.Combine(RootDirectory, "instances");
        public string AssetsDirectory => Path.Combine(RootDirectory, "assets");
        public string LibrariesDirectory => Path.Combine(RootDirectory, "libraries");
        public string VersionsDirectory => Path.Combine(RootDirectory, "versions");
        public string JavaDirectory => Path.Combine(RootDirectory, "java");
        public string SkinsDirectory => Path.Combine(RootDirectory, "skins");
        public string CapesCacheDirectory => Path.Combine(RootDirectory, "capes");
        public string BackupsDirectory => Path.Combine(RootDirectory, "backups");
        public string CacheDirectory => Path.Combine(RootDirectory, "cache");
        public string AssetPoolDirectory => Path.Combine(RootDirectory, "pool");
        public string ContentIconsCacheDirectory => Path.Combine(RootDirectory, "icons");
        public string LogsDirectory => Path.Combine(RootDirectory, "logs");

        public string GetInstanceDirectory(string key) => Path.Combine(InstancesDirectory, key);
        public string GetInstanceGameDirectory(string key) => Path.Combine(InstancesDirectory, key, "minecraft");
        public string GetInstanceModsDirectory(string key) => Path.Combine(GetInstanceGameDirectory(key), "mods");
        public string GetInstanceManifestPath(string key) => Path.Combine(GetInstanceDirectory(key), "instance.json");
        public string ResolveUniqueInstanceFolderName(string instanceName, string? currentFolderName = null) => currentFolderName ?? instanceName;
        public string RenameInstanceFolder(string oldFolderName, string newInstanceName) => newInstanceName;
        public string MigrateLegacyInstanceFolderIfNeeded(string instanceId, string instanceName, string? currentFolderName) => currentFolderName ?? instanceName;
        public void EnsureDirectoriesExist() => Directory.CreateDirectory(RootDirectory);
        public Task RelocateRootAsync(string newRootDirectory, bool moveExistingData, CancellationToken ct = default) => Task.CompletedTask;
    }
}
