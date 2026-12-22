using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Minecraft;

/// <summary>
/// Клиент официального каталога версий Mojang (piston-meta.mojang.com) с дисковым кэшированием и проверкой SHA-1.
/// </summary>
public sealed class MojangVersionCatalog : IMinecraftVersionCatalog
{
    private const string ManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly IPathService _pathService;
    private readonly IDownloadManager _downloadManager;
    private readonly SemaphoreSlim _manifestLock = new(1, 1);

    private MinecraftVersionManifest? _cachedManifest;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

    public MojangVersionCatalog(
        IHttpClientFactoryService httpFactory,
        IPathService pathService,
        IDownloadManager downloadManager)
    {
        _httpFactory = httpFactory;
        _pathService = pathService;
        _downloadManager = downloadManager;
    }

    public async Task<MinecraftVersionManifest> GetManifestAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && _cachedManifest is not null && DateTimeOffset.UtcNow - _cachedAt < CacheTtl)
            return _cachedManifest;

        await _manifestLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _cachedManifest is not null && DateTimeOffset.UtcNow - _cachedAt < CacheTtl)
                return _cachedManifest;

            var cacheFile = Path.Combine(_pathService.CacheDirectory, "version_manifest_v2.json");
            Directory.CreateDirectory(_pathService.CacheDirectory);

            if (!forceRefresh && File.Exists(cacheFile))
            {
                var age = DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(cacheFile);
                if (age < CacheTtl)
                {
                    try
                    {
                        var diskJson = await File.ReadAllTextAsync(cacheFile, ct).ConfigureAwait(false);
                        _cachedManifest = ParseManifest(diskJson);
                        _cachedAt = DateTimeOffset.UtcNow;
                        return _cachedManifest;
                    }
                    catch
                    {
                        // Corrupted cache; refresh from network
                    }
                }
            }

            try
            {
                var client = _httpFactory.CreateClient("mojang");
                var json = await client.GetStringAsync(ManifestUrl, ct).ConfigureAwait(false);
                var parsed = ParseManifest(json);
                await File.WriteAllTextAsync(cacheFile, json, ct).ConfigureAwait(false);
                _cachedManifest = parsed;
                _cachedAt = DateTimeOffset.UtcNow;
                return parsed;
            }
            catch when (File.Exists(cacheFile))
            {
                // Graceful offline fallback to cached manifest
                var diskJson = await File.ReadAllTextAsync(cacheFile, ct).ConfigureAwait(false);
                _cachedManifest = ParseManifest(diskJson);
                _cachedAt = DateTimeOffset.UtcNow;
                return _cachedManifest;
            }
        }
        finally
        {
            _manifestLock.Release();
        }
    }

    public async Task<string> EnsureVersionJsonAsync(string versionId, CancellationToken ct = default)
    {
        var versionDir = Path.Combine(_pathService.VersionsDirectory, versionId);
        var jsonPath = Path.Combine(versionDir, $"{versionId}.json");

        // Fast-path: immutable Mojang version metadata already cached locally — avoid network manifest check on launch
        if (File.Exists(jsonPath))
        {
            try
            {
                var info = new FileInfo(jsonPath);
                if (info.Length >= 512)
                {
                    await using var fs = File.OpenRead(jsonPath);
                    using var doc = await JsonDocument.ParseAsync(fs, cancellationToken: ct).ConfigureAwait(false);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("id", out _))
                    {
                        return jsonPath;
                    }
                }
            }
            catch
            {
                // Corrupted local JSON — fall through and re-download cleanly from Mojang
            }
        }

        var manifest = await GetManifestAsync(forceRefresh: false, ct).ConfigureAwait(false);
        var summary = manifest.Versions.FirstOrDefault(v => string.Equals(v.Id, versionId, StringComparison.OrdinalIgnoreCase));

        if (summary is null)
        {
            // Force refresh manifest once in case a brand-new Minecraft version just released
            manifest = await GetManifestAsync(forceRefresh: true, ct).ConfigureAwait(false);
            summary = manifest.Versions.FirstOrDefault(v => string.Equals(v.Id, versionId, StringComparison.OrdinalIgnoreCase));
        }

        if (summary is null)
        {
            if (File.Exists(jsonPath))
                return jsonPath;

            throw new InvalidOperationException($"Версия Minecraft «{versionId}» не найдена в манифесте Mojang.");
        }

        var task = new DownloadTaskItem
        {
            Title = $"Метаданные Minecraft {summary.Id}",
            Url = summary.Url,
            DestinationPath = jsonPath,
            ExpectedSha1 = summary.Sha1
        };

        await _downloadManager.DownloadFileAsync(task, null, ct).ConfigureAwait(false);
        return jsonPath;
    }

    private static MinecraftVersionManifest ParseManifest(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var latestRelease = root.GetProperty("latest").GetProperty("release").GetString() ?? "1.21.4";
        var latestSnapshot = root.GetProperty("latest").GetProperty("snapshot").GetString() ?? latestRelease;

        var list = new List<MinecraftVersionSummary>();
        foreach (var item in root.GetProperty("versions").EnumerateArray())
        {
            var id = item.GetProperty("id").GetString();
            var type = item.GetProperty("type").GetString() ?? "release";
            var url = item.GetProperty("url").GetString();
            var sha1 = item.TryGetProperty("sha1", out var shaProp) ? shaProp.GetString() ?? string.Empty : string.Empty;
            var releaseTime = item.TryGetProperty("releaseTime", out var rtProp) && rtProp.TryGetDateTimeOffset(out var dt)
                ? dt
                : DateTimeOffset.MinValue;

            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(url))
                list.Add(new MinecraftVersionSummary(id, type, url, releaseTime, sha1));
        }

        return new MinecraftVersionManifest(latestRelease, latestSnapshot, list);
    }
}
