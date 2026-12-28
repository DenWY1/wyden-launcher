using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Backup;
using Wyden.Infrastructure.Catalog;
using Wyden.Infrastructure.Diagnostics;
using Wyden.Infrastructure.Java;
using Wyden.Infrastructure.Mods;
using Wyden.Infrastructure.Presence;
using Wyden.Infrastructure.Security;
using Wyden.Infrastructure.ServerHost;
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
    public void UnprotectsLegacyV0EncryptedPayload()
    {
        // Encrypt using legacy v0 salt bytes to verify upgrade compatibility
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

    [Fact]
    public async Task NormalizesLanguageCaseAndAoForPre16AndPre111Versions()
    {
        var pathService = new TempPathService(_tempRoot);
        var syncService = new SettingsSyncService(pathService, new StubSettingsStore());

        var profile = new SyncProfile
        {
            EnabledCategories = SyncCategories.ControlsAndAudio | SyncCategories.GraphicsAndUi,
            MasterOptions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["lang"] = "ru_ru",
                ["ao"] = "2",
                ["key_key.forward"] = "key.keyboard.w"
            }
        };

        var inst142 = new Instance { Id = "legacy-142", Name = "Vanilla 1.4.2", FolderName = "v142", MinecraftVersion = "1.4.2", SyncSettingsEnabled = true };
        await syncService.ApplyToInstanceAsync(inst142, profile);
        var opt142 = Path.Combine(pathService.GetInstanceGameDirectory(inst142.EffectiveFolderKey), "options.txt");
        var map142 = (await File.ReadAllLinesAsync(opt142))
            .Where(l => l.Contains(':'))
            .ToDictionary(l => l[..l.IndexOf(':')], l => l[(l.IndexOf(':') + 1)..]);

        Assert.Equal("ru_RU", map142["lang"]);
        Assert.Equal("true", map142["ao"]);
        Assert.False(map142.ContainsKey("key_key.forward"));

        // Pulling back from 1.4.2 must keep canonical lowercase lang and numeric ao in MasterOptions
        await syncService.PullFromInstanceAsync(inst142, profile);
        Assert.Equal("ru_ru", profile.MasterOptions["lang"]);
        Assert.Equal("2", profile.MasterOptions["ao"]);

        // 1.5.2 uses integer ao (0/1/2) but still requires xx_YY lang
        var inst152 = new Instance { Id = "legacy-152", Name = "Vanilla 1.5.2", FolderName = "v152", MinecraftVersion = "1.5.2", SyncSettingsEnabled = true };
        await syncService.ApplyToInstanceAsync(inst152, profile);
        var opt152 = Path.Combine(pathService.GetInstanceGameDirectory(inst152.EffectiveFolderKey), "options.txt");
        var map152 = (await File.ReadAllLinesAsync(opt152))
            .Where(l => l.Contains(':'))
            .ToDictionary(l => l[..l.IndexOf(':')], l => l[(l.IndexOf(':') + 1)..]);

        Assert.Equal("ru_RU", map152["lang"]);
        Assert.Equal("2", map152["ao"]);

        Assert.True(SettingsSyncService.IsLegacyLwjgl2Version("b1.7.3"));
        Assert.True(SettingsSyncService.IsPre111Version("1.10.2"));
        Assert.False(SettingsSyncService.IsPre111Version("1.11"));
        Assert.False(SettingsSyncService.IsPre111Version("26.2"));
    }

    [Fact]
    public void SanitizesPre16OptionsLanguageAgainstClientJar()
    {
        var gameDir = Path.Combine(_tempRoot, "pre16-game");
        Directory.CreateDirectory(gameDir);
        var jarPath = Path.Combine(_tempRoot, "1.5.2.jar");
        using (var zip = ZipFile.Open(jarPath, ZipArchiveMode.Create))
        {
            zip.CreateEntry("lang/en_US.lang");
            zip.CreateEntry("lang/ru_RU.lang");
        }

        // Case 1: lowercase ru_ru -> ru_RU
        var optionsPath = Path.Combine(gameDir, "options.txt");
        File.WriteAllLines(optionsPath, ["fov:0.5", "lang:ru_ru", "clouds:true"]);
        var fix1 = Wyden.Infrastructure.Minecraft.VanillaGameLauncher.SanitizePre16OptionsLanguage(gameDir, jarPath);
        Assert.NotNull(fix1);
        Assert.Equal(("ru_ru", "ru_RU"), fix1.Value);
        Assert.Contains("lang:ru_RU", File.ReadAllLines(optionsPath));

        // Case 2: already valid ru_RU -> no-op
        var fix2 = Wyden.Infrastructure.Minecraft.VanillaGameLauncher.SanitizePre16OptionsLanguage(gameDir, jarPath);
        Assert.Null(fix2);

        // Case 3: unsupported modern language code -> fallback to en_US
        File.WriteAllLines(optionsPath, ["lang:tok"]);
        var fix3 = Wyden.Infrastructure.Minecraft.VanillaGameLauncher.SanitizePre16OptionsLanguage(gameDir, jarPath);
        Assert.NotNull(fix3);
        Assert.Equal(("tok", "en_US"), fix3.Value);
        Assert.Contains("lang:en_US", File.ReadAllLines(optionsPath));

        // Version comparison sanity for legacy releases & old snapshots
        Assert.False(Wyden.Infrastructure.Minecraft.VanillaGameLauncher.IsVersionAtLeast("1.5.2", 1, 6));
        Assert.False(Wyden.Infrastructure.Minecraft.VanillaGameLauncher.IsVersionAtLeast("b1.7.3", 1, 6));
        Assert.True(Wyden.Infrastructure.Minecraft.VanillaGameLauncher.IsVersionAtLeast("1.6.4", 1, 6));
        Assert.False(Wyden.Infrastructure.Minecraft.VanillaGameLauncher.IsVersionAtLeast("13w36a", 1, 20));
        Assert.True(Wyden.Infrastructure.Minecraft.VanillaGameLauncher.IsVersionAtLeast("24w14a", 1, 20));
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

            // Regression: "OptiFine not detected" + ClientShutdownWatchdog must not blame OptiFine.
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
            TryPurgeTestItemFromRecycleBin(instanceDir);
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
            TryPurgeTestItemFromRecycleBin(instanceDir);
            try { if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true); } catch { /* ignore */ }
        }
    }

    private static void TryPurgeTestItemFromRecycleBin(string originalPath)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            var fullOriginal = Path.GetFullPath(originalPath);
            var root = Path.GetPathRoot(fullOriginal);
            var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(sid))
                return;

            var userBin = Path.Combine(root, "$Recycle.Bin", sid);
            if (!Directory.Exists(userBin))
                return;

            foreach (var metaFile in Directory.EnumerateFiles(userBin, "$I*"))
            {
                byte[] bytes;
                try { bytes = File.ReadAllBytes(metaFile); }
                catch { continue; }

                if (bytes.Length < 28)
                    continue;

                // Match original path in UTF-16LE metadata (case-insensitive)
                var text = System.Text.Encoding.Unicode.GetString(bytes, 24, bytes.Length - 24).TrimEnd('\0');
                if (!text.Contains(fullOriginal, StringComparison.OrdinalIgnoreCase))
                    continue;

                var suffix = Path.GetFileName(metaFile)[2..];
                var dataPath = Path.Combine(userBin, "$R" + suffix);
                try
                {
                    if (Directory.Exists(dataPath))
                    {
                        foreach (var f in Directory.EnumerateFiles(dataPath, "*", SearchOption.AllDirectories))
                            try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                        Directory.Delete(dataPath, recursive: true);
                    }
                    else if (File.Exists(dataPath))
                    {
                        File.SetAttributes(dataPath, FileAttributes.Normal);
                        File.Delete(dataPath);
                    }
                    File.Delete(metaFile);
                }
                catch { /* best-effort cleanup */ }
            }
        }
        catch { /* ignore */ }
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

public sealed class InstanceSnapshotServiceTests
{
    [Fact]
    public async Task CreatesDiffsAndRestoresModsConfigsAndMcVersionLosslessly()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-snap-test-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var db = new SqliteLauncherDatabase(paths);
            await db.InitializeAsync();
            var instanceRepo = new SqliteInstanceRepository(db);
            var modRepo = new SqliteModRepository(db);
            var manifestSvc = new InstanceManifestService(paths, modRepo);
            var httpFactory = new StubHttpClientFactoryService();
            var assetPool = new AssetPoolService(paths, httpFactory);
            var fileLink = new WindowsFileLinkService();
            var snapshotSvc = new InstanceSnapshotService(paths, modRepo, instanceRepo, manifestSvc, assetPool, fileLink);

            var inst = new Instance
            {
                Id = "inst-snap-1",
                Name = "SnapPack",
                FolderName = "SnapPack",
                MinecraftVersion = "1.21.1",
                LoaderType = ModLoaderType.Fabric,
                LoaderVersion = "0.16.9"
            };
            await instanceRepo.UpsertInstanceAsync(inst);

            var modsDir = paths.GetInstanceModsDirectory(inst.EffectiveFolderKey);
            var configDir = Path.Combine(paths.GetInstanceGameDirectory(inst.EffectiveFolderKey), "config");
            Directory.CreateDirectory(modsDir);
            Directory.CreateDirectory(configDir);

            WriteMinimalFabricJar(Path.Combine(modsDir, "sodium.jar"), "sodium", "Sodium", "0.6.5");
            WriteMinimalFabricJar(Path.Combine(modsDir, "iris.jar"), "iris", "Iris", "1.8.1");
            WriteMinimalFabricJar(Path.Combine(modsDir, "disabled-mod.jar.disabled"), "dismod", "Disabled Mod", "1.0.0");
            await File.WriteAllTextAsync(Path.Combine(configDir, "sodium-options.json"), "{\"quality\":\"high\"}");

            var snap = await snapshotSvc.CreateSnapshotAsync(inst, "Working 1.21.1", "Stable", isAuto: false, includeConfigs: true);
            Assert.Equal(3, snap.TotalModsCount);
            Assert.Equal(2, snap.EnabledModsCount);
            Assert.True(snap.HasConfigArchive);

            // Mutate instance: remove iris, toggle sodium off, add extra mod, change config & MC version
            File.Delete(Path.Combine(modsDir, "iris.jar"));
            File.Move(Path.Combine(modsDir, "sodium.jar"), Path.Combine(modsDir, "sodium.jar.disabled"));
            WriteMinimalFabricJar(Path.Combine(modsDir, "extra.jar"), "extra", "Extra Mod", "2.0.0");
            await File.WriteAllTextAsync(Path.Combine(configDir, "sodium-options.json"), "{\"quality\":\"broken\"}");
            inst.MinecraftVersion = "1.21.4";
            inst.LoaderVersion = "0.16.10";
            await instanceRepo.UpsertInstanceAsync(inst);

            var diff = await snapshotSvc.ComputeDiffAsync(inst, snap);
            Assert.True(diff.HasChanges);
            Assert.True(diff.MinecraftVersionChanged);
            Assert.True(diff.LoaderChanged);
            Assert.Contains("Extra Mod", diff.AddedSinceSnapshot);
            Assert.Contains("Iris", diff.RemovedSinceSnapshot);
            Assert.Contains("Sodium", diff.ChangedStateOrVersion);

            var restored = await snapshotSvc.RestoreSnapshotAsync(inst, snap.Id);
            Assert.Equal(3, restored.RestoredModsCount);
            Assert.Equal(1, restored.RemovedExtraModsCount);
            Assert.True(restored.RestoredConfigs);
            Assert.Empty(restored.MissingPoolFiles);

            Assert.True(File.Exists(Path.Combine(modsDir, "sodium.jar")));
            Assert.True(File.Exists(Path.Combine(modsDir, "iris.jar")));
            Assert.True(File.Exists(Path.Combine(modsDir, "disabled-mod.jar.disabled")));
            Assert.False(File.Exists(Path.Combine(modsDir, "extra.jar")));
            Assert.Equal("{\"quality\":\"high\"}", await File.ReadAllTextAsync(Path.Combine(configDir, "sodium-options.json")));
            Assert.Equal("1.21.1", inst.MinecraftVersion);
            Assert.Equal("0.16.9", inst.LoaderVersion);

            var postDiff = await snapshotSvc.ComputeDiffAsync(inst, snap);
            Assert.False(postDiff.HasChanges);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task PrunesExcessAutoSnapshotsWhilePreservingManualSnapshots()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-snap-prune-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var db = new SqliteLauncherDatabase(paths);
            await db.InitializeAsync();
            var instanceRepo = new SqliteInstanceRepository(db);
            var modRepo = new SqliteModRepository(db);
            var manifestSvc = new InstanceManifestService(paths, modRepo);
            var assetPool = new AssetPoolService(paths, new StubHttpClientFactoryService());
            var snapshotSvc = new InstanceSnapshotService(paths, modRepo, instanceRepo, manifestSvc, assetPool, new WindowsFileLinkService());

            var inst = new Instance
            {
                Id = "inst-prune-1",
                Name = "PrunePack",
                FolderName = "PrunePack",
                MinecraftVersion = "1.21.4",
                LoaderType = ModLoaderType.Fabric
            };
            await instanceRepo.UpsertInstanceAsync(inst);
            Directory.CreateDirectory(paths.GetInstanceModsDirectory(inst.EffectiveFolderKey));

            var manual = await snapshotSvc.CreateSnapshotAsync(inst, "Keep Manual", isAuto: false);
            for (var i = 0; i < 12; i++)
            {
                await snapshotSvc.CreateSnapshotAsync(inst, $"Auto {i}", isAuto: true);
                await Task.Delay(12);
            }

            var all = await snapshotSvc.ListSnapshotsAsync(inst);
            Assert.Contains(all, s => s.Id == manual.Id);
            Assert.Equal(10, all.Count(s => s.IsAuto));
            Assert.Equal(11, all.Count);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    internal static void WriteMinimalFabricJar(string path, string modId, string displayName, string version)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = zip.CreateEntry("fabric.mod.json");
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write($$"""
        {
          "schemaVersion": 1,
          "id": "{{modId}}",
          "name": "{{displayName}}",
          "version": "{{version}}"
        }
        """);
    }
}

public sealed class ModBisectServiceTests
{
    [Fact]
    public async Task BinarySearchFindsCulpritWhileKeepingCoreLibrariesPinned()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-bisect-test-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var db = new SqliteLauncherDatabase(paths);
            await db.InitializeAsync();
            var instanceRepo = new SqliteInstanceRepository(db);
            var modRepo = new SqliteModRepository(db);
            var manifestSvc = new InstanceManifestService(paths, modRepo);
            var assetPool = new AssetPoolService(paths, new StubHttpClientFactoryService());
            var fileLink = new WindowsFileLinkService();
            var modMgmt = new ModManagementService(paths, modRepo, assetPool, fileLink, manifestSvc);
            var snapshotSvc = new InstanceSnapshotService(paths, modRepo, instanceRepo, manifestSvc, assetPool, fileLink);
            var bisectSvc = new ModBisectService(paths, modRepo, modMgmt, snapshotSvc, manifestSvc);

            var inst = new Instance
            {
                Id = "inst-bisect-1",
                Name = "BisectPack",
                FolderName = "BisectPack",
                MinecraftVersion = "1.21.4",
                LoaderType = ModLoaderType.Fabric
            };
            await instanceRepo.UpsertInstanceAsync(inst);

            var modsDir = paths.GetInstanceModsDirectory(inst.EffectiveFolderKey);
            Directory.CreateDirectory(modsDir);

            // 2 core libraries (should stay pinned enabled throughout bisect)
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, "fabric-api-0.110.jar"), "fabric-api", "Fabric API", "0.110");
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, "cloth-config-15.jar"), "cloth-config", "Cloth Config", "15.0");

            // 6 suspect mods (culprit = delta.jar)
            string[] suspects = ["alpha.jar", "bravo.jar", "charlie.jar", "delta.jar", "echo.jar", "foxtrot.jar"];
            foreach (var s in suspects)
            {
                var id = Path.GetFileNameWithoutExtension(s);
                InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, s), id, $"Mod {id}", "1.0.0");
            }

            // 1 initially disabled mod (must remain disabled during bisect & after finish)
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, "pre-off.jar.disabled"), "preoff", "Pre Off", "1.0.0");

            var session = await bisectSvc.StartAsync(inst);
            Assert.Equal(ModBisectState.Running, session.State);
            Assert.Equal(2, session.PinnedLibraryFiles.Count);
            Assert.Equal(6, session.SuspectFiles.Count);
            Assert.Equal(3, session.EstimatedTotalSteps);

            var steps = 0;
            while (session.State == ModBisectState.Running && steps < 6)
            {
                // Core libraries must always stay enabled; originally disabled mod must stay disabled
                Assert.True(File.Exists(Path.Combine(modsDir, "fabric-api-0.110.jar")));
                Assert.True(File.Exists(Path.Combine(modsDir, "cloth-config-15.jar")));
                Assert.True(File.Exists(Path.Combine(modsDir, "pre-off.jar.disabled")));

                var culpritCurrentlyActive = File.Exists(Path.Combine(modsDir, "delta.jar"));
                session = await bisectSvc.ReportStepResultAsync(inst, culpritCurrentlyActive);
                steps++;
            }

            Assert.Equal(ModBisectState.FoundCulprit, session.State);
            Assert.Equal("delta.jar", session.CulpritFileName);
            Assert.Equal("Mod delta", session.CulpritDisplayName);
            Assert.True(steps <= 3);

            var finish = await bisectSvc.FinishAndRestoreAsync(inst, ModBisectFinishAction.KeepCulpritDisabled);
            Assert.True(finish.RestoredBaseline);
            Assert.Null(await bisectSvc.GetActiveSessionAsync(inst));

            // Culprit disabled, all innocent suspects + pinned libs restored enabled, pre-off still disabled
            Assert.True(File.Exists(Path.Combine(modsDir, "delta.jar.disabled")));
            Assert.False(File.Exists(Path.Combine(modsDir, "delta.jar")));
            Assert.True(File.Exists(Path.Combine(modsDir, "fabric-api-0.110.jar")));
            Assert.True(File.Exists(Path.Combine(modsDir, "alpha.jar")));
            Assert.True(File.Exists(Path.Combine(modsDir, "foxtrot.jar")));
            Assert.True(File.Exists(Path.Combine(modsDir, "pre-off.jar.disabled")));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task CancelBisectRestoresExactPreBisectState()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-bisect-cancel-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var db = new SqliteLauncherDatabase(paths);
            await db.InitializeAsync();
            var instanceRepo = new SqliteInstanceRepository(db);
            var modRepo = new SqliteModRepository(db);
            var manifestSvc = new InstanceManifestService(paths, modRepo);
            var assetPool = new AssetPoolService(paths, new StubHttpClientFactoryService());
            var fileLink = new WindowsFileLinkService();
            var modMgmt = new ModManagementService(paths, modRepo, assetPool, fileLink, manifestSvc);
            var snapshotSvc = new InstanceSnapshotService(paths, modRepo, instanceRepo, manifestSvc, assetPool, fileLink);
            var bisectSvc = new ModBisectService(paths, modRepo, modMgmt, snapshotSvc, manifestSvc);

            var inst = new Instance
            {
                Id = "inst-bisect-cancel",
                Name = "CancelPack",
                FolderName = "CancelPack",
                MinecraftVersion = "1.21.4",
                LoaderType = ModLoaderType.Fabric
            };
            await instanceRepo.UpsertInstanceAsync(inst);

            var modsDir = paths.GetInstanceModsDirectory(inst.EffectiveFolderKey);
            Directory.CreateDirectory(modsDir);
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, "m1.jar"), "m1", "M1", "1.0");
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, "m2.jar"), "m2", "M2", "1.0");
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, "m3.jar"), "m3", "M3", "1.0");
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, "m4.jar"), "m4", "M4", "1.0");

            await bisectSvc.StartAsync(inst);
            Assert.Equal(2, Directory.EnumerateFiles(modsDir, "*.jar").Count());

            var res = await bisectSvc.FinishAndRestoreAsync(inst, ModBisectFinishAction.CancelRestoreAll);
            Assert.True(res.RestoredBaseline);
            Assert.Equal(4, Directory.EnumerateFiles(modsDir, "*.jar").Count());
            Assert.Empty(Directory.EnumerateFiles(modsDir, "*.disabled"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task HealthyPackReturnsNoCulpritInsteadOfFalsePositive()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-bisect-healthy-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var db = new SqliteLauncherDatabase(paths);
            await db.InitializeAsync();
            var instanceRepo = new SqliteInstanceRepository(db);
            var modRepo = new SqliteModRepository(db);
            var manifestSvc = new InstanceManifestService(paths, modRepo);
            var assetPool = new AssetPoolService(paths, new StubHttpClientFactoryService());
            var fileLink = new WindowsFileLinkService();
            var modMgmt = new ModManagementService(paths, modRepo, assetPool, fileLink, manifestSvc);
            var snapshotSvc = new InstanceSnapshotService(paths, modRepo, instanceRepo, manifestSvc, assetPool, fileLink);
            var bisectSvc = new ModBisectService(paths, modRepo, modMgmt, snapshotSvc, manifestSvc);

            var inst = new Instance
            {
                Id = "inst-bisect-healthy",
                Name = "HealthyPack",
                FolderName = "HealthyPack",
                MinecraftVersion = "1.21.4",
                LoaderType = ModLoaderType.Fabric
            };
            await instanceRepo.UpsertInstanceAsync(inst);

            var modsDir = paths.GetInstanceModsDirectory(inst.EffectiveFolderKey);
            Directory.CreateDirectory(modsDir);
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, "m1.jar"), "m1", "M1", "1.0");
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, "m2.jar"), "m2", "M2", "1.0");
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, "m3.jar"), "m3", "M3", "1.0");
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(Path.Combine(modsDir, "m4.jar"), "m4", "M4", "1.0");

            var session = await bisectSvc.StartAsync(inst);
            var guard = 0;
            while (session.State == ModBisectState.Running && guard < 10)
            {
                session = await bisectSvc.ReportStepResultAsync(inst, issueReproduced: false);
                guard++;
            }

            Assert.Equal(ModBisectState.NoCulpritFound, session.State);
            Assert.Null(session.CulpritFileName);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }
}

internal sealed class StubHttpClientFactoryService : IHttpClientFactoryService
{
    public HttpClient CreateClient(string? clientName = null) => new();
    public void ApplyProxySettings(ProxySettings settings) { }
    public Task<ProxyTestResult> TestConnectivityAsync(ProxySettings settings, CancellationToken ct = default) =>
        Task.FromResult(new ProxyTestResult(true, 1, "OK"));
}

public sealed class ForgeNeoForgeCompatibilityTests
{
    [Theory]
    [InlineData("1.20.1", "[1.20.1,1.21)", true)]
    [InlineData("1.20.4", "[1.20.1,1.21)", true)]
    [InlineData("1.21.0", "[1.20.1,1.21)", false)]
    [InlineData("1.21.1", "[1.21.1]", true)]
    [InlineData("1.21.4", "[1.21.1]", false)]
    [InlineData("47.3.0", "[47,)", true)]
    [InlineData("46.0.1", "[47,)", false)]
    [InlineData("0.3.5", "(0.3.0,0.4.0]", true)]
    [InlineData("0.3.0", "(0.3.0,0.4.0]", false)]
    [InlineData("1.21.4", "[1.20.1,1.20.4],[1.21,)", true)]
    [InlineData("1.20.6", "[1.20.1,1.20.4],[1.21,)", false)]
    public void EvaluatesMavenVersionRangesAccurately(string actual, string range, bool expected)
    {
        Assert.Equal(expected, ModUpgradeConflictResolver.SatisfiesMavenVersionRange(actual, range));
        Assert.Equal(expected, ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate(actual, [range]));
    }

    [Fact]
    public void ParsesNeoForgeModsTomlAndDetectsDependencyAndIncompatibleConflicts()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wyden-neoforge-compat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var libJar = Path.Combine(dir, "sodium-neoforge.jar");
            using (var zip = ZipFile.Open(libJar, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "META-INF/MANIFEST.MF", "Manifest-Version: 1.0\r\nImplementation-Version: 0.6.13\r\n");
                WriteZipEntry(zip, "META-INF/neoforge.mods.toml", """
                    modLoader="javafml"
                    [[mods]]
                    modId="sodium"
                    version="${file.jarVersion}"

                    [[dependencies.sodium]]
                    modId="minecraft"
                    type="required"
                    versionRange="[1.21.1,1.21.2)"

                    [[dependencies.sodium]]
                    modId="optifine"
                    type="incompatible"
                    versionRange="*"
                    """);
            }

            var addonJar = Path.Combine(dir, "iris-neoforge.jar");
            using (var zip = ZipFile.Open(addonJar, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "META-INF/neoforge.mods.toml", """
                    [[mods]]
                    modId="iris"
                    version="1.8.1"

                    [[dependencies.iris]]
                    modId="sodium"
                    type="required"
                    versionRange="[0.6.0,0.6.10)"
                    """);
            }

            var optiJar = Path.Combine(dir, "optifine-dummy.jar");
            using (var zip = ZipFile.Open(optiJar, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "META-INF/neoforge.mods.toml", """
                    [[mods]]
                    modId="optifine"
                    version="1.0.0"
                    """);
            }

            var cSodium = ModUpgradeConflictResolver.TryReadModJarConstraints(libJar, ModLoaderType.NeoForge);
            var cIris = ModUpgradeConflictResolver.TryReadModJarConstraints(addonJar, ModLoaderType.NeoForge);
            var cOpti = ModUpgradeConflictResolver.TryReadModJarConstraints(optiJar, ModLoaderType.NeoForge);

            Assert.NotNull(cSodium);
            Assert.Equal("0.6.13", cSodium!.Version);
            Assert.NotNull(cIris);
            Assert.NotNull(cOpti);

            var violations = ModUpgradeConflictResolver.ValidateModSet(
                [cSodium, cIris, cOpti],
                targetMinecraftVersion: "1.21.1",
                loaderType: ModLoaderType.NeoForge,
                targetLoaderVersion: "21.1.90");

            Assert.Contains(violations, v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.ModDependencyVersionMismatch && v.TargetModId == "sodium");
            Assert.Contains(violations, v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.ModBreaksConflict && v.TargetModId == "optifine");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void ParsesForgeModsTomlAndDetectsMcAndForgeRangeMismatch()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wyden-forge-compat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var forgeJar = Path.Combine(dir, "create-forge.jar");
            using (var zip = ZipFile.Open(forgeJar, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "META-INF/mods.toml", """
                    [[mods]]
                    modId="create"
                    version="0.5.1.f"

                    [[dependencies.create]]
                    modId="minecraft"
                    mandatory=true
                    versionRange="[1.20.1,1.20.2)"

                    [[dependencies.create]]
                    modId="forge"
                    mandatory=true
                    versionRange="[47.2.0,)"
                    """);
            }

            var c = ModUpgradeConflictResolver.TryReadModJarConstraints(forgeJar, ModLoaderType.Forge);
            Assert.NotNull(c);

            var okViolations = ModUpgradeConflictResolver.ValidateModSet([c], "1.20.1", ModLoaderType.Forge, "47.3.0");
            Assert.Empty(okViolations);

            var badViolations = ModUpgradeConflictResolver.ValidateModSet([c], "1.21.1", ModLoaderType.Forge, "46.0.0");
            Assert.Contains(badViolations, v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.MinecraftVersionMismatch);
            Assert.Contains(badViolations, v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.LoaderVersionMismatch);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }
}

public sealed class LocalServerHostServiceTests
{
    [Fact]
    public async Task ReadsAndWritesServerPropertiesPreservingCommentsAndUnknownKeys()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-srvhost-props-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var svc = CreateHostService(paths);
            var cfg = new LocalHostedServerConfig { Id = "srv-1", Name = "TestSrv", FolderName = "TestSrv" };
            var dir = svc.GetServerDirectory(cfg);
            Directory.CreateDirectory(dir);

            var propPath = Path.Combine(dir, "server.properties");
            await File.WriteAllTextAsync(propPath, "# My custom header\nlevel-seed=424242\nserver-port=25565\nmotd=Old MOTD\n");

            await svc.WriteServerPropertiesAsync(cfg, new Dictionary<string, string>
            {
                ["server-port"] = "25570",
                ["motd"] = "Wyden SMP",
                ["online-mode"] = "false"
            });

            var raw = await File.ReadAllTextAsync(propPath);
            Assert.Contains("# My custom header", raw);
            Assert.Contains("level-seed=424242", raw);

            var readBack = await svc.ReadServerPropertiesAsync(cfg);
            Assert.Equal("25570", readBack["server-port"]);
            Assert.Equal("Wyden SMP", readBack["motd"]);
            Assert.Equal("false", readBack["online-mode"]);
            Assert.Equal("424242", readBack["level-seed"]);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task ReadsOpsWhitelistAndBannedPlayersJson()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-srvhost-players-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var svc = CreateHostService(paths);
            var cfg = new LocalHostedServerConfig { Id = "srv-2", Name = "PlayersSrv", FolderName = "PlayersSrv" };
            var dir = svc.GetServerDirectory(cfg);
            Directory.CreateDirectory(dir);

            await File.WriteAllTextAsync(Path.Combine(dir, "ops.json"), """[{"uuid":"111","name":"DenWY_","level":4}]""");
            await File.WriteAllTextAsync(Path.Combine(dir, "whitelist.json"), """[{"uuid":"111","name":"DenWY_"},{"uuid":"222","name":"Alex"}]""");
            await File.WriteAllTextAsync(Path.Combine(dir, "banned-players.json"), """[{"uuid":"333","name":"Griefer"}]""");

            var players = await svc.ReadPlayersAsync(cfg);
            Assert.Equal(3, players.Count);

            var den = Assert.Single(players, p => p.Name == "DenWY_");
            Assert.True(den.IsOp);
            Assert.True(den.IsWhitelisted);
            Assert.False(den.IsBanned);

            var griefer = Assert.Single(players, p => p.Name == "Griefer");
            Assert.True(griefer.IsBanned);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task ServerFileManagerOperationsWorkSafelyAndBlockTraversal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-srvhost-fm-{Guid.NewGuid():N}");
        var hostUploadDir = Path.Combine(Path.GetTempPath(), $"wyden-srvhost-up-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var svc = CreateHostService(paths);
            var cfg = new LocalHostedServerConfig { Id = "srv-fm", Name = "FmSrv", FolderName = "FmSrv" };
            var dir = svc.GetServerDirectory(cfg);
            Directory.CreateDirectory(dir);
            await svc.SaveServerConfigAsync(cfg);

            // Create nested directory and file, write & read text atomically
            await svc.CreateDirectoryAsync(cfg, string.Empty, "config");
            await svc.CreateEmptyFileAsync(cfg, "config", "notes.txt");
            await svc.WriteTextFileAsync(cfg, "config/notes.txt", "hello wyden");
            Assert.Equal("hello wyden", await svc.ReadTextFileAsync(cfg, "config/notes.txt"));

            // Listing populates RelativePath
            var cfgEntries = await svc.ListFilesAsync(cfg, "config");
            var notesEntry = Assert.Single(cfgEntries);
            Assert.Equal("config/notes.txt", notesEntry.RelativePath);

            // Reject binary file with null byte in text editor
            await File.WriteAllBytesAsync(Path.Combine(dir, "config", "bin.dat"), [0x50, 0x4B, 0x00, 0x04]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ReadTextFileAsync(cfg, "config/bin.dat"));

            // Case-only rename on Windows + standard rename
            await svc.RenameEntryAsync(cfg, "config/notes.txt", "Notes.txt");
            Assert.True(File.Exists(Path.Combine(dir, "config", "Notes.txt")));
            await svc.RenameEntryAsync(cfg, "config/Notes.txt", "readme.txt");
            Assert.True(File.Exists(Path.Combine(dir, "config", "readme.txt")));

            // Duplicate file & folder
            await svc.DuplicateEntryAsync(cfg, "config/readme.txt");
            Assert.True(File.Exists(Path.Combine(dir, "config", "readme (copy).txt")));

            // Move file into subfolder & block moving folder into itself
            await svc.CreateDirectoryAsync(cfg, "config", "sub");
            await svc.MoveEntryAsync(cfg, "config/readme (copy).txt", "config/sub");
            Assert.True(File.Exists(Path.Combine(dir, "config", "sub", "readme (copy).txt")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.MoveEntryAsync(cfg, "config", "config/sub"));

            // Upload host file
            Directory.CreateDirectory(hostUploadDir);
            var extFile = Path.Combine(hostUploadDir, "uploaded.yml");
            await File.WriteAllTextAsync(extFile, "enabled: true\n");
            var uploadedCount = await svc.UploadFilesAsync(cfg, "config", [extFile]);
            Assert.Equal(1, uploadedCount);
            Assert.Equal("enabled: true\n", await svc.ReadTextFileAsync(cfg, "config/uploaded.yml"));

            // Archive folder + file into ZIP (skipping session.lock), then extract to new dir
            await File.WriteAllTextAsync(Path.Combine(dir, "config", "session.lock"), "locked");
            var zipName = await svc.ArchiveEntriesToZipAsync(cfg, string.Empty, ["config"]);
            Assert.EndsWith(".zip", zipName, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(dir, zipName)));

            await svc.CreateDirectoryAsync(cfg, string.Empty, "unpacked");
            await svc.ExtractZipAsync(cfg, zipName, "unpacked");
            Assert.True(File.Exists(Path.Combine(dir, "unpacked", "config", "readme.txt")));
            Assert.False(File.Exists(Path.Combine(dir, "unpacked", "config", "session.lock")));

            // ZipSlip traversal inside malicious ZIP must be blocked
            var evilZip = Path.Combine(dir, "evil.zip");
            using (var z = ZipFile.Open(evilZip, ZipArchiveMode.Create))
            {
                var bad = z.CreateEntry("../../escaped.txt");
                using var sw = new StreamWriter(bad.Open());
                sw.Write("nope");
            }
            await Assert.ThrowsAnyAsync<Exception>(() => svc.ExtractZipAsync(cfg, "evil.zip", "unpacked"));
            Assert.False(File.Exists(Path.Combine(root, "escaped.txt")));

            // Protected system metadata file & path traversal must be blocked
            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.DeleteEntriesAsync(cfg, [".wyden-server.json"]));
            await Assert.ThrowsAnyAsync<Exception>(() => svc.ReadTextFileAsync(cfg, "../outside.txt"));

            // Delete entries
            await svc.DeleteEntriesAsync(cfg, ["unpacked", zipName, "evil.zip"]);
            Assert.False(Directory.Exists(Path.Combine(dir, "unpacked")));
            Assert.False(File.Exists(Path.Combine(dir, zipName)));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
            try { if (Directory.Exists(hostUploadDir)) Directory.Delete(hostUploadDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task CreatesWorldBackupWhileRegionFileIsOpenForReadWrite()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-srvhost-livebak-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var svc = CreateHostService(paths);
            var cfg = new LocalHostedServerConfig { Id = "srv-bak", Name = "LiveBak", FolderName = "LiveBak" };
            var dir = svc.GetServerDirectory(cfg);
            var regionDir = Path.Combine(dir, "world", "dimensions", "minecraft", "overworld", "region");
            Directory.CreateDirectory(regionDir);

            var mcaPath = Path.Combine(regionDir, "r.-1.-1.mca");
            var lockPath = Path.Combine(dir, "world", "session.lock");
            await File.WriteAllBytesAsync(mcaPath, [1, 2, 3, 4, 5, 6, 7, 8]);
            await File.WriteAllTextAsync(lockPath, "lock");

            // Simulate running JVM: exclusive session.lock + ReadWrite/ShareReadWrite region file
            using var sessionLock = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var openMca = new FileStream(mcaPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

            var backup = await svc.CreateWorldBackupAsync(cfg);
            Assert.True(File.Exists(backup.FullPath));
            Assert.True(backup.SizeBytes > 0);

            using var zip = ZipFile.OpenRead(backup.FullPath);
            Assert.Contains(zip.Entries, e => e.FullName.EndsWith("r.-1.-1.mca", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith("session.lock", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    private static LocalServerHostService CreateHostService(IPathService paths)
    {
        var http = new StubHttpClientFactoryService();
        return new LocalServerHostService(
            paths,
            http,
            new StubVersionCatalog(),
            new StubModLoaderService(),
            new StubJavaManager());
    }

    private sealed class StubVersionCatalog : IMinecraftVersionCatalog
    {
        public Task<MinecraftVersionManifest> GetManifestAsync(bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult(new MinecraftVersionManifest("1.21.4", "1.21.4", []));
        public Task<string> EnsureVersionJsonAsync(string versionId, CancellationToken ct = default) =>
            Task.FromResult(string.Empty);
    }

    private sealed class StubModLoaderService : IModLoaderService
    {
        public Task<IReadOnlySet<string>?> GetSupportedMinecraftVersionsAsync(ModLoaderType loaderType, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlySet<string>?>(null);
        public Task<IReadOnlyList<ModLoaderVersionInfo>> GetAvailableVersionsAsync(ModLoaderType loaderType, string minecraftVersion, bool includeUnstable = true, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ModLoaderVersionInfo>>([]);
        public Task<ModLoaderInstallResult> EnsureInstalledAsync(Instance instance, string minecraftClientJarPath, string javaExecutablePath, IProgress<ModLoaderInstallProgress>? progress = null, Action<string>? logCallback = null, CancellationToken ct = default) =>
            Task.FromResult(new ModLoaderInstallResult(string.Empty, string.Empty, string.Empty));
    }

    private sealed class StubJavaManager : IJavaManager
    {
        public Task<IReadOnlyList<JavaRuntime>> GetAvailableRuntimesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<JavaRuntime>>([]);
        public Task<IReadOnlyList<JavaRuntime>> ScanSystemJavaAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<JavaRuntime>>([]);
        public Task<JavaRuntime> EnsureJavaMajorVersionAsync(int majorVersion, IProgress<double>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(new JavaRuntime { MajorVersion = majorVersion, ExecutablePath = "java.exe" });
    }
}

public sealed class DiscordRichPresenceTests
{
    [Fact]
    public void BuildsValidLittleEndianIpcFrame()
    {
        const string json = """{"v":1,"client_id":"123456"}""";
        var frame = DiscordRichPresenceService.BuildIpcFrame(0, json);
        var payloadBytes = Encoding.UTF8.GetBytes(json);

        Assert.Equal(8 + payloadBytes.Length, frame.Length);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(0, 4)));
        Assert.Equal(payloadBytes.Length, BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(4, 4)));
        Assert.Equal(json, Encoding.UTF8.GetString(frame, 8, payloadBytes.Length));
    }

    [Fact]
    public void BuildsActivityJsonRespectingServerAddressPrivacy()
    {
        var state = new PresenceState(PresenceActivityKind.PlayingServer, "MySMP", "1.21.4", "secret.server.net");
        var ts = DateTimeOffset.FromUnixTimeSeconds(1700000000);

        var privateJson = DiscordRichPresenceService.BuildSetActivityJson(state, 999, ts, showServerAddress: false, isEnglish: false, nonce: "n1");
        Assert.DoesNotContain("secret.server.net", privateJson);
        Assert.Contains("MySMP (1.21.4)", privateJson);
        Assert.Contains("В мультиплеере", privateJson);

        var publicJson = DiscordRichPresenceService.BuildSetActivityJson(state, 999, ts, showServerAddress: true, isEnglish: true, nonce: "n2");
        Assert.Contains("Server: secret.server.net", publicJson);

        var offlineJson = DiscordRichPresenceService.BuildSetActivityJson(new PresenceState(PresenceActivityKind.Offline), 999, ts, false, true, "n3");
        using var doc = JsonDocument.Parse(offlineJson);
        Assert.Equal("SET_ACTIVITY", doc.RootElement.GetProperty("cmd").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("args").GetProperty("activity").ValueKind);
    }

    [Fact]
    public void ParsesDiscordIpcHandshakeAndErrorFrames()
    {
        var ready = DiscordRichPresenceService.ParseDiscordIpcResponse(1, """{"cmd":"DISPATCH","evt":"READY","data":{"v":1}}""");
        Assert.True(ready.Ok);
        Assert.Null(ready.ErrorMessage);

        var closed = DiscordRichPresenceService.ParseDiscordIpcResponse(2, """{"code":4000,"message":"Invalid Client ID"}""");
        Assert.False(closed.Ok);
        Assert.Equal("Invalid Client ID", closed.ErrorMessage);

        var errEvt = DiscordRichPresenceService.ParseDiscordIpcResponse(1, """{"cmd":"SET_ACTIVITY","evt":"ERROR","data":{"code":4004,"message":"Invalid activity payload"}}""");
        Assert.False(errEvt.Ok);
        Assert.Equal("Invalid activity payload", errEvt.ErrorMessage);
    }

    [Fact]
    public async Task DownloadManagerPersistsVerifiedHashCacheAndDetectsModifiedFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-dl-cache-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var settings = new JsonSettingsStore(paths);
            await settings.LoadAsync();
            var http = new StubHttpClientFactoryService();

            var file = Path.Combine(root, "assets", "objects", "aa", "testobj");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var content = "wyden-fast-launch-asset"u8.ToArray();
            await File.WriteAllBytesAsync(file, content);
            var expectedSha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(content)).ToLowerInvariant();

            var dm1 = new Wyden.Infrastructure.Downloads.DownloadManager(http, settings, paths);
            await dm1.DownloadBatchAsync("Test", [new DownloadTaskItem
            {
                Title = "testobj",
                Url = "http://127.0.0.1:1/should-not-be-called",
                DestinationPath = file,
                ExpectedSha1 = expectedSha1,
                TotalBytes = content.Length
            }]);

            // Wait briefly for background cache flush
            var cacheFile = Path.Combine(paths.CacheDirectory, "verified-hashes.json");
            for (var i = 0; i < 20 && !File.Exists(cacheFile); i++)
                await Task.Delay(50);
            Assert.True(File.Exists(cacheFile));

            // Second DownloadManager loads persisted verified cache and succeeds without network
            var dm2 = new Wyden.Infrastructure.Downloads.DownloadManager(http, settings, paths);
            await dm2.DownloadBatchAsync("Test2", [new DownloadTaskItem
            {
                Title = "testobj",
                Url = "http://127.0.0.1:1/should-not-be-called",
                DestinationPath = file,
                ExpectedSha1 = expectedSha1,
                TotalBytes = content.Length
            }]);

            // Corrupting the file on disk (even with same length + new mtime) must invalidate cache and attempt re-download
            var corrupted = "XXXXX-fast-launch-asset"u8.ToArray();
            Assert.Equal(content.Length, corrupted.Length);
            await File.WriteAllBytesAsync(file, corrupted);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));

            await Assert.ThrowsAsync<IOException>(() => dm2.DownloadBatchAsync("TestCorrupt", [new DownloadTaskItem
            {
                Title = "testobj",
                Url = "http://127.0.0.1:1/should-fail-redownload",
                DestinationPath = file,
                ExpectedSha1 = expectedSha1,
                TotalBytes = content.Length
            }]));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }
}

public sealed class QuiltLoaderAndConstraintsTests
{
    [Fact]
    public void QuiltCompatibilityMatchesModernVersionsAndSnapshots()
    {
        Assert.True(ModLoaderCompatibility.IsPlausiblySupported(ModLoaderType.Quilt, "1.14.4"));
        Assert.True(ModLoaderCompatibility.IsPlausiblySupported(ModLoaderType.Quilt, "1.21.4"));
        Assert.True(ModLoaderCompatibility.IsPlausiblySupported(ModLoaderType.Quilt, "26.2"));
        Assert.True(ModLoaderCompatibility.IsPlausiblySupported(ModLoaderType.Quilt, "25w06a", isSnapshot: true));
        Assert.False(ModLoaderCompatibility.IsPlausiblySupported(ModLoaderType.Quilt, "1.12.2"));
        Assert.False(ModLoaderCompatibility.IsPlausiblySupported(ModLoaderType.Quilt, "b1.7.3", isOldBetaOrAlpha: true));
    }

    [Fact]
    public void ReadsQuiltModJsonAndFallsBackToFabricModJsonForQuiltInstances()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wyden-quilt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var quiltJar = Path.Combine(dir, "quilt-sample.jar");
            using (var zip = ZipFile.Open(quiltJar, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("quilt.mod.json");
                using var sw = new StreamWriter(entry.Open(), Encoding.UTF8);
                sw.Write("""
                {
                  "schema_version": 1,
                  "quilt_loader": {
                    "id": "quilt_sample",
                    "version": "2.1.0",
                    "provides": ["quilt_alias", { "id": "extra_api", "version": "1.5.0" }],
                    "depends": [
                      { "id": "quilt_loader", "versions": ">=0.25.0" },
                      { "id": "minecraft", "versions": ">=1.21.1" },
                      { "id": "fabric_helper", "versions": ">=1.0.0" },
                      { "id": "optional_mod", "versions": ">=9.0.0", "optional": true }
                    ],
                    "breaks": [
                      { "id": "bad_mod", "versions": "*" }
                    ]
                  }
                }
                """);
            }

            var fabricJar = Path.Combine(dir, "fabric-helper.jar");
            InstanceSnapshotServiceTests.WriteMinimalFabricJar(fabricJar, "fabric_helper", "Fabric Helper", "1.2.0");

            var q = ModUpgradeConflictResolver.TryReadModJarConstraints(quiltJar, ModLoaderType.Quilt);
            var f = ModUpgradeConflictResolver.TryReadModJarConstraints(fabricJar, ModLoaderType.Quilt);

            Assert.NotNull(q);
            Assert.Equal("quilt_sample", q!.ModId);
            Assert.Equal("2.1.0", q.Version);
            Assert.NotNull(q.ProvidedVersions);
            Assert.True(q.ProvidedVersions!.ContainsKey("quilt_alias"));
            Assert.Equal("1.5.0", q.ProvidedVersions["extra_api"]);
            Assert.False(q.Depends.ContainsKey("optional_mod"));
            Assert.True(q.Breaks.ContainsKey("bad_mod"));

            Assert.NotNull(f);
            Assert.Equal("fabric_helper", f!.ModId);

            // Valid with Quilt Loader 0.30.2 on MC 1.21.4
            var ok = ModUpgradeConflictResolver.ValidateModSet([q, f], "1.21.4", ModLoaderType.Quilt, "0.30.2");
            Assert.Empty(ok);

            // Loader mismatch when Quilt Loader is too old (0.20.0 < 0.25.0)
            var oldLoader = ModUpgradeConflictResolver.ValidateModSet([q, f], "1.21.4", ModLoaderType.Quilt, "0.20.0");
            Assert.Contains(oldLoader, v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.LoaderVersionMismatch && v.TargetModId == "quilt_loader");
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }
}

public sealed class JavaVersionAndAdoptiumParsingTests
{
    [Theory]
    [InlineData("auto", "1.12.2", 8)]
    [InlineData("auto", "1.16.5", 8)]
    [InlineData("auto", "1.17.1", 16)]
    [InlineData("auto", "1.18.2", 17)]
    [InlineData("auto", "1.20.4", 17)]
    [InlineData("auto", "1.20.5", 21)]
    [InlineData("auto", "1.21.4", 21)]
    [InlineData("auto", "26.2", 25)]
    [InlineData("25", "1.21.4", 25)]
    [InlineData("16", "1.17.1", 16)]
    [InlineData("11", "1.16.5", 11)]
    [InlineData("8", "1.21.4", 8)]
    public void ResolvesExpectedJavaMajorForAllMinecraftVersionsAndProfiles(string profile, string mcVersion, int expectedMajor)
    {
        Assert.Equal(expectedMajor, LocalServerHostService.ResolveRequiredJavaMajor(profile, mcVersion));
    }

    [Fact]
    public void ParsesBothAdoptiumLatestAndFeatureReleasesSchemas()
    {
        const string latestJson = """
        [
          {
            "release_name": "jdk-25.0.5+2",
            "binary": {
              "package": {
                "link": "https://example.org/OpenJDK25U-jre_x64_windows_hotspot.zip",
                "checksum": "abc123",
                "size": 42000000
              }
            }
          }
        ]
        """;

        var latest = AdoptiumJavaManager.TryParseAdoptiumLatestAssetJson(latestJson, 25);
        Assert.NotNull(latest);
        Assert.Equal("jdk-25.0.5+2", latest!.Value.ReleaseName);
        Assert.EndsWith(".zip", latest.Value.Url);

        const string featureJson = """
        [
          {
            "release_name": "jdk-16.0.2+7",
            "binaries": [
              {
                "package": {
                  "link": "https://example.org/OpenJDK16U-jdk_x64_windows_hotspot_16.0.2_7.zip",
                  "checksum": "def456",
                  "size": 180000000
                }
              }
            ]
          }
        ]
        """;

        var feature = AdoptiumJavaManager.TryParseAdoptiumFeatureReleaseJson(featureJson, 16);
        Assert.NotNull(feature);
        Assert.Equal("jdk-16.0.2+7", feature!.Value.ReleaseName);
        Assert.Equal("def456", feature.Value.Sha256);
    }

    [Fact]
    public void ParsesAzulZuluWinX64AndSkips32BitPackages()
    {
        const string listJson = """
        [
          { "package_uuid": "uuid-32", "name": "zulu21.54.201-ca-jre21.0.13.1-win_i686.zip" },
          { "package_uuid": "uuid-64", "name": "zulu21.54.201-ca-jre21.0.13.1-win_x64.zip" }
        ]
        """;

        var uuid = AdoptiumJavaManager.TryParseAzulPackageUuid(listJson);
        Assert.Equal("uuid-64", uuid);

        const string detailJson = """
        {
          "name": "zulu21.54.201-ca-jre21.0.13.1-win_x64.zip",
          "download_url": "https://cdn.azul.com/zulu/bin/zulu21.54.201-ca-jre21.0.13.1-win_x64.zip",
          "sha256_hash": "888995f73829abcdef0123456789abcdef0123456789abcdef0123456789abcd",
          "size": 49123456
        }
        """;

        var detail = AdoptiumJavaManager.TryParseAzulPackageDetailJson(detailJson, 21);
        Assert.NotNull(detail);
        Assert.Equal("https://cdn.azul.com/zulu/bin/zulu21.54.201-ca-jre21.0.13.1-win_x64.zip", detail!.Value.Url);
        Assert.Equal("888995f73829abcdef0123456789abcdef0123456789abcdef0123456789abcd", detail.Value.Sha256);
        Assert.Equal(49123456, detail.Value.Size);
        Assert.Equal("zulu21.54.201-ca-jre21.0.13.1-win_x64", detail.Value.ReleaseName);
    }

    [Theory]
    [InlineData(4096, 2048)]
    [InlineData(8192, 6144)]
    [InlineData(16384, 14336)]
    [InlineData(24576, 20480)]
    [InlineData(32768, 28672)]
    [InlineData(49152, 45056)]
    [InlineData(65536, 61440)]
    [InlineData(131072, 126976)]
    public void SystemMemoryHelperComputesSafeMaxRamForDifferentPcSizes(int totalRamMb, int expectedMaxMb)
    {
        Assert.Equal(expectedMaxMb, Wyden.Core.Helpers.SystemMemoryHelper.ComputeMaxAllocatableRamMb(totalRamMb));
    }

    [Theory]
    [InlineData(16050, 16384)]
    [InlineData(14336, 14336)]
    [InlineData(32068, 32768)]
    [InlineData(48330, 49152)]
    [InlineData(64600, 65536)]
    public void SystemMemoryHelperNormalizesMinorHardwareCarveOuts(int rawMb, int expectedMb)
    {
        Assert.Equal(expectedMb, Wyden.Core.Helpers.SystemMemoryHelper.NormalizeDetectedTotalRamMb(rawMb));
    }

    [Fact]
    public void LocalArchiveIconExtractorExtractsFabricForgeQuiltAndResourcePackIcons()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-icon-extract-{Guid.NewGuid():N}");
        var cacheDir = Path.Combine(root, "cache");
        Directory.CreateDirectory(root);
        try
        {
            var fakePng = new byte[128];
            fakePng[0] = 0x89; fakePng[1] = 0x50; fakePng[2] = 0x4E; fakePng[3] = 0x47;

            // Manual Fabric mod with size-map icon object
            var fabricJar = Path.Combine(root, "manual-fabric.jar");
            using (var zip = System.IO.Compression.ZipFile.Open(fabricJar, System.IO.Compression.ZipArchiveMode.Create))
            {
                using (var sw = new StreamWriter(zip.CreateEntry("fabric.mod.json").Open()))
                    sw.Write("""{"id":"my_fabric","name":"Manual Fabric","icon":{"32":"assets/my_fabric/small.png","128":"assets/my_fabric/Large.png"}}""");
                using (var s = zip.CreateEntry("assets/my_fabric/large.png").Open())
                    s.Write(fakePng);
            }

            var fabricIcon = Wyden.Infrastructure.Mods.LocalArchiveIconExtractor.TryExtractIconToCache(fabricJar, cacheDir, out var fabricName);
            Assert.NotNull(fabricIcon);
            Assert.True(File.Exists(fabricIcon));
            Assert.Equal("Manual Fabric", fabricName);

            // Manual Forge mod with logoFile in mods.toml (without leading path)
            var forgeJar = Path.Combine(root, "manual-forge.jar");
            using (var zip = System.IO.Compression.ZipFile.Open(forgeJar, System.IO.Compression.ZipArchiveMode.Create))
            {
                using (var sw = new StreamWriter(zip.CreateEntry("META-INF/mods.toml").Open()))
                    sw.Write("[[mods]]\nmodId=\"coolmod\"\nlogoFile=\"cool_logo.png\"\n");
                using (var s = zip.CreateEntry("assets/coolmod/cool_logo.png").Open())
                    s.Write(fakePng);
            }

            var forgeIcon = Wyden.Infrastructure.Mods.LocalArchiveIconExtractor.TryExtractIconToCache(forgeJar, cacheDir);
            Assert.NotNull(forgeIcon);
            Assert.True(File.Exists(forgeIcon));

            // Manual Quilt mod with quilt.mod.json
            var quiltJar = Path.Combine(root, "manual-quilt.jar");
            using (var zip = System.IO.Compression.ZipFile.Open(quiltJar, System.IO.Compression.ZipArchiveMode.Create))
            {
                using (var sw = new StreamWriter(zip.CreateEntry("quilt.mod.json").Open()))
                    sw.Write("""{"quilt_loader":{"id":"my_quilt","metadata":{"name":"Manual Quilt","icon":"icon.png"}}}""");
                using (var s = zip.CreateEntry("icon.png").Open())
                    s.Write(fakePng);
            }

            var quiltIcon = Wyden.Infrastructure.Mods.LocalArchiveIconExtractor.TryExtractIconToCache(quiltJar, cacheDir, out var quiltName);
            Assert.NotNull(quiltIcon);
            Assert.Equal("Manual Quilt", quiltName);

            // Manual Resource Pack .zip with pack.png
            var packZip = Path.Combine(root, "custom-pack.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(packZip, System.IO.Compression.ZipArchiveMode.Create))
            {
                using (var s = zip.CreateEntry("pack.png").Open())
                    s.Write(fakePng);
            }

            var packIcon = Wyden.Infrastructure.Mods.LocalArchiveIconExtractor.TryExtractIconToCache(packZip, cacheDir);
            Assert.NotNull(packIcon);
            Assert.True(File.Exists(packIcon));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadManagerMultiPartRangeDownloadsLargeFileAndVerifiesSha256()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-dl-mp-{Guid.NewGuid():N}");
        try
        {
            var payload = new byte[9 * 1024 * 1024 + 137];
            new Random(42).NextBytes(payload);
            var expectedSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();

            var rangeRequests = 0;
            var handler = new RangeMockHttpMessageHandler(payload, () => Interlocked.Increment(ref rangeRequests));
            var http = new CustomHandlerHttpClientFactory(handler);
            var paths = new TempPathService(root);
            var settings = new JsonSettingsStore(paths);
            await settings.LoadAsync();

            var dest = Path.Combine(root, "zulu-21.zip");
            var dm = new Wyden.Infrastructure.Downloads.DownloadManager(http, settings, paths);
            await dm.DownloadFileAsync(new DownloadTaskItem
            {
                Title = "Large Java ZIP",
                Url = "https://cdn.example.test/zulu-21.zip",
                DestinationPath = dest,
                ExpectedSha256 = expectedSha256,
                TotalBytes = payload.Length
            });

            Assert.True(File.Exists(dest));
            Assert.True(rangeRequests >= 5, $"Expected probe + >=4 range segments, got {rangeRequests}");
            var downloaded = await File.ReadAllBytesAsync(dest);
            Assert.Equal(payload.Length, downloaded.Length);
            Assert.Equal(expectedSha256, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(downloaded)).ToLowerInvariant());
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    private sealed class RangeMockHttpMessageHandler(byte[] payload, Action onRangeRequest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range?.From is long from && range.To is long to)
            {
                onRangeRequest();
                var clampedEnd = Math.Min(to, payload.Length - 1);
                var len = (int)(clampedEnd - from + 1);
                var slice = new byte[len];
                Buffer.BlockCopy(payload, (int)from, slice, 0, len);
                var resp = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent)
                {
                    RequestMessage = request,
                    Content = new ByteArrayContent(slice)
                };
                resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, clampedEnd, payload.Length);
                resp.Content.Headers.ContentLength = len;
                return Task.FromResult(resp);
            }

            var full = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(payload)
            };
            full.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(full);
        }
    }

    private sealed class CustomHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactoryService
    {
        public HttpClient CreateClient(string? clientName = null) => new(handler, disposeHandler: false);
        public void ApplyProxySettings(ProxySettings settings) { }
        public Task<ProxyTestResult> TestConnectivityAsync(ProxySettings settings, CancellationToken ct = default) =>
            Task.FromResult(new ProxyTestResult(true, 1, "OK"));
    }

    [Fact]
    public void ParsesPaperFillV3ProjectVersionsAndLatestBuild()
    {
        const string projectJson = """
        {
          "project": { "id": "paper", "name": "Paper" },
          "versions": {
            "26.4": ["26.4.1", "26.4", "26.4-rc-1"],
            "1.21": ["1.21.4", "1.21.1"],
            "1.8": ["1.8.8"]
          }
        }
        """;

        var versions = LocalServerHostService.ParsePaperFillProjectVersions(projectJson);
        Assert.Equal(["26.4.1", "26.4", "1.21.4", "1.21.1", "1.8.8"], versions);

        const string buildsJson = """
        [
          {
            "id": 90,
            "channel": "ALPHA",
            "downloads": {
              "server:default": {
                "url": "https://fill-data.papermc.io/v1/objects/aaa/paper-26.4.1-90.jar",
                "checksums": { "sha256": "aaa" }
              }
            }
          },
          {
            "id": 85,
            "channel": "STABLE",
            "downloads": {
              "server:default": {
                "url": "https://fill-data.papermc.io/v1/objects/bbb/paper-26.4.1-85.jar",
                "checksums": { "sha256": "bbb" }
              }
            }
          }
        ]
        """;

        var chosen = LocalServerHostService.ParseLatestPaperFillBuild(buildsJson);
        Assert.NotNull(chosen);
        Assert.Equal(85, chosen!.Value.BuildNumber);
        Assert.Equal("bbb", chosen.Value.Sha256);
    }

    [Fact]
    public void LocalServerCoreCapabilitiesMatchEachCoreType()
    {
        var paper = LocalServerCoreType.Paper.GetCapabilities();
        Assert.True(paper.SupportsPlugins);
        Assert.False(paper.SupportsMods);
        Assert.True(paper.SupportsDatapacks);
        Assert.Null(paper.ModLoader);

        var purpur = LocalServerCoreType.Purpur.GetCapabilities();
        Assert.True(purpur.SupportsPlugins);
        Assert.False(purpur.SupportsMods);
        Assert.True(purpur.SupportsDatapacks);

        var fabric = LocalServerCoreType.Fabric.GetCapabilities();
        Assert.False(fabric.SupportsPlugins);
        Assert.True(fabric.SupportsMods);
        Assert.True(fabric.SupportsDatapacks);
        Assert.Equal(ModLoaderType.Fabric, fabric.ModLoader);

        var quilt = LocalServerCoreType.Quilt.GetCapabilities();
        Assert.False(quilt.SupportsPlugins);
        Assert.True(quilt.SupportsMods);
        Assert.True(quilt.SupportsDatapacks);
        Assert.Equal(ModLoaderType.Quilt, quilt.ModLoader);

        var forge = LocalServerCoreType.Forge.GetCapabilities();
        Assert.False(forge.SupportsPlugins);
        Assert.True(forge.SupportsMods);
        Assert.True(forge.SupportsDatapacks);
        Assert.Equal(ModLoaderType.Forge, forge.ModLoader);

        var neo = LocalServerCoreType.NeoForge.GetCapabilities();
        Assert.False(neo.SupportsPlugins);
        Assert.True(neo.SupportsMods);
        Assert.True(neo.SupportsDatapacks);
        Assert.Equal(ModLoaderType.NeoForge, neo.ModLoader);

        var vanilla = LocalServerCoreType.Vanilla.GetCapabilities();
        Assert.False(vanilla.SupportsPlugins);
        Assert.False(vanilla.SupportsMods);
        Assert.True(vanilla.SupportsDatapacks);
        Assert.Null(vanilla.ModLoader);

        var spigot = LocalServerCoreType.Spigot.GetCapabilities();
        Assert.True(spigot.SupportsPlugins);
        Assert.False(spigot.SupportsMods);
        Assert.True(spigot.SupportsDatapacks);
        Assert.Null(spigot.ModLoader);
        Assert.Contains("spigot", spigot.PluginLoaders!);
        Assert.DoesNotContain("paper", spigot.PluginLoaders!);

        var folia = LocalServerCoreType.Folia.GetCapabilities();
        Assert.True(folia.SupportsPlugins);
        Assert.False(folia.SupportsMods);
        Assert.True(folia.SupportsDatapacks);
        Assert.Equal(["folia"], folia.PluginLoaders);

        var mohist = LocalServerCoreType.Mohist.GetCapabilities();
        Assert.True(mohist.SupportsPlugins);
        Assert.True(mohist.SupportsMods);
        Assert.True(mohist.SupportsDatapacks);
        Assert.Equal(ModLoaderType.Forge, mohist.ModLoader);
        Assert.Contains("spigot", mohist.PluginLoaders!);

        var youer = LocalServerCoreType.Youer.GetCapabilities();
        Assert.True(youer.SupportsPlugins);
        Assert.True(youer.SupportsMods);
        Assert.True(youer.SupportsDatapacks);
        Assert.Equal(ModLoaderType.NeoForge, youer.ModLoader);
        Assert.Contains("paper", youer.PluginLoaders!);

        var banner = LocalServerCoreType.Banner.GetCapabilities();
        Assert.True(banner.SupportsPlugins);
        Assert.True(banner.SupportsMods);
        Assert.True(banner.SupportsDatapacks);
        Assert.Equal(ModLoaderType.Fabric, banner.ModLoader);
        Assert.Contains("spigot", banner.PluginLoaders!);

        var arcForge = LocalServerCoreType.ArclightForge.GetCapabilities();
        Assert.True(arcForge.SupportsPlugins);
        Assert.True(arcForge.SupportsMods);
        Assert.Equal(ModLoaderType.Forge, arcForge.ModLoader);

        var arcNeo = LocalServerCoreType.ArclightNeoForge.GetCapabilities();
        Assert.True(arcNeo.SupportsPlugins);
        Assert.True(arcNeo.SupportsMods);
        Assert.Equal(ModLoaderType.NeoForge, arcNeo.ModLoader);

        var arcFabric = LocalServerCoreType.ArclightFabric.GetCapabilities();
        Assert.True(arcFabric.SupportsPlugins);
        Assert.True(arcFabric.SupportsMods);
        Assert.Equal(ModLoaderType.Fabric, arcFabric.ModLoader);

        // Mohist 1.16.5 bytecode requires Java 11, whereas Spigot 1.16.5 runs on Java 8
        Assert.Equal(11, LocalServerHostService.ResolveRequiredJavaMajor("auto", "1.16.5", LocalServerCoreType.Mohist));
        Assert.Equal(8, LocalServerHostService.ResolveRequiredJavaMajor("auto", "1.16.5", LocalServerCoreType.Spigot));
        Assert.Equal(25, LocalServerHostService.ResolveRequiredJavaMajor("auto", "26.3", LocalServerCoreType.Youer));
        Assert.Equal(21, LocalServerHostService.ResolveRequiredJavaMajor("auto", "1.21.1", LocalServerCoreType.Banner));
    }

    [Fact]
    public void ParsesSpigotMohistAndArclightServerBuildsAccurately()
    {
        const string mcJarsSpigotJson = """
        {
          "success": true,
          "builds": {
            "1.21.4": { "latest": { "name": "#4400", "jarUrl": "https://files.mcjars.app/spigot/1.21.4/4400/server.jar", "hashes": { "sha256": "abc123" } } },
            "1.8.8": { "latest": { "buildNumber": 350, "jarUrl": "https://files.mcjars.app/spigot/1.8.8/350/server.jar" } }
          }
        }
        """;
        var spigot = LocalServerHostService.ParseSpigotMcJarsBuilds(mcJarsSpigotJson);
        Assert.Equal(2, spigot.Count);
        Assert.Equal("#4400", spigot["1.21.4"].BuildLabel);
        Assert.Equal("abc123", spigot["1.21.4"].Sha256);
        Assert.Equal("#350", spigot["1.8.8"].BuildLabel);

        const string getBukkitJson = """
        {
          "spigot": [
            { "version": "1.21.11", "downloadUrl": "/spigot/spigot-1.21.11.jar", "sha256": "deadbeef" }
          ]
        }
        """;
        var gb = LocalServerHostService.ParseSpigotGetBukkitBuilds(getBukkitJson);
        Assert.Single(gb);
        Assert.Equal("https://cdn.getbukkit.org/spigot/spigot-1.21.11.jar", gb["1.21.11"].DownloadUrl);
        Assert.Equal("deadbeef", gb["1.21.11"].Sha256);

        const string mohistBuildsJson = """
        [
          { "id": 995, "file_sha256": "oldhash" },
          { "id": 1003, "file_sha256": "newhash" }
        ]
        """;
        var mohist = LocalServerHostService.ParseMohistLatestBuild("mohist", "1.20.1", mohistBuildsJson);
        Assert.NotNull(mohist);
        Assert.Equal("#1003", mohist!.BuildLabel);
        Assert.Equal("https://api.mohistmc.com/project/mohist/1.20.1/builds/1003/download", mohist.DownloadUrl);
        Assert.Equal("newhash", mohist.Sha256);
        Assert.Null(LocalServerHostService.ParseMohistLatestBuild("mohist", "1.21.1", "[]"));

        const string arclightJson = """
        [
          {
            "draft": false,
            "prerelease": true,
            "assets": [
              { "name": "arclight-neoforge-1.21.1-1.0.2-SNAPSHOT.jar", "browser_download_url": "https://example.org/snap.jar" },
              { "name": "arclight-fabric-26.1.2-1.1.0-SNAPSHOT.jar", "browser_download_url": "https://example.org/fab26.jar" }
            ]
          },
          {
            "draft": false,
            "prerelease": false,
            "assets": [
              { "name": "arclight-neoforge-1.21.1-1.0.1-8ec9529.jar", "browser_download_url": "https://example.org/stable.jar" },
              { "name": "arclight-forge-1.20.1-1.0.6.jar", "browser_download_url": "https://example.org/forge20.jar" }
            ]
          }
        ]
        """;
        var arclight = LocalServerHostService.ParseArclightReleases(arclightJson);
        // Prefers stable release over snapshot when both exist for same MC version
        Assert.Equal("https://example.org/stable.jar", arclight["neoforge"]["1.21.1"].DownloadUrl);
        Assert.Equal("https://example.org/fab26.jar", arclight["fabric"]["26.1.2"].DownloadUrl);
        Assert.Equal("https://example.org/forge20.jar", arclight["forge"]["1.20.1"].DownloadUrl);
    }

    [Fact]
    public void DiscordRichPresenceAlwaysUsesEmbeddedWydenApplicationId()
    {
        var withCustom = new LauncherSettings { DiscordRpcApplicationId = "999999999999999999" };
        Assert.Equal(
            DiscordRichPresenceService.DefaultApplicationId,
            DiscordRichPresenceService.ResolveApplicationId(withCustom));

        var empty = new LauncherSettings { DiscordRpcApplicationId = null };
        Assert.Equal(
            DiscordRichPresenceService.DefaultApplicationId,
            DiscordRichPresenceService.ResolveApplicationId(empty));
    }

    [Fact]
    public async Task ServerCoreConflictAnalyzerDetectsAndFixesDowngradeAndMods()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-srv-conflict-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var http = new StubHttpClientFactoryService();
            var host = new LocalServerHostService(paths, http, null!, null!, null!);

            var cfg = new LocalHostedServerConfig
            {
                Id = "srv-test-1",
                Name = "TestServer",
                FolderName = "TestServer",
                Core = LocalServerCoreType.Fabric,
                MinecraftVersion = "26.4.1",
                JavaProfile = "25"
            };
            var dir = host.GetServerDirectory(cfg);
            Directory.CreateDirectory(Path.Combine(dir, "world"));
            await File.WriteAllTextAsync(Path.Combine(dir, "world", "level.dat"), "dummy");
            Directory.CreateDirectory(Path.Combine(dir, "mods"));
            await File.WriteAllTextAsync(Path.Combine(dir, "mods", "sodium-fabric.jar"), "jar");
            Directory.CreateDirectory(Path.Combine(dir, "cache"));
            await File.WriteAllTextAsync(Path.Combine(dir, "cache", "old.jar"), "old");

            var plan = await host.AnalyzeCoreSwitchAsync(cfg, LocalServerCoreType.Paper, "1.21.1");
            Assert.Contains(plan.Conflicts, c => c.ActionKind == ServerCoreFixActionKind.BackupAndResetWorld && c.Severity == ServerCoreConflictSeverity.Critical);
            Assert.Contains(plan.Conflicts, c => c.ActionKind == ServerCoreFixActionKind.CleanOldCoreRuntime && c.RecommendedByDefault);
            Assert.Contains(plan.Conflicts, c => c.ActionKind == ServerCoreFixActionKind.DisableIncompatibleMods && c.Severity == ServerCoreConflictSeverity.Critical);
            Assert.Contains(plan.Conflicts, c => c.ActionKind == ServerCoreFixActionKind.ResetJavaToAuto && c.RecommendedByDefault);

            await host.ApplyConflictFixesAsync(cfg, new ServerCoreSwitchOptions(
                BackupAndResetWorld: true,
                CleanOldCoreRuntime: true,
                DisableIncompatibleMods: true,
                ResetJavaToAuto: true));

            Assert.False(Directory.Exists(Path.Combine(dir, "world")));
            Assert.NotEmpty(await host.ListBackupsAsync(cfg));
            Assert.False(Directory.Exists(Path.Combine(dir, "cache")));
            Assert.False(File.Exists(Path.Combine(dir, "mods", "sodium-fabric.jar")));
            Assert.True(File.Exists(Path.Combine(dir, "mods", "sodium-fabric.jar.disabled")));
            Assert.Equal("auto", cfg.JavaProfile);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void SemanticVersionComparerHandlesFourPartVersions()
    {
        Assert.True(SemanticVersionComparer.Compare("26.1.0.45", "26.1.0.12") > 0);
        Assert.True(SemanticVersionComparer.Compare("1.21.4.2", "1.21.4.1") > 0);
        Assert.Equal(0, SemanticVersionComparer.Compare("1.21.4.0", "1.21.4"));
    }

    [Fact]
    public void ModUpgradeConflictResolverHandlesTomlCommentsSpacedPredicatesAndLatestLoader()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-toml-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var jarPath = Path.Combine(root, "sample-forge.jar");
            using (var zip = System.IO.Compression.ZipFile.Open(jarPath, System.IO.Compression.ZipArchiveMode.Create))
            {
                using var sw = new StreamWriter(zip.CreateEntry("META-INF/mods.toml").Open());
                sw.Write("""
                [[mods]] # header comment
                modId="samplemod"
                version="${file.jarVersion}"
                [[dependencies.samplemod]] # optional dep
                modId="minecraft"
                mandatory=true
                versionRange="[1.21,1.22)"
                """);
            }

            var parsed = ModUpgradeConflictResolver.TryReadModJarConstraints(jarPath, ModLoaderType.Forge);
            Assert.NotNull(parsed);
            Assert.Equal("samplemod", parsed!.ModId);
            Assert.Equal(string.Empty, parsed.Version);
            Assert.True(parsed.Depends.ContainsKey("minecraft"));

            Assert.True(ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate("1.21.1", [">= 1.21"]));
            Assert.True(ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate("1.21.1", ["1.20.4 || 1.21.1"]));
            Assert.False(ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate("1.20.1", ["1.20.4 || 1.21.1"]));

            var fabricMod = new ModUpgradeConflictResolver.FabricJarConstraints(
                "testmod",
                "1.0.0",
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["fabricloader"] = [">=0.16.0"],
                    ["minecraft"] = ["1.21.1"]
                },
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase));

            var violations = ModUpgradeConflictResolver.ValidateModSet([fabricMod], "1.21.1", ModLoaderType.Fabric, "latest");
            Assert.Empty(violations);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task LocalServerHostServiceUnescapesPropertiesAndRejectsLevelNameTraversal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-srv-props-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var http = new StubHttpClientFactoryService();
            var host = new LocalServerHostService(paths, http, null!, null!, null!);

            var cfg = new LocalHostedServerConfig
            {
                Id = "srv-props-1",
                Name = "PropsServer",
                FolderName = "PropsServer",
                Core = LocalServerCoreType.Paper,
                MinecraftVersion = "1.21.4"
            };
            var dir = host.GetServerDirectory(cfg);
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(
                Path.Combine(dir, "server.properties"),
                "motd=Hello\\: World\\=Test\nlevel-name=..\\..\\outside\n",
                Encoding.UTF8);

            var props = await host.ReadServerPropertiesAsync(cfg);
            Assert.Equal("Hello: World=Test", props["motd"]);

            // Even if ..\..\outside exists outside the server root, traversal level-name must fall back to "world"
            // and never back up files from outside the server directory.
            var outsideDir = Path.Combine(root, "outside");
            Directory.CreateDirectory(outsideDir);
            await File.WriteAllTextAsync(Path.Combine(outsideDir, "secret.txt"), "do-not-backup", Encoding.UTF8);

            var ex = await Assert.ThrowsAsync<DirectoryNotFoundException>(() => host.CreateWorldBackupAsync(cfg));
            Assert.Contains("world", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task SkinModServiceHandlesCommentsTrailingCommasAndNonStringLoadList()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-csl-json-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var cslDir = Path.Combine(root, "CustomSkinLoader");
            Directory.CreateDirectory(cslDir);
            var configPath = Path.Combine(cslDir, "CustomSkinLoader.json");
            await File.WriteAllTextAsync(configPath, """
            {
              // user comment
              "enable": true,
              "loadlist": [
                { "name": "LegacyObj", "type": "MojangAPI" },
                "Mojang",
              ],
            }
            """, Encoding.UTF8);

            SkinModService.UpdateCustomSkinLoaderConfigForElyBy(configPath);

            var updated = await File.ReadAllTextAsync(configPath, Encoding.UTF8);
            Assert.Contains("ElyByAPI", updated, StringComparison.Ordinal);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task InstanceSnapshotServiceRejectsTraversalAndPreservesSingleDbRow()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wyden-snap-sec-{Guid.NewGuid():N}");
        try
        {
            var paths = new TempPathService(root);
            var db = new SqliteLauncherDatabase(paths);
            await db.InitializeAsync();
            var instRepo = new SqliteInstanceRepository(db);
            var modRepo = new SqliteModRepository(db);
            var fileLink = new WindowsFileLinkService();
            var manifest = new InstanceManifestService(paths, modRepo);
            var pool = new AssetPoolService(paths, new StubHttpClientFactoryService());
            var svc = new Wyden.Infrastructure.Backup.InstanceSnapshotService(paths, modRepo, instRepo, manifest, pool, fileLink);

            var inst = new Instance
            {
                Id = "inst-snap-1",
                Name = "SnapTest",
                FolderName = "SnapTest",
                MinecraftVersion = "1.21.1",
                LoaderType = ModLoaderType.Fabric
            };
            await instRepo.UpsertInstanceAsync(inst);
            var modsDir = paths.GetInstanceModsDirectory(inst.EffectiveFolderKey);
            Directory.CreateDirectory(modsDir);
            var modPath = Path.Combine(modsDir, "alpha.jar");
            await File.WriteAllBytesAsync(modPath, [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            var existingRowId = Guid.NewGuid().ToString("N");
            await modRepo.UpsertAsync(new ModItem
            {
                Id = existingRowId,
                InstanceId = inst.Id,
                FileName = "alpha.jar",
                IsEnabled = true,
                DisplayName = "Alpha",
                ContentType = ModContentType.Mod
            });

            var snap = await svc.CreateSnapshotAsync(inst, "Clean");
            File.Move(modPath, modPath + ".disabled", overwrite: true);
            await modRepo.UpdateFileAndEnabledAsync(inst.Id, "alpha.jar", "alpha.jar.disabled", false);

            var restore = await svc.RestoreSnapshotAsync(inst, snap.Id);
            Assert.Equal(1, restore.RestoredModsCount);

            var rows = await modRepo.GetByInstanceAsync(inst.Id);
            Assert.Single(rows);
            Assert.Equal("alpha.jar", rows[0].FileName);
            Assert.Equal(existingRowId, rows[0].Id);

            // Tampered snapshot entry with path traversal must fail
            var badId = "bad_snap_01";
            var snapsDir = Path.Combine(paths.GetInstanceDirectory(inst.EffectiveFolderKey), ".wyden-snapshots");
            Directory.CreateDirectory(snapsDir);
            await File.WriteAllTextAsync(Path.Combine(snapsDir, $"{badId}.json"), """
            {
              "id": "bad_snap_01",
              "instanceId": "inst-snap-1",
              "name": "Bad",
              "minecraftVersion": "1.21.1",
              "loaderType": 1,
              "mods": [ { "fileName": "../outside.txt", "isEnabled": true, "sha512": "abc" } ]
            }
            """, Encoding.UTF8);

            await Assert.ThrowsAsync<InvalidDataException>(() => svc.RestoreSnapshotAsync(inst, badId));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }
}
