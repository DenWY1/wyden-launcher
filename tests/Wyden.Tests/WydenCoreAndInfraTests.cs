using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Catalog;
using Wyden.Infrastructure.Diagnostics;
using Wyden.Infrastructure.Mods;
using Wyden.Infrastructure.Security;
using Wyden.Infrastructure.Services;
using Wyden.Infrastructure.Storage;
using Wyden.Infrastructure.Sync;
using Xunit;

namespace Wyden.Tests;

public sealed class ZipSlipGuardTests
{
    [Fact]
    public void AllowsValidNestedPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "wyden-zipslip-test");
        var safe = ZipSlipGuard.GetSafeExtractPath(root, "saves/MyWorld/datapacks/terralith.zip");
        Assert.StartsWith(Path.GetFullPath(root), safe, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("terralith.zip", safe, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../evil.exe")]
    [InlineData("mods/../../Windows/System32/cmd.exe")]
    [InlineData(@"..\outside.txt")]
    [InlineData("")]
    public void RejectsTraversalAndEmptyPaths(string maliciousEntry)
    {
        var root = Path.Combine(Path.GetTempPath(), "wyden-zipslip-test");
        Assert.Throws<InvalidOperationException>(() => ZipSlipGuard.GetSafeExtractPath(root, maliciousEntry));
    }
}

public sealed class SecretProtectorTests
{
    [Fact]
    public void RoundTripsPlaintextWithWindowsDpapi()
    {
        var protector = new WindowsDpapiSecretProtector();
        const string secret = "wyden-oauth-token-1234567890";

        var encrypted = protector.Protect(secret);
        Assert.NotEmpty(encrypted);
        Assert.NotEqual(secret, encrypted);

        var decrypted = protector.Unprotect(encrypted);
        Assert.Equal(secret, decrypted);
    }

    [Fact]
    public void UnprotectsLegacyV0EncryptedPayloadSeamlessly()
    {
        // Encrypt using legacy v0 salt bytes to verify seamless upgrade compatibility
        byte[] legacySalt =
        [
            0x44, 0x6C, 0x61, 0x75, 0x6E, 0x63, 0x68, 0x65, 0x72, 0x2E,
            0x44, 0x50, 0x41, 0x50, 0x49, 0x2E, 0x76, 0x31, 0x2E,
            0x45, 0x6E, 0x74, 0x72, 0x6F, 0x70, 0x79
        ];

        const string secret = "legacy-msa-refresh-token";
        var cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), legacySalt, DataProtectionScope.CurrentUser);
        var encoded = Convert.ToBase64String(cipher);

        var protector = new WindowsDpapiSecretProtector();
        Assert.Equal(secret, protector.Unprotect(encoded));
    }

    [Fact]
    public void ReturnsNullForCorruptedCiphertext()
    {
        var protector = new WindowsDpapiSecretProtector();
        Assert.Null(protector.Unprotect("not-valid-base64!!!"));
        Assert.Null(protector.Unprotect(Convert.ToBase64String([1, 2, 3, 4])));
    }
}

public sealed class ModLoaderCompatibilityTests
{
    [Theory]
    [InlineData(ModLoaderType.Vanilla, "1.7.10", false, false, true)]
    [InlineData(ModLoaderType.Vanilla, "b1.7.3", true, false, true)]
    [InlineData(ModLoaderType.Fabric, "1.21.4", false, false, true)]
    [InlineData(ModLoaderType.Fabric, "26.2", false, false, true)]
    [InlineData(ModLoaderType.Fabric, "1.7.10", false, false, false)]
    [InlineData(ModLoaderType.Fabric, "1.12.2", false, false, false)]
    [InlineData(ModLoaderType.NeoForge, "1.21.4", false, false, true)]
    [InlineData(ModLoaderType.NeoForge, "1.20.1", false, false, true)]
    [InlineData(ModLoaderType.NeoForge, "1.19.4", false, false, false)]
    [InlineData(ModLoaderType.NeoForge, "25w06a", false, true, false)]
    [InlineData(ModLoaderType.Forge, "1.12.2", false, false, true)]
    [InlineData(ModLoaderType.Forge, "1.20.1", false, false, true)]
    [InlineData(ModLoaderType.Forge, "25w06a", false, true, false)]
    [InlineData(ModLoaderType.Forge, "b1.7.3", true, false, false)]
    public void ValidatesLoaderAndMinecraftCompatibility(
        ModLoaderType loader,
        string mcVersion,
        bool isOld,
        bool isSnapshot,
        bool expected)
    {
        Assert.Equal(expected, ModLoaderCompatibility.IsPlausiblySupported(loader, mcVersion, isOld, isSnapshot));
    }
}

public sealed class SemanticVersionComparerTests
{
    [Theory]
    [InlineData("0.1.0", "0.1.0-beta", true)]
    [InlineData("0.1.0-rc.1", "0.1.0-beta", true)]
    [InlineData("0.1.1-beta", "0.1.0", true)]
    [InlineData("v0.2.0", "0.1.9", true)]
    [InlineData("0.1.0-beta", "0.1.0-beta", false)]
    [InlineData("0.1.0-beta", "0.1.0", false)]
    public void ComparesVersionsCorrectly(string candidate, string current, bool expectedNewer)
    {
        Assert.Equal(expectedNewer, SemanticVersionComparer.IsNewer(candidate, current));
    }
}

public sealed class CurseForgeApiKeyNormalizationTests
{
    [Fact]
    public void NormalizesCommonCopyPasteFormats()
    {
        var raw = "  x-api-key: \"\\$2a\\$10\\$abc123\"  ";
        Assert.Equal("$2a$10$abc123", CurseForgeCatalogProvider.NormalizeApiKey(raw));
    }
}

public sealed class UpdateCheckServiceTests
{
    [Fact]
    public async Task PrefersInstallerUrlWhenPresentAndFallsBackToZipUrl()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wyden-upd-test-{Guid.NewGuid():N}");
        try
        {
            var pathService = new TempPathService(tempRoot);
            const string withInstallerJson = """
            {
              "version": "0.2.0-beta",
              "downloadUrl": "https://wydenmc.net/releases/0.2.0-beta/Wyden-0.2.0-beta-win-x64.zip",
              "sha256": "ziphash",
              "installerUrl": "https://wydenmc.net/releases/0.2.0-beta/WydenSetup-0.2.0-beta-win-x64.exe",
              "installerSha256": "exehash",
              "releaseNotesUrl": "https://wydenmc.net/changelog"
            }
            """;

            var service = new UpdateCheckService(new StubHttpClientFactory(_ => (HttpStatusCode.OK, withInstallerJson)), pathService);
            var info = await service.CheckForUpdatesAsync("0.1.0-beta");

            Assert.True(info.IsReachable);
            Assert.True(info.IsUpdateAvailable);
            Assert.Equal("0.2.0-beta", info.LatestVersion);
            Assert.Equal("https://wydenmc.net/releases/0.2.0-beta/WydenSetup-0.2.0-beta-win-x64.exe", info.DownloadUrl);
            Assert.Equal("exehash", info.Sha256);
            Assert.Equal("https://wydenmc.net/changelog", info.ReleaseNotesUrl);

            const string zipOnlyJson = """
            {
              "version": "0.2.0-beta",
              "downloadUrl": "https://wydenmc.net/releases/0.2.0-beta/Wyden-0.2.0-beta-win-x64.zip",
              "sha256": "ziphash"
            }
            """;

            var fallbackService = new UpdateCheckService(new StubHttpClientFactory(_ => (HttpStatusCode.OK, zipOnlyJson)), pathService);
            var fallbackInfo = await fallbackService.CheckForUpdatesAsync("0.1.0-beta");

            Assert.True(fallbackInfo.IsUpdateAvailable);
            Assert.Equal("https://wydenmc.net/releases/0.2.0-beta/Wyden-0.2.0-beta-win-x64.zip", fallbackInfo.DownloadUrl);
            Assert.Equal("ziphash", fallbackInfo.Sha256);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task FallsBackToGitHubReleasesAndParsesChecksum()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wyden-gh-upd-test-{Guid.NewGuid():N}");
        try
        {
            var pathService = new TempPathService(tempRoot);
            const string exeHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            const string ghJson = """
            [
              {
                "tag_name": "v0.1.1-beta",
                "draft": false,
                "prerelease": true,
                "html_url": "https://github.com/DenWY1/wyden-launcher/releases/tag/v0.1.1-beta",
                "assets": [
                  {
                    "name": "Wyden-0.1.1-beta-win-x64.zip",
                    "browser_download_url": "https://github.com/DenWY1/wyden-launcher/releases/download/v0.1.1-beta/Wyden-0.1.1-beta-win-x64.zip"
                  },
                  {
                    "name": "WydenSetup-0.1.1-beta-win-x64.exe",
                    "browser_download_url": "https://github.com/DenWY1/wyden-launcher/releases/download/v0.1.1-beta/WydenSetup-0.1.1-beta-win-x64.exe"
                  },
                  {
                    "name": "SHA256SUMS.txt",
                    "browser_download_url": "https://github.com/DenWY1/wyden-launcher/releases/download/v0.1.1-beta/SHA256SUMS.txt"
                  }
                ]
              }
            ]
            """;

            var factory = new StubHttpClientFactory(uri =>
            {
                if (uri.Host.Contains("wydenmc.net", StringComparison.OrdinalIgnoreCase))
                    return (HttpStatusCode.ServiceUnavailable, "");
                if (uri.AbsoluteUri.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    return (HttpStatusCode.OK, $"{exeHash}  WydenSetup-0.1.1-beta-win-x64.exe\n");
                return (HttpStatusCode.OK, ghJson);
            });

            var service = new UpdateCheckService(factory, pathService);
            var info = await service.CheckForUpdatesAsync("0.1.0-beta");

            Assert.True(info.IsReachable);
            Assert.True(info.IsUpdateAvailable);
            Assert.Equal("0.1.1-beta", info.LatestVersion);
            Assert.Equal("https://github.com/DenWY1/wyden-launcher/releases/download/v0.1.1-beta/WydenSetup-0.1.1-beta-win-x64.exe", info.DownloadUrl);
            Assert.Equal(exeHash, info.Sha256);
            Assert.Equal("https://github.com/DenWY1/wyden-launcher/releases/tag/v0.1.1-beta", info.ReleaseNotesUrl);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }
}

internal sealed class StubHttpClientFactory(Func<Uri, (HttpStatusCode Code, string Body)> responder) : IHttpClientFactoryService
{
    public HttpClient CreateClient(string? clientName = null) =>
        new(new StubJsonHttpHandler(responder));

    public void ApplyProxySettings(ProxySettings settings) { }

    public Task<ProxyTestResult> TestConnectivityAsync(ProxySettings settings, CancellationToken ct = default) =>
        Task.FromResult(new ProxyTestResult(true, 1, "OK"));

    private sealed class StubJsonHttpHandler(Func<Uri, (HttpStatusCode Code, string Body)> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (code, body) = responder(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(code)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}

public sealed class SettingsSyncOptionsMergeTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"wyden-sync-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task MergesSyncedKeysWithoutDestroyingVersionOrModKeys()
    {
        var pathService = new TempPathService(_tempRoot);
        var settingsStore = new StubSettingsStore();
        var syncService = new SettingsSyncService(pathService, settingsStore);

        var instance = new Instance
        {
            Id = "inst-1",
            Name = "TestPack",
            FolderName = "TestPack",
            SyncSettingsEnabled = true
        };

        var gameDir = pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(gameDir);
        var optionsPath = Path.Combine(gameDir, "options.txt");

        await File.WriteAllLinesAsync(optionsPath,
        [
            "version:4189",
            "fov:0.0",
            "lang:en_us",
            "renderDistance:8",
            "customModKey:keep_this_value"
        ]);

        var profile = new SyncProfile
        {
            EnabledCategories = SyncCategories.ControlsAndAudio,
            MasterOptions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["fov"] = "0.25",
                ["lang"] = "ru_ru",
                ["renderDistance"] = "24" // GraphicsAndUi disabled -> must NOT overwrite
            }
        };

        await syncService.ApplyToInstanceAsync(instance, profile);

        var merged = (await File.ReadAllLinesAsync(optionsPath))
            .Where(l => l.Contains(':'))
            .ToDictionary(l => l[..l.IndexOf(':')], l => l[(l.IndexOf(':') + 1)..]);

        Assert.Equal("4189", merged["version"]);
        Assert.Equal("0.25", merged["fov"]);
        Assert.Equal("ru_ru", merged["lang"]);
        Assert.Equal("8", merged["renderDistance"]);
        Assert.Equal("keep_this_value", merged["customModKey"]);
    }

    [Fact]
    public async Task FirstLaunchOfSecondInstanceWritesValidVersionHeaderAndPreservesSettings()
    {
        var pathService = new TempPathService(_tempRoot);
        var store = new JsonSettingsStore(pathService);
        var syncService = new SettingsSyncService(pathService, store);

        // Create a fake client.jar for 1.21.4 with version.json containing world_version=4189
        var verDir = Path.Combine(pathService.VersionsDirectory, "1.21.4");
        Directory.CreateDirectory(verDir);
        var jarPath = Path.Combine(verDir, "1.21.4.jar");
        using (var zip = System.IO.Compression.ZipFile.Open(jarPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("version.json");
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync("""{"id":"1.21.4","world_version":4189}""");
        }

        // Instance 1: user launched, configured custom settings, and exited
        var inst1 = new Instance { Id = "inst-1", Name = "Pack 1", FolderName = "pack-1", MinecraftVersion = "1.21.4", SyncSettingsEnabled = true };
        var dir1 = pathService.GetInstanceGameDirectory(inst1.EffectiveFolderKey);
        Directory.CreateDirectory(dir1);
        var opt1 = Path.Combine(dir1, "options.txt");
        await File.WriteAllLinesAsync(opt1,
        [
            "version:4189",
            "fov:0.5",
            "renderDistance:16",
            "lang:ru_ru",
            "key_key.sprint:key.keyboard.r",
            "soundCategory_music:0.0"
        ]);

        var profile = await store.LoadSyncProfileAsync();
        await syncService.PullFromInstanceAsync(inst1, profile);

        // Instance 2: brand new instance (no options.txt yet) launched for the first time
        var inst2 = new Instance { Id = "inst-2", Name = "Pack 2", FolderName = "pack-2", MinecraftVersion = "1.21.4", SyncSettingsEnabled = true };
        var freshProfile = await store.LoadSyncProfileAsync();
        await syncService.ApplyToInstanceAsync(inst2, freshProfile);

        var opt2 = Path.Combine(pathService.GetInstanceGameDirectory(inst2.EffectiveFolderKey), "options.txt");
        Assert.True(File.Exists(opt2));
        var lines2 = await File.ReadAllLinesAsync(opt2);
        Assert.Equal("version:4189", lines2[0]); // Must be first line so Minecraft DataFixer never resets options!

        var map2 = lines2.Where(l => l.Contains(':')).ToDictionary(l => l[..l.IndexOf(':')], l => l[(l.IndexOf(':') + 1)..]);
        Assert.Equal("0.5", map2["fov"]);
        Assert.Equal("16", map2["renderDistance"]);
        Assert.Equal("ru_ru", map2["lang"]);
        Assert.Equal("key.keyboard.r", map2["key_key.sprint"]);
        Assert.Equal("0.0", map2["soundCategory_music"]);

        // Exiting Instance 2 and re-entering Instance 1 must preserve everything
        await syncService.PullFromInstanceAsync(inst2, freshProfile);
        var profileAfter2 = await store.LoadSyncProfileAsync();
        await syncService.ApplyToInstanceAsync(inst1, profileAfter2);

        var map1 = (await File.ReadAllLinesAsync(opt1))
            .Where(l => l.Contains(':'))
            .ToDictionary(l => l[..l.IndexOf(':')], l => l[(l.IndexOf(':') + 1)..]);
        Assert.Equal("4189", map1["version"]);
        Assert.Equal("0.5", map1["fov"]);
        Assert.Equal("16", map1["renderDistance"]);
        Assert.Equal("key.keyboard.r", map1["key_key.sprint"]);
    }

    [Fact]
    public async Task DoesNotCreateVersionlessOptionsFileWhenDataVersionUnknown()
    {
        var pathService = new TempPathService(_tempRoot);
        var syncService = new SettingsSyncService(pathService, new StubSettingsStore());

        var inst = new Instance { Id = "inst-unknown", Name = "Future", FolderName = "future", MinecraftVersion = "1.99.9", SyncSettingsEnabled = true };
        var profile = new SyncProfile
        {
            EnabledCategories = SyncCategories.ControlsAndAudio | SyncCategories.GraphicsAndUi,
            MasterOptions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["fov"] = "0.5",
                ["key_key.forward"] = "key.keyboard.w"
            }
        };

        await syncService.ApplyToInstanceAsync(inst, profile);

        var optPath = Path.Combine(pathService.GetInstanceGameDirectory(inst.EffectiveFolderKey), "options.txt");
        Assert.False(File.Exists(optPath));
    }

    [Fact]
    public async Task ProtectsModernKeybindsFromLegacy1122NumericScancodes()
    {
        var pathService = new TempPathService(_tempRoot);
        var syncService = new SettingsSyncService(pathService, new StubSettingsStore());

        var profile = new SyncProfile
        {
            EnabledCategories = SyncCategories.ControlsAndAudio,
            MasterOptions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["fov"] = "0.5",
                ["key_key.forward"] = "key.keyboard.w"
            }
        };

        // Apply to 1.12.2: must apply fov, must NOT write LWJGL3 key.keyboard.w
        var legacyInst = new Instance { Id = "legacy", Name = "Legacy", FolderName = "legacy", MinecraftVersion = "1.12.2", SyncSettingsEnabled = true };
        var legacyDir = pathService.GetInstanceGameDirectory(legacyInst.EffectiveFolderKey);
        Directory.CreateDirectory(legacyDir);
        var legacyOpt = Path.Combine(legacyDir, "options.txt");
        await File.WriteAllLinesAsync(legacyOpt, ["fov:0.0", "key_key.forward:17"]);

        await syncService.ApplyToInstanceAsync(legacyInst, profile);
        var legacyMap = (await File.ReadAllLinesAsync(legacyOpt))
            .Where(l => l.Contains(':'))
            .ToDictionary(l => l[..l.IndexOf(':')], l => l[(l.IndexOf(':') + 1)..]);
        Assert.Equal("0.5", legacyMap["fov"]);
        Assert.Equal("17", legacyMap["key_key.forward"]);

        // Pull from 1.12.2: must NOT overwrite modern LWJGL3 key.keyboard.w with 17
        await syncService.PullFromInstanceAsync(legacyInst, profile);
        Assert.Equal("key.keyboard.w", profile.MasterOptions["key_key.forward"]);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
    }
}

public sealed class OfflineCrashAnalyzerTests
{
    [Fact]
    public async Task DetectsOutOfMemoryAndJavaMismatch()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wyden-crash-test-{Guid.NewGuid():N}");
        try
        {
            var analyzer = new OfflineCrashAnalyzer(
                new TempPathService(tempRoot),
                new EmptyInstanceRepository(),
                new StubSettingsStore());

            var oomReport = await analyzer.AnalyzeAsync(
                string.Empty,
                1,
                "java.lang.OutOfMemoryError: Java heap space");
            Assert.False(string.IsNullOrWhiteSpace(oomReport.Title));
            Assert.False(string.IsNullOrWhiteSpace(oomReport.Explanation));
            Assert.NotEmpty(oomReport.SuggestedActions);

            var javaReport = await analyzer.AnalyzeAsync(
                string.Empty,
                1,
                "UnsupportedClassVersionError: compiled by a more recent version (class file version 65.0)");
            Assert.Contains("Java 21", $"{javaReport.Title} {javaReport.Explanation} {string.Join(' ', javaReport.SuggestedActions)}", StringComparison.OrdinalIgnoreCase);

            var sodiumIrisReport = await analyzer.AnalyzeAsync(
                string.Empty,
                1,
                """
                Incompatible mods found!
                net.fabricmc.loader.impl.FormattedException: Some of your mods are incompatible with the game or each other!
                 - Mod 'Iris' (iris) 1.8.8+mc1.21.4 requires version >=0.6.6 <0.6.10 of sodium, which is present with wrong version 0.6.13+mc1.21.4!
                """);
            Assert.Equal("sodium_iris_conflict", sodiumIrisReport.RuleId);
            Assert.NotEmpty(sodiumIrisReport.SuspectedMods);
            Assert.False(string.IsNullOrWhiteSpace(sodiumIrisReport.TechnicalRootCause));

            var shaderReport = await analyzer.AnalyzeAsync(
                string.Empty,
                1,
                "net.irisshaders.iris.gl.shader.ShaderCompileException: Failed to compile shader gbuffers_terrain.fsh");
            Assert.Equal("shader_compile_error", shaderReport.RuleId);

            var jvmReport = await analyzer.AnalyzeAsync(
                string.Empty,
                1,
                "Unrecognized VM option 'UseConcMarkSweepGC'\nError: Could not create the Java Virtual Machine.");
            Assert.Equal("invalid_jvm_args", jvmReport.RuleId);

            // Regression: "[Render thread/INFO]: OptiFine not detected." + ClientShutdownWatchdog must NOT falsely blame OptiFine!
            var watchdogReport = await analyzer.AnalyzeAsync(
                string.Empty,
                -8,
                """
                Description: Client shutdown from post-main
                java.lang.Error: Watchdog (Client shutdown from post-main)
                	at knot//com.mojang.blaze3d.platform.ClientShutdownWatchdog.lambda$startShutdownWatchdog$0(ClientShutdownWatchdog.java:44)
                [15:14:25] [Render thread/INFO]: OptiFine not detected.
                [15:14:25] [main/INFO]: Loaded configuration file for Sodium: 37 options available
                """);
            Assert.Equal("client_shutdown_watchdog", watchdogReport.RuleId);
            Assert.Equal(CrashSeverity.Info, watchdogReport.Severity);

            // Even on a generic crash with "OptiFine not detected." in logs, must NOT trigger optifine_sodium_conflict
            var notOptiFineReport = await analyzer.AnalyzeAsync(
                string.Empty,
                1,
                """
                [15:14:25] [Render thread/INFO]: OptiFine not detected.
                [15:14:25] [main/INFO]: Loaded configuration file for Sodium: 37 options available
                java.lang.IllegalStateException: Something unrelated failed
                """);
            Assert.NotEqual("optifine_sodium_conflict", notOptiFineReport.RuleId);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }
}

public sealed class ModUpgradeConflictResolverTests
{
    private static ModVersionFile MakeVersion(
        string projectId,
        string versionId,
        string versionNumber,
        DateTimeOffset publishedAt,
        IReadOnlyList<ModDependencyRef>? deps = null,
        string versionType = "release") =>
        new(
            Platform: ModPlatform.Modrinth,
            ProjectId: projectId,
            VersionId: versionId,
            VersionNumber: versionNumber,
            DisplayName: $"{projectId} {versionNumber}",
            FileName: $"{projectId}-{versionNumber}.jar",
            DownloadUrl: $"https://example.invalid/{projectId}-{versionNumber}.jar",
            FileSize: 1024,
            Sha1: null,
            Sha512: null,
            GameVersions: ["1.21.4"],
            Loaders: [ModLoaderType.Fabric],
            Dependencies: deps ?? [],
            PublishedAt: publishedAt,
            AllowDistribution: true,
            ManualDownloadPageUrl: null,
            VersionType: versionType);

    [Fact]
    public void AlignsSodiumToVersionPinnedByIrisShaders()
    {
        var t1 = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2025, 2, 15, 0, 0, 0, TimeSpan.Zero);

        var sodiumLatest = MakeVersion("AANobbMI", "sod-0613", "mc1.21.4-0.6.13", t2);
        var sodiumPinned = MakeVersion("AANobbMI", "sod-0609", "mc1.21.4-0.6.9", t1);

        var irisLatest = MakeVersion(
            "YL57xq9U",
            "iris-188",
            "1.8.8+1.21.4",
            t2,
            deps: [new ModDependencyRef { ProjectId = "AANobbMI", VersionId = "sod-0609", DependencyType = ModDependencyType.Required }]);

        var candidates = new Dictionary<string, IReadOnlyList<ModVersionFile>>
        {
            ["sodium"] = ModUpgradeConflictResolver.OrderCandidatesForUpgrade([sodiumPinned, sodiumLatest]),
            ["iris"] = [irisLatest]
        };
        var names = new Dictionary<string, string>
        {
            ["sodium"] = "Sodium",
            ["iris"] = "Iris Shaders"
        };
        var notes = new List<string>();

        var resolved = ModUpgradeConflictResolver.ResolveMetadataConstraints(candidates, names, notes);

        Assert.Equal("sod-0609", resolved["sodium"].SelectedVersion?.VersionId);
        Assert.Equal("iris-188", resolved["iris"].SelectedVersion?.VersionId);
        Assert.NotEmpty(notes);
    }

    [Fact]
    public void MarksIndiumIncompatibleWhenSodiumDeclaresIncompatibility()
    {
        var t1 = new DateTimeOffset(2025, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var sodium = MakeVersion(
            "AANobbMI",
            "sod-060",
            "mc1.21.4-0.6.5",
            t1,
            deps: [new ModDependencyRef { ProjectId = "Orvt0mRa", VersionId = null, DependencyType = ModDependencyType.Incompatible }]);
        var indium = MakeVersion("Orvt0mRa", "ind-1035", "1.0.35", t1);

        var candidates = new Dictionary<string, IReadOnlyList<ModVersionFile>>
        {
            ["sodium"] = [sodium],
            ["indium"] = [indium]
        };
        var names = new Dictionary<string, string>
        {
            ["sodium"] = "Sodium",
            ["indium"] = "Indium"
        };
        var notes = new List<string>();

        var resolved = ModUpgradeConflictResolver.ResolveMetadataConstraints(candidates, names, notes);

        Assert.Equal("sod-060", resolved["sodium"].SelectedVersion?.VersionId);
        Assert.True(resolved["indium"].MarkedIncompatible);
        Assert.Null(resolved["indium"].SelectedVersion);
    }

    [Theory]
    [InlineData("0.6.9+mc1.21.4", ">=0.6.6 <0.6.10", true)]
    [InlineData("0.6.13+mc1.21.4", ">=0.6.6 <0.6.10", false)]
    [InlineData("0.6.9+mc1.21.4", "^0.6.0", true)]
    [InlineData("0.7.0+mc1.21.4", "^0.6.0", false)]
    [InlineData("0.6.9", "~0.6.5", true)]
    [InlineData("0.6.9", "0.6.x", true)]
    [InlineData("1.8.8", "*", true)]
    [InlineData("0.9.3-beta.1", ">=0.9.3-", true)]
    [InlineData("0.9.4+mc26.3", ">=0.9.3-", true)]
    [InlineData("0.9.2+mc26.2", ">=0.9.3-", false)]
    [InlineData("26.4.1", "~26.4-", true)]
    [InlineData("26.4.1", "26.4.x", true)]
    [InlineData("26.4.1", "26.4", false)]
    public void EvaluatesFabricSemVerPredicatesAccurately(string actual, string predicate, bool expected)
    {
        Assert.Equal(expected, ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate(actual, [predicate]));
    }

    [Fact]
    public void ValidatesRealSodiumIrisSodiumExtraAndLoaderConstraints()
    {
        // Real MC 26.2 broken set: Sodium 0.9.4 breaks Iris <=1.11.4 and fails Sodium Extra =0.9.2+mc26.2
        var sodium094 = new ModUpgradeConflictResolver.FabricJarConstraints(
            "sodium", "0.9.4+mc26.2",
            new Dictionary<string, IReadOnlyList<string>> { ["minecraft"] = ["~26.2"], ["fabricloader"] = [">=0.16.0"] },
            new Dictionary<string, IReadOnlyList<string>> { ["iris"] = ["<=1.11.4"] });
        var sodium092 = new ModUpgradeConflictResolver.FabricJarConstraints(
            "sodium", "0.9.2+mc26.2",
            new Dictionary<string, IReadOnlyList<string>> { ["minecraft"] = ["~26.2"], ["fabricloader"] = [">=0.16.0"] },
            new Dictionary<string, IReadOnlyList<string>> { ["iris"] = ["<=1.11.2"] });
        var iris1114 = new ModUpgradeConflictResolver.FabricJarConstraints(
            "iris", "1.11.4+mc26.2",
            new Dictionary<string, IReadOnlyList<string>> { ["sodium"] = ["0.9.x"] },
            new Dictionary<string, IReadOnlyList<string>>());
        var sodiumExtra095 = new ModUpgradeConflictResolver.FabricJarConstraints(
            "sodium-extra", "0.9.5+mc26.2",
            new Dictionary<string, IReadOnlyList<string>> { ["minecraft"] = ["26.2"], ["fabricloader"] = [">=0.20.1"], ["sodium"] = ["0.9.2+mc26.2"] },
            new Dictionary<string, IReadOnlyList<string>>());

        var broken = ModUpgradeConflictResolver.ValidateFabricModSet([sodium094, iris1114, sodiumExtra095], "26.2", "0.20.1");
        Assert.Contains(broken, v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.ModBreaksConflict && v.TargetModId == "iris");
        Assert.Contains(broken, v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.ModDependencyVersionMismatch && v.TargetModId == "sodium");

        var oldLoader = ModUpgradeConflictResolver.ValidateFabricModSet([sodium092, iris1114, sodiumExtra095], "26.2", "0.19.5");
        Assert.Contains(oldLoader, v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.LoaderVersionMismatch);

        var fixedSet = ModUpgradeConflictResolver.ValidateFabricModSet([sodium092, iris1114, sodiumExtra095], "26.2", "0.20.1");
        Assert.Empty(fixedSet);
    }

    [Fact]
    public void ReadsNestedJarInJarProvidesAndConflictsFromFabricJar()
    {
        var tempJar = Path.Combine(Path.GetTempPath(), $"wyden-fabric-nested-{Guid.NewGuid():N}.jar");
        try
        {
            byte[] nestedBytes;
            using (var ms = new MemoryStream())
            {
                using (var nz = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var ne = nz.CreateEntry("fabric.mod.json");
                    using var nw = new StreamWriter(ne.Open(), Encoding.UTF8);
                    nw.Write("""{ "schemaVersion": 1, "id": "fabric-rendering-fluids-v1", "version": "2.1.0+26.2" }""");
                }
                nestedBytes = ms.ToArray();
            }

            using (var zip = ZipFile.Open(tempJar, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("fabric.mod.json");
                using (var writer = new StreamWriter(entry.Open(), Encoding.UTF8))
                {
                    writer.Write("""
                    {
                      "schemaVersion": 1,
                      "id": "fabric-api",
                      "version": "0.161.0+26.2",
                      "provides": ["fabric"],
                      "jars": [{ "file": "META-INF/jars/fabric-rendering-fluids-v1.jar" }],
                      "conflicts": { "legacy-mod": "*" }
                    }
                    """);
                }

                var jarEntry = zip.CreateEntry("META-INF/jars/fabric-rendering-fluids-v1.jar");
                using var js = jarEntry.Open();
                js.Write(nestedBytes, 0, nestedBytes.Length);
            }

            var parsed = ModUpgradeConflictResolver.TryReadFabricJarConstraints(tempJar);
            Assert.NotNull(parsed);
            Assert.NotNull(parsed!.ProvidedVersions);
            Assert.True(parsed.ProvidedVersions!.ContainsKey("fabric"));
            Assert.Equal("2.1.0+26.2", parsed.ProvidedVersions["fabric-rendering-fluids-v1"]);
            Assert.True(parsed.Breaks.ContainsKey("legacy-mod"));
        }
        finally
        {
            try { File.Delete(tempJar); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void ReadsFabricModJsonConstraintsFromJar()
    {
        var tempJar = Path.Combine(Path.GetTempPath(), $"wyden-fabric-jar-{Guid.NewGuid():N}.jar");
        try
        {
            using (var zip = ZipFile.Open(tempJar, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("fabric.mod.json");
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write("""
                {
                  "schemaVersion": 1,
                  "id": "iris",
                  "version": "1.8.8+mc1.21.4",
                  "depends": {
                    "sodium": ">=0.6.6 <0.6.10"
                  },
                  "breaks": {
                    "optifabric": "*"
                  }
                }
                """);
            }

            var parsed = ModUpgradeConflictResolver.TryReadFabricJarConstraints(tempJar);
            Assert.NotNull(parsed);
            Assert.Equal("iris", parsed!.ModId);
            Assert.Equal("1.8.8+mc1.21.4", parsed.Version);
            Assert.True(parsed.Depends.ContainsKey("sodium"));
            Assert.True(ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate("0.6.8+mc1.21.4", parsed.Depends["sodium"]));
            Assert.False(ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate("0.6.13+mc1.21.4", parsed.Depends["sodium"]));
            Assert.True(parsed.Breaks.ContainsKey("optifabric"));
        }
        finally
        {
            try { File.Delete(tempJar); } catch { /* ignore */ }
        }
    }
}

public sealed class WindowsRecycleBinTests
{
    [Fact]
    public async Task MovesNestedInstanceDirectoryWithParenthesesToRecycleBinFromMtaThread()
    {
        var parent = Path.Combine(Path.GetTempPath(), $"wyden-rb-test-{Guid.NewGuid():N}");
        var instanceDir = Path.Combine(parent, "Fabric 26.2 (2)");
        try
        {
            Directory.CreateDirectory(Path.Combine(instanceDir, ".fabric", "remappedJars"));
            Directory.CreateDirectory(Path.Combine(instanceDir, "mods"));
            var roFile = Path.Combine(instanceDir, "mods", "readonly-test.jar");
            await File.WriteAllTextAsync(roFile, "test");
            File.SetAttributes(roFile, FileAttributes.ReadOnly);
            await File.WriteAllTextAsync(Path.Combine(instanceDir, "instance.json"), "{}");

            var res = await Task.Run(() => WindowsRecycleBin.MoveToRecycleBin(instanceDir));

            Assert.True(res.Success, $"Recycle Bin failed: code=0x{res.ErrorCode:X8} details={res.Details}");
            Assert.False(Directory.Exists(instanceDir));
        }
        finally
        {
            try { if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task ReleasesOrphanedModPowerShellScriptAndMovesInstanceDirToRecycleBin()
    {
        var parent = Path.Combine(Path.GetTempPath(), $"wyden-rb-orphan-{Guid.NewGuid():N}");
        var instanceDir = Path.Combine(parent, "Fabric 26.2 (orphan)");
        var scriptDir = Path.Combine(instanceDir, "config", "lyricsplus");
        var scriptPath = Path.Combine(scriptDir, "mock_bridge.ps1");
        Process? orphanProc = null;

        try
        {
            Directory.CreateDirectory(scriptDir);
            await File.WriteAllTextAsync(scriptPath, "Start-Sleep -Seconds 30");

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                WorkingDirectory = instanceDir,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);

            orphanProc = Process.Start(psi);
            Assert.NotNull(orphanProc);
            await Task.Delay(400);

            var res = await Task.Run(() => WindowsRecycleBin.MoveToRecycleBin(instanceDir));

            Assert.True(res.Success, $"Recycle Bin failed despite orphan cleanup: code=0x{res.ErrorCode:X8} details={res.Details}");
            Assert.False(Directory.Exists(instanceDir));
        }
        finally
        {
            if (orphanProc is not null)
            {
                try { if (!orphanProc.HasExited) orphanProc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                orphanProc.Dispose();
            }
            try { if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true); } catch { /* ignore */ }
        }
    }
}

internal sealed class TempPathService : IPathService
{
    public TempPathService(string root)
    {
        RootDirectory = root;
        Directory.CreateDirectory(root);
    }

    public string RootDirectory { get; }
    public string DatabaseFilePath => Path.Combine(RootDirectory, "wyden.db");
    public string SettingsFilePath => Path.Combine(RootDirectory, "settings.json");
    public string SyncProfileFilePath => Path.Combine(RootDirectory, "sync-profile.json");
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
    public string ContentIconsCacheDirectory => Path.Combine(CacheDirectory, "content-icons");
    public string LogsDirectory => Path.Combine(RootDirectory, "logs");

    public string GetInstanceDirectory(string instanceFolderKey) => Path.Combine(InstancesDirectory, instanceFolderKey);
    public string GetInstanceGameDirectory(string instanceFolderKey) => GetInstanceDirectory(instanceFolderKey);
    public string GetInstanceModsDirectory(string instanceFolderKey) => Path.Combine(GetInstanceDirectory(instanceFolderKey), "mods");
    public string GetInstanceManifestPath(string instanceFolderKey) => Path.Combine(GetInstanceDirectory(instanceFolderKey), "instance.json");
    public string ResolveUniqueInstanceFolderName(string instanceName, string? currentFolderName = null) => instanceName;
    public string RenameInstanceFolder(string oldFolderName, string newInstanceName) => newInstanceName;
    public string MigrateLegacyInstanceFolderIfNeeded(string instanceId, string instanceName, string? currentFolderName) => currentFolderName ?? instanceName;
    public void EnsureDirectoriesExist() => Directory.CreateDirectory(InstancesDirectory);
    public Task RelocateRootAsync(string newRootDirectory, bool moveExistingData, CancellationToken ct = default) => Task.CompletedTask;
}

internal sealed class StubSettingsStore : ISettingsStore
{
    public LauncherSettings Current { get; } = new() { Language = "ru" };
    public event EventHandler<LauncherSettings>? SettingsChanged { add { } remove { } }
    public Task<LauncherSettings> LoadAsync(CancellationToken ct = default) => Task.FromResult(Current);
    public Task SaveAsync(LauncherSettings settings, CancellationToken ct = default) => Task.CompletedTask;
    public Task<SyncProfile> LoadSyncProfileAsync(CancellationToken ct = default) => Task.FromResult(new SyncProfile());
    public Task SaveSyncProfileAsync(SyncProfile profile, CancellationToken ct = default) => Task.CompletedTask;
}

internal sealed class EmptyInstanceRepository : IInstanceRepository
{
    public Task<IReadOnlyList<Instance>> GetAllInstancesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Instance>>([]);
    public Task<Instance?> GetInstanceByIdAsync(string id, CancellationToken ct = default) => Task.FromResult<Instance?>(null);
    public Task UpsertInstanceAsync(Instance instance, CancellationToken ct = default) => Task.CompletedTask;
    public Task UpdateSortOrdersAsync(IReadOnlyList<(string Id, int SortOrder)> sortOrders, CancellationToken ct = default) => Task.CompletedTask;
    public Task DeleteInstanceAsync(string id, CancellationToken ct = default) => Task.CompletedTask;
    public Task<IReadOnlyList<InstanceGroup>> GetAllGroupsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<InstanceGroup>>([]);
    public Task UpsertGroupAsync(InstanceGroup group, CancellationToken ct = default) => Task.CompletedTask;
    public Task DeleteGroupAsync(string id, CancellationToken ct = default) => Task.CompletedTask;
}
