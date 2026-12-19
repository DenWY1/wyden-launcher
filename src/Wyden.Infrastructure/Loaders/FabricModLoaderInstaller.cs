using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Loaders;

public sealed class FabricModLoaderInstaller : IModLoaderInstaller
{
    private const string MetaBaseUrl = "https://meta.fabricmc.net/v2/versions/loader";
    private const string GameVersionsUrl = "https://meta.fabricmc.net/v2/versions/game";

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly IPathService _pathService;

    private readonly ConcurrentDictionary<string, (DateTimeOffset FetchedAt, IReadOnlyList<ModLoaderVersionInfo> Versions)> _cache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _supportedLock = new(1, 1);
    private DateTimeOffset _supportedFetchedAt = DateTimeOffset.MinValue;
    private HashSet<string>? _supportedGameVersions;

    public FabricModLoaderInstaller(IHttpClientFactoryService httpFactory, IPathService pathService)
    {
        _httpFactory = httpFactory;
        _pathService = pathService;
    }

    public ModLoaderType LoaderType => ModLoaderType.Fabric;

    public async Task<IReadOnlySet<string>?> GetSupportedMinecraftVersionsAsync(CancellationToken ct = default)
    {
        if (_supportedGameVersions is not null && DateTimeOffset.UtcNow - _supportedFetchedAt < TimeSpan.FromMinutes(15))
            return _supportedGameVersions;

        await _supportedLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_supportedGameVersions is not null && DateTimeOffset.UtcNow - _supportedFetchedAt < TimeSpan.FromMinutes(15))
                return _supportedGameVersions;

            using var client = _httpFactory.CreateClient("Wyden-FabricMeta");
            client.Timeout = TimeSpan.FromSeconds(15);

            using var response = await client.GetAsync(GameVersionsUrl, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return _supportedGameVersions;

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("version", out var vp))
                    {
                        var v = vp.GetString();
                        if (!string.IsNullOrWhiteSpace(v))
                            set.Add(v);
                    }
                }
            }

            if (set.Count > 0)
            {
                _supportedGameVersions = set;
                _supportedFetchedAt = DateTimeOffset.UtcNow;
            }

            return _supportedGameVersions;
        }
        catch
        {
            return _supportedGameVersions;
        }
        finally
        {
            _supportedLock.Release();
        }
    }

    public async Task<IReadOnlyList<ModLoaderVersionInfo>> GetAvailableVersionsAsync(string minecraftVersion, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(minecraftVersion))
            return [];

        if (_cache.TryGetValue(minecraftVersion, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < TimeSpan.FromMinutes(15))
        {
            return cached.Versions;
        }

        using var client = _httpFactory.CreateClient("Wyden-FabricMeta");
        client.Timeout = TimeSpan.FromSeconds(15);

        var url = $"{MetaBaseUrl}/{Uri.EscapeDataString(minecraftVersion)}";
        using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return [];

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var list = new List<ModLoaderVersionInfo>();

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            var markedLatest = false;
            var markedStable = false;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("loader", out var loaderEl)) continue;
                var version = loaderEl.TryGetProperty("version", out var vp) ? vp.GetString() : null;
                if (string.IsNullOrWhiteSpace(version)) continue;

                var isStable = loaderEl.TryGetProperty("stable", out var sp) && sp.ValueKind == JsonValueKind.True;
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

                list.Add(new ModLoaderVersionInfo(version, isStable, minecraftVersion, badge));
            }
        }

        _cache[minecraftVersion] = (DateTimeOffset.UtcNow, list);
        return list;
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
        progress?.Report(new ModLoaderInstallProgress("Подбор версии Fabric...", 10, mcVersion));

        var resolvedVersion = await ResolveLoaderVersionAsync(mcVersion, requestedLoaderVersion, ct).ConfigureAwait(false);
        var profileId = $"fabric-loader-{resolvedVersion}-{mcVersion}";
        var versionDir = Path.Combine(_pathService.VersionsDirectory, profileId);
        var versionJsonPath = Path.Combine(versionDir, $"{profileId}.json");

        if (File.Exists(versionJsonPath))
        {
            logCallback?.Invoke($"Профиль Fabric {profileId} найден в локальном кэше.");
            progress?.Report(new ModLoaderInstallProgress("Профиль Fabric готов", 100, resolvedVersion));
            return new ModLoaderInstallResult(profileId, versionJsonPath, resolvedVersion);
        }

        progress?.Report(new ModLoaderInstallProgress("Загрузка профиля Fabric...", 45, resolvedVersion));
        logCallback?.Invoke($"Загрузка метаданных Fabric Loader {resolvedVersion} для Minecraft {mcVersion}...");

        using var client = _httpFactory.CreateClient("Wyden-FabricMeta");
        client.Timeout = TimeSpan.FromSeconds(25);

        var profileUrl = $"{MetaBaseUrl}/{Uri.EscapeDataString(mcVersion)}/{Uri.EscapeDataString(resolvedVersion)}/profile/json";
        using var response = await client.GetAsync(profileUrl, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Fabric Loader {resolvedVersion} недоступен для Minecraft {mcVersion} (HTTP {(int)response.StatusCode}).");
        }

        var profileJson = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        // Extract actual profile id from JSON in case Fabric formatted it differently
        using (var doc = JsonDocument.Parse(profileJson))
        {
            if (doc.RootElement.TryGetProperty("id", out var idProp) && !string.IsNullOrWhiteSpace(idProp.GetString()))
                profileId = idProp.GetString()!;
        }

        versionDir = Path.Combine(_pathService.VersionsDirectory, profileId);
        Directory.CreateDirectory(versionDir);
        versionJsonPath = Path.Combine(versionDir, $"{profileId}.json");
        await File.WriteAllTextAsync(versionJsonPath, profileJson, Encoding.UTF8, ct).ConfigureAwait(false);

        logCallback?.Invoke($"Профиль {profileId} сохранён.");
        progress?.Report(new ModLoaderInstallProgress("Профиль Fabric готов", 100, resolvedVersion));
        return new ModLoaderInstallResult(profileId, versionJsonPath, resolvedVersion);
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
            throw new InvalidOperationException($"Для Minecraft {mcVersion} нет доступных сборок Fabric Loader.");

        if (string.Equals(requested, "stable", StringComparison.OrdinalIgnoreCase))
            return (versions.FirstOrDefault(v => v.IsStable) ?? versions[0]).Version;

        return versions[0].Version;
    }
}
