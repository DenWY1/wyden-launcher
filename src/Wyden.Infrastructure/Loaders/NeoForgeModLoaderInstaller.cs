using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Loaders;

public sealed class NeoForgeModLoaderInstaller : IModLoaderInstaller
{
    private const string NeoForgeMavenBase = "https://maven.neoforged.net/releases/";
    private const string NeoForgeVersionsApi = "https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/neoforge";
    private const string Legacy1201VersionsApi = "https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/forge";

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly IPathService _pathService;
    private readonly IDownloadManager _downloadManager;
    private readonly ForgeInstallerProcessor _processor;

    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private List<string> _modernVersions = [];
    private List<string> _legacy1201Versions = [];

    public NeoForgeModLoaderInstaller(
        IHttpClientFactoryService httpFactory,
        IPathService pathService,
        IDownloadManager downloadManager,
        ForgeInstallerProcessor processor)
    {
        _httpFactory = httpFactory;
        _pathService = pathService;
        _downloadManager = downloadManager;
        _processor = processor;
    }

    public ModLoaderType LoaderType => ModLoaderType.NeoForge;

    public async Task<IReadOnlySet<string>?> GetSupportedMinecraftVersionsAsync(CancellationToken ct = default)
    {
        try
        {
            await EnsureVersionsCachedAsync(ct).ConfigureAwait(false);
            if (_modernVersions.Count == 0 && _legacy1201Versions.Count == 0)
                return null;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_legacy1201Versions.Any(v => v.StartsWith("1.20.1-", StringComparison.OrdinalIgnoreCase)))
                set.Add("1.20.1");

            foreach (var v in _modernVersions)
            {
                var core = v.Split('-', ' ')[0];
                var parts = core.Split('.');
                if (parts.Length < 3 || !int.TryParse(parts[0], out var a) || !int.TryParse(parts[1], out var b))
                    continue;

                if (a is >= 20 and <= 25)
                {
                    // NeoForge 20.2.x -> 1.20.2, 21.0.x -> 1.21, 21.4.x -> 1.21.4
                    set.Add(b == 0 ? $"1.{a}" : $"1.{a}.{b}");
                }
                else if (a >= 26 && int.TryParse(parts[2], out var c))
                {
                    // Mojang 2026+ year-based versions: 26.1.0.x -> 26.1, 26.1.2.x -> 26.1.2
                    set.Add(c == 0 ? $"{a}.{b}" : $"{a}.{b}.{c}");
                }
            }

            return set.Count > 0 ? set : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<ModLoaderVersionInfo>> GetAvailableVersionsAsync(string minecraftVersion, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(minecraftVersion))
            return [];

        await EnsureVersionsCachedAsync(ct).ConfigureAwait(false);

        if (string.Equals(minecraftVersion, "1.20.1", StringComparison.OrdinalIgnoreCase))
        {
            var legacyMatches = _legacy1201Versions
                .Where(v => v.StartsWith("1.20.1-", StringComparison.OrdinalIgnoreCase))
                .Reverse()
                .Select((v, idx) =>
                {
                    var shortVer = v["1.20.1-".Length..];
                    var stable = !shortVer.Contains("beta", StringComparison.OrdinalIgnoreCase) &&
                                 !shortVer.Contains("alpha", StringComparison.OrdinalIgnoreCase);
                    return new ModLoaderVersionInfo(shortVer, stable, "1.20.1", idx == 0 ? "Latest" : null);
                })
                .ToList();
            return legacyMatches;
        }

        var prefix = ComputeNeoForgePrefix(minecraftVersion);
        if (string.IsNullOrWhiteSpace(prefix))
            return [];

        var matches = _modernVersions
            .Where(v => v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Reverse()
            .ToList();

        var result = new List<ModLoaderVersionInfo>(matches.Count);
        var markedLatest = false;
        var markedStable = false;

        foreach (var v in matches)
        {
            var isStable = !v.Contains("-beta", StringComparison.OrdinalIgnoreCase) &&
                           !v.Contains("-alpha", StringComparison.OrdinalIgnoreCase) &&
                           !v.Contains("-rc", StringComparison.OrdinalIgnoreCase);

            string? badge = null;
            if (!markedLatest)
            {
                badge = isStable ? "Stable" : "Latest";
                markedLatest = true;
                if (isStable) markedStable = true;
            }
            else if (isStable && !markedStable)
            {
                badge = "Stable";
                markedStable = true;
            }

            result.Add(new ModLoaderVersionInfo(v, isStable, minecraftVersion, badge));
        }

        return result;
    }

    public async Task<ModLoaderInstallResult> InstallAsync(
        Instance instance,
        string? requestedLoaderVersion,
        string minecraftClientJarPath,
        string javaExecutablePath,
        IProgress<ModLoaderInstallProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken ct = default)
    {
        var mcVersion = instance.MinecraftVersion;
        progress?.Report(new ModLoaderInstallProgress("Подбор версии NeoForge...", 5, mcVersion));

        var resolvedVersion = await ResolveLoaderVersionAsync(mcVersion, requestedLoaderVersion, ct).ConfigureAwait(false);
        var isLegacy1201 = string.Equals(mcVersion, "1.20.1", StringComparison.OrdinalIgnoreCase);

        var expectedProfileId = isLegacy1201
            ? $"1.20.1-forge-{resolvedVersion}"
            : $"neoforge-{resolvedVersion}";

        if (_processor.IsProfileAlreadyInstalled(expectedProfileId, out var existingJsonPath))
        {
            logCallback?.Invoke($"Профиль NeoForge {expectedProfileId} уже установлен.");
            progress?.Report(new ModLoaderInstallProgress("NeoForge готов", 100, resolvedVersion));
            return new ModLoaderInstallResult(expectedProfileId, existingJsonPath, resolvedVersion);
        }

        var installerUrl = isLegacy1201
            ? $"{NeoForgeMavenBase}net/neoforged/forge/1.20.1-{resolvedVersion}/forge-1.20.1-{resolvedVersion}-installer.jar"
            : $"{NeoForgeMavenBase}net/neoforged/neoforge/{resolvedVersion}/neoforge-{resolvedVersion}-installer.jar";

        var installersDir = Path.Combine(_pathService.CacheDirectory, "installers");
        Directory.CreateDirectory(installersDir);
        var installerJarPath = Path.Combine(installersDir, $"neoforge-{resolvedVersion}-installer.jar");

        logCallback?.Invoke($"Загрузка установщика NeoForge {resolvedVersion}...");
        await _downloadManager.DownloadFileAsync(new DownloadTaskItem
        {
            Title = $"NeoForge {resolvedVersion} Installer",
            Url = installerUrl,
            DestinationPath = installerJarPath
        }, new Progress<double>(p =>
            progress?.Report(new ModLoaderInstallProgress("Загрузка установщика NeoForge...", 5 + p * 0.15, $"{p:0}%"))),
            ct).ConfigureAwait(false);

        return await _processor.ExecuteInstallerAsync(
            installerJarPath,
            resolvedVersion,
            minecraftClientJarPath,
            javaExecutablePath,
            NeoForgeMavenBase,
            new Progress<ModLoaderInstallProgress>(ip =>
                progress?.Report(new ModLoaderInstallProgress(ip.Stage, 20 + ip.Percent * 0.80, ip.Detail))),
            logCallback,
            ct).ConfigureAwait(false);
    }

    private async Task<string> ResolveLoaderVersionAsync(string mcVersion, string? requested, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(requested) &&
            !string.Equals(requested, "latest", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(requested, "stable", StringComparison.OrdinalIgnoreCase))
        {
            return requested.Trim();
        }

        var versions = await GetAvailableVersionsAsync(mcVersion, ct).ConfigureAwait(false);
        if (versions.Count == 0)
            throw new InvalidOperationException($"Для Minecraft {mcVersion} нет доступных сборок NeoForge.");

        if (string.Equals(requested, "stable", StringComparison.OrdinalIgnoreCase))
            return (versions.FirstOrDefault(v => v.IsStable) ?? versions[0]).Version;

        return versions[0].Version;
    }

    private async Task EnsureVersionsCachedAsync(CancellationToken ct)
    {
        if (_modernVersions.Count > 0 && DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromMinutes(15))
            return;

        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_modernVersions.Count > 0 && DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromMinutes(15))
                return;

            using var client = _httpFactory.CreateClient("Wyden-NeoForgeMaven");
            client.Timeout = TimeSpan.FromSeconds(15);

            var modernTask = FetchVersionArrayAsync(client, NeoForgeVersionsApi, ct);
            var legacyTask = FetchVersionArrayAsync(client, Legacy1201VersionsApi, ct);
            await Task.WhenAll(modernTask, legacyTask).ConfigureAwait(false);

            _modernVersions = await modernTask.ConfigureAwait(false);
            _legacy1201Versions = await legacyTask.ConfigureAwait(false);
            _cachedAt = DateTimeOffset.UtcNow;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private static async Task<List<string>> FetchVersionArrayAsync(HttpClient client, string url, CancellationToken ct)
    {
        try
        {
            using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return [];
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("versions", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return [];

            var list = new List<string>();
            foreach (var item in arr.EnumerateArray())
            {
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    list.Add(s);
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Преобразует версию Minecraft в префикс версий NeoForge:
    /// - 1.21 -> "21.0.", 1.21.4 -> "21.4.", 1.20.4 -> "20.4."
    /// - 26.4 -> "26.4.0.", 26.1.2 -> "26.1.2." (схема версионирования Mojang 2026+)
    /// </summary>
    private static string? ComputeNeoForgePrefix(string mcVersion)
    {
        // Only standard numeric release versions (e.g. 1.21.4, 1.21, 26.4, 26.1.2)
        var core = mcVersion.Split('-', ' ')[0];
        var parts = core.Split('.');
        if (parts.Length < 2 || !int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor))
            return null;

        var patch = parts.Length >= 3 && int.TryParse(parts[2], out var p) ? p : 0;

        if (major == 1)
        {
            if (minor < 20 || (minor == 20 && patch < 2))
                return null;
            return $"{minor}.{patch}.";
        }

        if (major >= 26)
            return $"{major}.{minor}.{patch}.";

        return null;
    }
}
