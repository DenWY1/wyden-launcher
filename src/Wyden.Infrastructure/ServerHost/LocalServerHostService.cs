using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Helpers;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Storage;

namespace Wyden.Infrastructure.ServerHost;

public sealed class LocalServerHostService : ILocalServerHostService, IDisposable
{
    private const string ServerMetaFileName = ".wyden-server.json";
    private const string ServerPidFileName = ".wyden-server.pid";
    private const string BackupsFolderName = "wyden-backups";

    public sealed record ResolvedServerCoreBuild(string BuildLabel, string DownloadUrl, string? Sha256 = null);

    private static readonly Regex ArclightAssetRegex = new(
        @"^arclight-(forge|neoforge|fabric)-([0-9]+\.[0-9]+(?:\.[0-9]+)?)-(.+)\.jar$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private sealed class RunningServerHandle
    {
        public required LocalHostedServerConfig Config { get; init; }
        public required Process Process { get; init; }
        public bool UserRequestedStop { get; set; }
        public bool IsReady { get; set; }
        public TimeSpan LastCpuTime { get; set; }
        public DateTime LastCpuSampleUtc { get; set; } = DateTime.UtcNow;
        public double LastCpuPercent { get; set; }
        public long CachedDiskBytes { get; set; }
        public DateTime LastDiskScanUtc { get; set; }
    }

    private readonly IPathService _pathService;
    private readonly IHttpClientFactoryService _httpFactory;
    private readonly IMinecraftVersionCatalog _versionCatalog;
    private readonly IModLoaderService _modLoaderService;
    private readonly IJavaManager _javaManager;
    private readonly IDownloadManager? _downloadManager;

    private readonly ConcurrentDictionary<string, RunningServerHandle> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, LocalHostedServerConfig> _configs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _crashHistoryByServerId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<LocalServerCoreType, (DateTimeOffset FetchedAt, IReadOnlyList<string> Versions)> _coreVersionsCache = new();
    private readonly ConcurrentDictionary<string, (DateTimeOffset FetchedAt, Dictionary<string, ResolvedServerCoreBuild> Builds)> _resolvedBuildsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (long Bytes, DateTime LastScanUtc)> _diskSizeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _diskScanInProgress = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _autoRestartCts = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _serviceCts = new();
    private volatile bool _disposed;

    public LocalServerHostService(
        IPathService pathService,
        IHttpClientFactoryService httpFactory,
        IMinecraftVersionCatalog versionCatalog,
        IModLoaderService modLoaderService,
        IJavaManager javaManager,
        IDownloadManager? downloadManager = null)
    {
        _pathService = pathService;
        _httpFactory = httpFactory;
        _versionCatalog = versionCatalog;
        _modLoaderService = modLoaderService;
        _javaManager = javaManager;
        _downloadManager = downloadManager;
    }

    public event EventHandler<LocalServerLogEventArgs>? LogReceived;
    public event EventHandler<LocalServerStateChangedEventArgs>? StateChanged;

    private string ServersRootDir => Path.Combine(_pathService.RootDirectory, "servers");

    public string GetServerDirectory(LocalHostedServerConfig config)
    {
        var raw = string.IsNullOrWhiteSpace(config.FolderName) ? config.Id : config.FolderName;
        return ZipSlipGuard.GetSafeExtractPath(ServersRootDir, raw);
    }

    private static string ResolveSafeWorldFolderName(string? rawLevelName)
    {
        var candidate = (rawLevelName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(candidate) ||
            candidate is "." or ".." ||
            candidate.Contains('/') ||
            candidate.Contains('\\') ||
            candidate.Contains("..", StringComparison.Ordinal) ||
            Path.IsPathRooted(candidate))
        {
            return "world";
        }
        return candidate;
    }

    private void CancelPendingAutoRestart(string serverId)
    {
        if (_autoRestartCts.TryRemove(serverId, out var cts))
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
        }
    }

    public async Task<IReadOnlyList<LocalHostedServerConfig>> ListServersAsync(CancellationToken ct = default)
    {
        return await Task.Run<IReadOnlyList<LocalHostedServerConfig>>(() =>
        {
            if (!Directory.Exists(ServersRootDir))
                return [];

            var list = new List<LocalHostedServerConfig>();
            foreach (var dir in Directory.EnumerateDirectories(ServersRootDir))
            {
                ct.ThrowIfCancellationRequested();
                var metaPath = Path.Combine(dir, ServerMetaFileName);
                if (!File.Exists(metaPath))
                    continue;

                try
                {
                    var cfg = JsonSerializer.Deserialize<LocalHostedServerConfig>(File.ReadAllText(metaPath, Encoding.UTF8), JsonOptions);
                    if (cfg is not null && !string.IsNullOrWhiteSpace(cfg.Id))
                    {
                        if (string.IsNullOrWhiteSpace(cfg.FolderName))
                            cfg.FolderName = Path.GetFileName(dir);
                        _configs[cfg.Id] = cfg;
                        list.Add(cfg);
                    }
                }
                catch
                {
                    // Skip unreadable metadata
                }
            }

            return list.OrderByDescending(s => s.LastStartedAt ?? s.CreatedAt).ToList();
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> GetSupportedVersionsForCoreAsync(LocalServerCoreType core, CancellationToken ct = default)
    {
        if (_coreVersionsCache.TryGetValue(core, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < TimeSpan.FromMinutes(15) &&
            cached.Versions.Count > 0)
        {
            return cached.Versions;
        }

        var manifest = await _versionCatalog.GetManifestAsync(forceRefresh: false, ct).ConfigureAwait(false);
        var mojangReleases = manifest.Versions
            .Where(v => string.Equals(v.Type, "release", StringComparison.OrdinalIgnoreCase))
            .Select(v => v.Id)
            .ToList();

        IReadOnlyList<string> resolved;
        switch (core)
        {
            case LocalServerCoreType.Vanilla:
                // Official Mojang downloads.server exists starting from release 1.2.5
                resolved = mojangReleases
                    .Where(v => SemanticVersionComparer.Compare(v, "1.2.5") >= 0)
                    .ToList();
                break;

            case LocalServerCoreType.Paper:
                resolved = await FetchPaperFillProjectVersionsAsync("paper", mojangReleases, ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.Folia:
                resolved = await FetchPaperFillProjectVersionsAsync("folia", mojangReleases, ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.Purpur:
                resolved = await FetchPurpurSupportedVersionsAsync(mojangReleases, ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.Spigot:
                resolved = await FetchSpigotSupportedVersionsAsync(ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.Mohist:
                resolved = await FetchMohistFamilySupportedVersionsAsync("mohist", ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.Youer:
                resolved = await FetchMohistFamilySupportedVersionsAsync("youer", ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.Banner:
                resolved = await FetchMohistFamilySupportedVersionsAsync("banner", ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.ArclightForge:
                resolved = await FetchArclightSupportedVersionsAsync("forge", ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.ArclightNeoForge:
                resolved = await FetchArclightSupportedVersionsAsync("neoforge", ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.ArclightFabric:
                resolved = await FetchArclightSupportedVersionsAsync("fabric", ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.Fabric:
                resolved = await FilterReleasesByModLoaderAsync(ModLoaderType.Fabric, mojangReleases, ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.Quilt:
                resolved = await FilterReleasesByModLoaderAsync(ModLoaderType.Quilt, mojangReleases, ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.NeoForge:
                resolved = await FilterReleasesByModLoaderAsync(ModLoaderType.NeoForge, mojangReleases, ct).ConfigureAwait(false);
                break;

            case LocalServerCoreType.Forge:
                resolved = await FilterReleasesByModLoaderAsync(ModLoaderType.Forge, mojangReleases, ct).ConfigureAwait(false);
                break;

            default:
                resolved = mojangReleases;
                break;
        }

        if (resolved.Count > 0)
            _coreVersionsCache[core] = (DateTimeOffset.UtcNow, resolved);

        return resolved;
    }

    private async Task<IReadOnlyList<string>> FetchPaperFillProjectVersionsAsync(string projectSlug, IReadOnlyList<string> mojangReleases, CancellationToken ct)
    {
        try
        {
            using var client = _httpFactory.CreateClient("WyDen-ServerHost");
            client.Timeout = TimeSpan.FromSeconds(15);
            using var resp = await client.GetAsync($"https://fill.papermc.io/v3/projects/{Uri.EscapeDataString(projectSlug)}", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return [];

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = ParsePaperFillProjectVersions(json);
            if (parsed.Count == 0)
                return [];

            // Preserve Mojang newest-first release ordering for known releases, appending any extra releases sorted by SemVer
            var set = new HashSet<string>(parsed, StringComparer.OrdinalIgnoreCase);
            var ordered = mojangReleases.Where(set.Contains).ToList();
            var orderedSet = new HashSet<string>(ordered, StringComparer.OrdinalIgnoreCase);
            foreach (var v in parsed)
            {
                if (orderedSet.Add(v))
                    ordered.Add(v);
            }
            return ordered;
        }
        catch
        {
            return [];
        }
    }

    private async Task<Dictionary<string, ResolvedServerCoreBuild>> FetchSpigotBuildsMapAsync(CancellationToken ct)
    {
        if (_resolvedBuildsCache.TryGetValue("spigot", out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < TimeSpan.FromMinutes(15) &&
            cached.Builds.Count > 0)
        {
            return cached.Builds;
        }

        var builds = new Dictionary<string, ResolvedServerCoreBuild>(StringComparer.OrdinalIgnoreCase);
        using var client = _httpFactory.CreateClient("WyDen-ServerHost");
        client.Timeout = TimeSpan.FromSeconds(15);

        // Primary: MCJars v2 API (covers 70+ Spigot versions from 1.8 up to latest 26.x)
        try
        {
            using var resp = await client.GetAsync("https://mcjars.app/api/v2/builds/SPIGOT", ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                builds = ParseSpigotMcJarsBuilds(json);
            }
        }
        catch { /* fall through to GetBukkit */ }

        // Fallback: GetBukkit API (includes verified SHA-256 checksums)
        if (builds.Count == 0)
            builds = await FetchSpigotGetBukkitMapAsync(ct).ConfigureAwait(false);

        if (builds.Count > 0)
            _resolvedBuildsCache["spigot"] = (DateTimeOffset.UtcNow, builds);

        return builds;
    }

    private async Task<Dictionary<string, ResolvedServerCoreBuild>> FetchSpigotGetBukkitMapAsync(CancellationToken ct)
    {
        if (_resolvedBuildsCache.TryGetValue("spigot:getbukkit", out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < TimeSpan.FromMinutes(15) &&
            cached.Builds.Count > 0)
        {
            return cached.Builds;
        }

        try
        {
            using var client = _httpFactory.CreateClient("WyDen-ServerHost");
            client.Timeout = TimeSpan.FromSeconds(15);
            using var resp = await client.GetAsync("https://getbukkit.org/api/jars", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return [];

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = ParseSpigotGetBukkitBuilds(json);
            if (parsed.Count > 0)
                _resolvedBuildsCache["spigot:getbukkit"] = (DateTimeOffset.UtcNow, parsed);
            return parsed;
        }
        catch
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<string>> FetchSpigotSupportedVersionsAsync(CancellationToken ct)
    {
        var map = await FetchSpigotBuildsMapAsync(ct).ConfigureAwait(false);
        var list = map.Keys.ToList();
        list.Sort((a, b) => SemanticVersionComparer.Compare(b, a));
        return list;
    }

    public static Dictionary<string, ResolvedServerCoreBuild> ParseSpigotMcJarsBuilds(string json)
    {
        var map = new Dictionary<string, ResolvedServerCoreBuild>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("builds", out var buildsEl) || buildsEl.ValueKind != JsonValueKind.Object)
                return map;

            foreach (var prop in buildsEl.EnumerateObject())
            {
                var ver = prop.Name.Trim();
                if (string.IsNullOrWhiteSpace(ver) || prop.Value.ValueKind != JsonValueKind.Object)
                    continue;
                if (!prop.Value.TryGetProperty("latest", out var latest) || latest.ValueKind != JsonValueKind.Object)
                    continue;

                var url = latest.TryGetProperty("jarUrl", out var uEl) ? uEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(url))
                    continue;

                var label = latest.TryGetProperty("name", out var nEl) && !string.IsNullOrWhiteSpace(nEl.GetString())
                    ? nEl.GetString()!.Trim()
                    : (latest.TryGetProperty("buildNumber", out var bnEl) && bnEl.ValueKind == JsonValueKind.Number
                        ? $"#{bnEl.GetInt32()}"
                        : "latest");

                string? sha256 = null;
                if (latest.TryGetProperty("hashes", out var hashesEl) && hashesEl.ValueKind == JsonValueKind.Object &&
                    hashesEl.TryGetProperty("sha256", out var sEl) && sEl.ValueKind == JsonValueKind.String)
                {
                    sha256 = sEl.GetString()?.Trim();
                }

                map[ver] = new ResolvedServerCoreBuild(label, url, string.IsNullOrWhiteSpace(sha256) ? null : sha256);
            }
        }
        catch { /* ignore malformed JSON */ }
        return map;
    }

    public static Dictionary<string, ResolvedServerCoreBuild> ParseSpigotGetBukkitBuilds(string json)
    {
        var map = new Dictionary<string, ResolvedServerCoreBuild>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("spigot", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return map;

            foreach (var item in arr.EnumerateArray())
            {
                var ver = item.TryGetProperty("version", out var vEl) ? vEl.GetString()?.Trim() : null;
                var dl = item.TryGetProperty("downloadUrl", out var dEl) ? dEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(ver) || string.IsNullOrWhiteSpace(dl))
                    continue;

                var fullUrl = dl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? dl
                    : $"https://cdn.getbukkit.org{(dl.StartsWith('/') ? dl : "/" + dl)}";
                var sha256 = item.TryGetProperty("sha256", out var sEl) && sEl.ValueKind == JsonValueKind.String
                    ? sEl.GetString()?.Trim()
                    : null;

                map.TryAdd(ver, new ResolvedServerCoreBuild("getbukkit", fullUrl, string.IsNullOrWhiteSpace(sha256) ? null : sha256));
            }
        }
        catch { /* ignore malformed JSON */ }
        return map;
    }

    private async Task<Dictionary<string, ResolvedServerCoreBuild>> FetchMohistFamilyBuildsMapAsync(string projectSlug, CancellationToken ct)
    {
        var cacheKey = $"mohistmc:{projectSlug}";
        if (_resolvedBuildsCache.TryGetValue(cacheKey, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < TimeSpan.FromMinutes(15) &&
            cached.Builds.Count > 0)
        {
            return cached.Builds;
        }

        var map = new ConcurrentDictionary<string, ResolvedServerCoreBuild>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var client = _httpFactory.CreateClient("WyDen-ServerHost");
            client.Timeout = TimeSpan.FromSeconds(15);
            using var resp = await client.GetAsync($"https://api.mohistmc.com/project/{Uri.EscapeDataString(projectSlug)}/versions", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return [];

            var versionsJson = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var versionNames = new List<string>();
            using (var doc = JsonDocument.Parse(versionsJson))
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var name = el.ValueKind == JsonValueKind.Object && el.TryGetProperty("name", out var nEl)
                            ? nEl.GetString()?.Trim()
                            : (el.ValueKind == JsonValueKind.String ? el.GetString()?.Trim() : null);
                        if (!string.IsNullOrWhiteSpace(name))
                            versionNames.Add(name);
                    }
                }
            }

            // Probe each version's builds in parallel so empty versions (e.g. mohist 1.21.1/1.21.4 with 0 builds) are never shown
            using var gate = new SemaphoreSlim(6);
            var tasks = versionNames.Select(async ver =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    using var bResp = await client.GetAsync(
                        $"https://api.mohistmc.com/project/{Uri.EscapeDataString(projectSlug)}/{Uri.EscapeDataString(ver)}/builds",
                        ct).ConfigureAwait(false);
                    if (!bResp.IsSuccessStatusCode)
                        return;

                    var bJson = await bResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var parsed = ParseMohistLatestBuild(projectSlug, ver, bJson);
                    if (parsed is not null)
                        map[ver] = parsed;
                }
                catch { /* skip transient single-version error */ }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch { /* ignore */ }

        var dict = new Dictionary<string, ResolvedServerCoreBuild>(map, StringComparer.OrdinalIgnoreCase);
        if (dict.Count > 0)
            _resolvedBuildsCache[cacheKey] = (DateTimeOffset.UtcNow, dict);
        return dict;
    }

    private async Task<IReadOnlyList<string>> FetchMohistFamilySupportedVersionsAsync(string projectSlug, CancellationToken ct)
    {
        var map = await FetchMohistFamilyBuildsMapAsync(projectSlug, ct).ConfigureAwait(false);
        var list = map.Keys.ToList();
        list.Sort((a, b) => SemanticVersionComparer.Compare(b, a));
        return list;
    }

    public static ResolvedServerCoreBuild? ParseMohistLatestBuild(string projectSlug, string mcVersion, string buildsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(buildsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return null;

            var bestId = -1;
            string? bestSha256 = null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                if (!item.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
                    continue;
                var id = idEl.GetInt32();
                if (id > bestId)
                {
                    bestId = id;
                    bestSha256 = item.TryGetProperty("file_sha256", out var sEl) && sEl.ValueKind == JsonValueKind.String
                        ? sEl.GetString()?.Trim()
                        : null;
                }
            }

            if (bestId <= 0)
                return null;

            var dlUrl = $"https://api.mohistmc.com/project/{Uri.EscapeDataString(projectSlug)}/{Uri.EscapeDataString(mcVersion)}/builds/{bestId}/download";
            return new ResolvedServerCoreBuild($"#{bestId}", dlUrl, string.IsNullOrWhiteSpace(bestSha256) ? null : bestSha256);
        }
        catch
        {
            return null;
        }
    }

    private async Task<Dictionary<string, ResolvedServerCoreBuild>> FetchArclightBuildsMapAsync(string loaderKey, CancellationToken ct)
    {
        var cacheKey = $"arclight:{loaderKey}";
        if (_resolvedBuildsCache.TryGetValue(cacheKey, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < TimeSpan.FromMinutes(15) &&
            cached.Builds.Count > 0)
        {
            return cached.Builds;
        }

        try
        {
            using var client = _httpFactory.CreateClient("WyDen-ServerHost");
            client.Timeout = TimeSpan.FromSeconds(15);
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/IzzelAliz/Arclight/releases?per_page=100");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return [];

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var byLoader = ParseArclightReleases(json);
            foreach (var kv in byLoader)
            {
                if (kv.Value.Count > 0)
                    _resolvedBuildsCache[$"arclight:{kv.Key}"] = (DateTimeOffset.UtcNow, kv.Value);
            }

            return byLoader.TryGetValue(loaderKey, out var target) ? target : [];
        }
        catch
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<string>> FetchArclightSupportedVersionsAsync(string loaderKey, CancellationToken ct)
    {
        var map = await FetchArclightBuildsMapAsync(loaderKey, ct).ConfigureAwait(false);
        var list = map.Keys.ToList();
        list.Sort((a, b) => SemanticVersionComparer.Compare(b, a));
        return list;
    }

    public static Dictionary<string, Dictionary<string, ResolvedServerCoreBuild>> ParseArclightReleases(string releasesJson)
    {
        var result = new Dictionary<string, Dictionary<string, ResolvedServerCoreBuild>>(StringComparer.OrdinalIgnoreCase)
        {
            ["forge"] = new(StringComparer.OrdinalIgnoreCase),
            ["neoforge"] = new(StringComparer.OrdinalIgnoreCase),
            ["fabric"] = new(StringComparer.OrdinalIgnoreCase)
        };
        var isStableMap = new Dictionary<string, Dictionary<string, bool>>(StringComparer.OrdinalIgnoreCase)
        {
            ["forge"] = new(StringComparer.OrdinalIgnoreCase),
            ["neoforge"] = new(StringComparer.OrdinalIgnoreCase),
            ["fabric"] = new(StringComparer.OrdinalIgnoreCase)
        };

        try
        {
            using var doc = JsonDocument.Parse(releasesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                if (rel.TryGetProperty("draft", out var dEl) && dEl.ValueKind == JsonValueKind.True)
                    continue;
                var isPrerelease = rel.TryGetProperty("prerelease", out var pEl) && pEl.ValueKind == JsonValueKind.True;
                if (!rel.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString()?.Trim() : null;
                    var url = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString()?.Trim() : null;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                        continue;

                    var m = ArclightAssetRegex.Match(name);
                    if (!m.Success)
                        continue;

                    var loader = m.Groups[1].Value.ToLowerInvariant();
                    var mcVer = m.Groups[2].Value;
                    var buildSuffix = m.Groups[3].Value;
                    var stable = !isPrerelease && !buildSuffix.Contains("SNAPSHOT", StringComparison.OrdinalIgnoreCase);

                    var loaderMap = result[loader];
                    var stableFlags = isStableMap[loader];

                    // GitHub returns newest releases first: keep first stable build, or replace an existing snapshot with a stable build
                    if (!loaderMap.ContainsKey(mcVer) || (stable && !stableFlags[mcVer]))
                    {
                        loaderMap[mcVer] = new ResolvedServerCoreBuild(buildSuffix, url);
                        stableFlags[mcVer] = stable;
                    }
                }
            }
        }
        catch { /* ignore malformed JSON */ }

        return result;
    }

    public static List<string> ParsePaperFillProjectVersions(string json)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("versions", out var versionsEl) || versionsEl.ValueKind != JsonValueKind.Object)
                return result;

            foreach (var group in versionsEl.EnumerateObject())
            {
                if (group.Value.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in group.Value.EnumerateArray())
                {
                    var v = item.GetString()?.Trim();
                    if (string.IsNullOrWhiteSpace(v)) continue;
                    // Exclude pre-release / RC / snapshot builds from main release dropdown
                    if (v.Contains("-rc", StringComparison.OrdinalIgnoreCase) ||
                        v.Contains("-pre", StringComparison.OrdinalIgnoreCase) ||
                        v.Contains("snapshot", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (seen.Add(v))
                        result.Add(v);
                }
            }
        }
        catch { /* ignore malformed JSON */ }

        result.Sort((a, b) => SemanticVersionComparer.Compare(b, a));
        return result;
    }

    private async Task<IReadOnlyList<string>> FetchPurpurSupportedVersionsAsync(IReadOnlyList<string> mojangReleases, CancellationToken ct)
    {
        try
        {
            using var client = _httpFactory.CreateClient("WyDen-ServerHost");
            client.Timeout = TimeSpan.FromSeconds(15);
            using var resp = await client.GetAsync("https://api.purpurmc.org/v2/purpur", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return [];

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("versions", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return [];

            var list = new List<string>();
            foreach (var el in arr.EnumerateArray())
            {
                var v = el.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(v) &&
                    !v.Contains("-rc", StringComparison.OrdinalIgnoreCase) &&
                    !v.Contains("-pre", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(v);
                }
            }

            list.Reverse(); // Purpur API returns oldest-first
            return list;
        }
        catch
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<string>> FilterReleasesByModLoaderAsync(ModLoaderType loader, IReadOnlyList<string> mojangReleases, CancellationToken ct)
    {
        var liveSupported = await _modLoaderService.GetSupportedMinecraftVersionsAsync(loader, ct).ConfigureAwait(false);
        if (liveSupported is not null && liveSupported.Count > 0)
            return mojangReleases.Where(liveSupported.Contains).ToList();

        return mojangReleases
            .Where(v => ModLoaderCompatibility.IsPlausiblySupported(loader, v))
            .ToList();
    }

    public async Task<LocalHostedServerConfig> CreateServerAsync(
        string name,
        LocalServerCoreType core,
        string minecraftVersion,
        int ramMb,
        int port,
        bool acceptEula,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Укажите название сервера.", nameof(name));
        if (string.IsNullOrWhiteSpace(minecraftVersion))
            throw new ArgumentException("Укажите версию Minecraft.", nameof(minecraftVersion));

        Directory.CreateDirectory(ServersRootDir);
        var folderName = ResolveUniqueFolderName(name);
        var config = new LocalHostedServerConfig
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name.Trim(),
            FolderName = folderName,
            Core = core,
            MinecraftVersion = minecraftVersion.Trim(),
            RamMb = SystemMemoryHelper.ClampRamMb(ramMb),
            Port = Math.Clamp(port, 1024, 65535),
            EulaAccepted = acceptEula,
            CreatedAt = DateTimeOffset.UtcNow
        };

        var serverDir = GetServerDirectory(config);
        Directory.CreateDirectory(serverDir);

        try
        {
            await DownloadAndInstallCoreAsync(config, serverDir, statusProgress, ct).ConfigureAwait(false);

            if (acceptEula)
                await WriteEulaAsync(serverDir, true, ct).ConfigureAwait(false);

            // Explicitly set white-list=false & enforce-whitelist=false because modern Minecraft 26.x defaults white-list=true on first boot
            await WriteServerPropertiesAsync(config, new Dictionary<string, string>
            {
                ["server-port"] = config.Port.ToString(),
                ["motd"] = $"Wyden Local Server — {config.Name}",
                ["online-mode"] = "true",
                ["white-list"] = "false",
                ["enforce-whitelist"] = "false"
            }, ct).ConfigureAwait(false);

            await SaveServerConfigAsync(config, ct).ConfigureAwait(false);
            return config;
        }
        catch
        {
            try { if (Directory.Exists(serverDir)) Directory.Delete(serverDir, recursive: true); } catch { /* ignore */ }
            throw;
        }
    }

    public async Task SaveServerConfigAsync(LocalHostedServerConfig config, CancellationToken ct = default)
    {
        var serverDir = GetServerDirectory(config);
        Directory.CreateDirectory(serverDir);
        var metaPath = Path.Combine(serverDir, ServerMetaFileName);
        var tmp = $"{metaPath}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(config, JsonOptions);
        try
        {
            await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
            await ReplaceFileWithRetryAsync(tmp, metaPath, ct).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { /* ignore */ }
            }
        }
        _configs[config.Id] = config;
    }

    public async Task DeleteServerAsync(string serverId, bool deleteFiles, CancellationToken ct = default)
    {
        if (IsRunning(serverId))
            await StopServerAsync(serverId, forceKill: true, ct).ConfigureAwait(false);

        if (!_configs.TryRemove(serverId, out var config))
        {
            var all = await ListServersAsync(ct).ConfigureAwait(false);
            config = all.FirstOrDefault(s => s.Id == serverId);
        }

        if (config is null)
            return;

        var dir = GetServerDirectory(config);
        await EnsureNoOrphanedServerLocksAsync(config, dir, ct).ConfigureAwait(false);
        if (deleteFiles && Directory.Exists(dir))
        {
            await Task.Run(() => Directory.Delete(dir, recursive: true), ct).ConfigureAwait(false);
        }
        else if (File.Exists(Path.Combine(dir, ServerMetaFileName)))
        {
            File.Delete(Path.Combine(dir, ServerMetaFileName));
        }
    }

    public async Task StartServerAsync(string serverId, IProgress<string>? statusProgress = null, CancellationToken ct = default)
    {
        if (_running.ContainsKey(serverId))
            return;

        var config = await ResolveConfigAsync(serverId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Конфигурация локального сервера не найдена.");

        var serverDir = GetServerDirectory(config);
        if (!Directory.Exists(serverDir))
            throw new DirectoryNotFoundException($"Папка сервера не найдена: {serverDir}");

        // Clean up any orphaned Java process left over from a previous crash/restart before starting
        await EnsureNoOrphanedServerLocksAsync(config, serverDir, ct).ConfigureAwait(false);

        if (config.EulaAccepted)
            await WriteEulaAsync(serverDir, true, ct).ConfigureAwait(false);

        if (config.UseArgFileLaunch)
        {
            var argFull = string.IsNullOrWhiteSpace(config.ArgFilePath) ? null : Path.Combine(serverDir, config.ArgFilePath);
            if (string.IsNullOrWhiteSpace(argFull) || !File.Exists(argFull))
                await DownloadAndInstallCoreAsync(config, serverDir, statusProgress, ct).ConfigureAwait(false);
        }
        else
        {
            var jarPath = Path.Combine(serverDir, config.ServerJarFileName);
            if (!File.Exists(jarPath))
                await DownloadAndInstallCoreAsync(config, serverDir, statusProgress, ct).ConfigureAwait(false);
        }

        var requiredJava = ResolveRequiredJavaMajor(config.JavaProfile, config.MinecraftVersion, config.Core);
        statusProgress?.Report($"Подготовка Java {requiredJava}...");
        var javaRuntime = await _javaManager.EnsureJavaMajorVersionAsync(requiredJava, null, ct).ConfigureAwait(false);
        var javaExe = ResolveConsoleJavaExe(javaRuntime.ExecutablePath);

        var psi = new ProcessStartInfo
        {
            FileName = javaExe,
            WorkingDirectory = serverDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var safeRamMb = SystemMemoryHelper.ClampRamMb(config.RamMb);
        var minRam = Math.Min(1024, safeRamMb);
        psi.ArgumentList.Add($"-Xms{minRam}M");
        psi.ArgumentList.Add($"-Xmx{safeRamMb}M");
        psi.ArgumentList.Add($"-Dwyden.serverId={config.Id}");
        foreach (var token in SplitArgs(config.JvmArgs))
            psi.ArgumentList.Add(token);

        if (config.UseArgFileLaunch && !string.IsNullOrWhiteSpace(config.ArgFilePath))
        {
            psi.ArgumentList.Add($"@{config.ArgFilePath}");
        }
        else
        {
            psi.ArgumentList.Add("-jar");
            psi.ArgumentList.Add(config.ServerJarFileName);
        }
        psi.ArgumentList.Add("nogui");

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var handle = new RunningServerHandle
        {
            Config = config,
            Process = process,
            CachedDiskBytes = CalculateDirectorySizeSafe(serverDir),
            LastDiskScanUtc = DateTime.UtcNow
        };

        CancelPendingAutoRestart(serverId);
        if (!_running.TryAdd(serverId, handle))
            throw new InvalidOperationException("Сервер уже запускается.");

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            if (!handle.IsReady && e.Data.Contains("Done (", StringComparison.OrdinalIgnoreCase))
                handle.IsReady = true;
            LogReceived?.Invoke(this, new LocalServerLogEventArgs(serverId, DateTimeOffset.Now, e.Data, isError: false));
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            LogReceived?.Invoke(this, new LocalServerLogEventArgs(serverId, DateTimeOffset.Now, e.Data, isError: true));
        };

        process.Exited += (_, _) => HandleProcessExited(serverId, handle);

        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Не удалось запустить процесс Java сервера.");

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            TryWritePidFile(serverDir, process);

            config.LastStartedAt = DateTimeOffset.UtcNow;
            await SaveServerConfigAsync(config, ct).ConfigureAwait(false);

            var stillRunning = _running.TryGetValue(serverId, out var cur) && ReferenceEquals(cur, handle);
            if (stillRunning)
                StateChanged?.Invoke(this, new LocalServerStateChangedEventArgs(serverId, isRunning: true, statusMessage: "Запущен"));
        }
        catch
        {
            _running.TryRemove(new KeyValuePair<string, RunningServerHandle>(serverId, handle));
            try { process.Dispose(); } catch { /* ignore */ }
            throw;
        }
    }

    public async Task StopServerAsync(string serverId, bool forceKill = false, CancellationToken ct = default)
    {
        CancelPendingAutoRestart(serverId);
        if (!_running.TryGetValue(serverId, out var handle))
            return;

        handle.UserRequestedStop = true;
        _crashHistoryByServerId.TryRemove(serverId, out _);

        try
        {
            if (!forceKill && !SafeHasExited(handle.Process))
            {
                try
                {
                    await handle.Process.StandardInput.WriteLineAsync("stop").ConfigureAwait(false);
                    await handle.Process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
                }
                catch { /* process may have already closed stdin */ }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
                try
                {
                    await handle.Process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Fall through to kill
                }
            }

            if (!SafeHasExited(handle.Process))
            {
                handle.Process.Kill(entireProcessTree: true);
                using var killWaitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                killWaitCts.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    await handle.Process.WaitForExitAsync(killWaitCts.Token).ConfigureAwait(false);
                }
                catch { /* ignore timeout or dispose */ }
            }
        }
        catch
        {
            // Ignore already exited or disposed
        }
        finally
        {
            _running.TryRemove(new KeyValuePair<string, RunningServerHandle>(serverId, handle));
            TryDeletePidFile(GetServerDirectory(handle.Config));
        }
    }

    public async Task RestartServerAsync(string serverId, CancellationToken ct = default)
    {
        if (IsRunning(serverId))
            await StopServerAsync(serverId, forceKill: false, ct).ConfigureAwait(false);

        await Task.Delay(500, ct).ConfigureAwait(false);
        await StartServerAsync(serverId, null, ct).ConfigureAwait(false);
    }

    public async Task SendCommandAsync(string serverId, string command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            return;

        if (!_running.TryGetValue(serverId, out var handle) || SafeHasExited(handle.Process))
            throw new InvalidOperationException("Сервер не запущен.");

        try
        {
            await handle.Process.StandardInput.WriteLineAsync(command.Trim()).ConfigureAwait(false);
            await handle.Process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new InvalidOperationException("Сервер уже остановлен.");
        }
    }

    public bool IsRunning(string serverId) =>
        _running.TryGetValue(serverId, out var h) && !SafeHasExited(h.Process);

    private static bool SafeHasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    public LocalServerMetrics GetMetrics(string serverId)
    {
        var diskBytes = GetCachedDiskBytesNonBlocking(serverId);

        if (!_running.TryGetValue(serverId, out var handle) || SafeHasExited(handle.Process))
            return new LocalServerMetrics(0, 0, diskBytes, IsRunning: false, IsReady: false);

        try
        {
            handle.Process.Refresh();
            var now = DateTime.UtcNow;
            var curCpu = handle.Process.TotalProcessorTime;
            var wallMs = (now - handle.LastCpuSampleUtc).TotalMilliseconds;
            if (wallMs >= 250)
            {
                var cpuDeltaMs = (curCpu - handle.LastCpuTime).TotalMilliseconds;
                var pct = (cpuDeltaMs / (wallMs * Math.Max(1, Environment.ProcessorCount))) * 100.0;
                handle.LastCpuPercent = Math.Clamp(pct, 0, 100);
                handle.LastCpuTime = curCpu;
                handle.LastCpuSampleUtc = now;
            }

            handle.CachedDiskBytes = diskBytes;
            var mem = handle.Process.WorkingSet64;
            return new LocalServerMetrics(handle.LastCpuPercent, mem, diskBytes, IsRunning: true, IsReady: handle.IsReady);
        }
        catch
        {
            return new LocalServerMetrics(0, 0, diskBytes, IsRunning: false, IsReady: false);
        }
    }

    private long GetCachedDiskBytesNonBlocking(string serverId)
    {
        var now = DateTime.UtcNow;
        var hasCached = _diskSizeCache.TryGetValue(serverId, out var entry);
        var stale = !hasCached || (now - entry.LastScanUtc).TotalSeconds >= 30;

        if (stale && _configs.TryGetValue(serverId, out var cfg) && _diskScanInProgress.TryAdd(serverId, 0))
        {
            var dir = GetServerDirectory(cfg);
            _ = Task.Run(() =>
            {
                try
                {
                    var bytes = CalculateDirectorySizeSafe(dir);
                    _diskSizeCache[serverId] = (bytes, DateTime.UtcNow);
                }
                finally
                {
                    _diskScanInProgress.TryRemove(serverId, out _);
                }
            });
        }

        return hasCached ? entry.Bytes : 0;
    }

    public async Task<Dictionary<string, string>> ReadServerPropertiesAsync(LocalHostedServerConfig config, CancellationToken ct = default)
    {
        var path = Path.Combine(GetServerDirectory(config), "server.properties");
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
            return dict;

        var lines = await File.ReadAllLinesAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;

            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            var key = line[..eq].Trim();
            var val = UnescapeJavaPropertyValue(line[(eq + 1)..].Trim());
            dict[key] = val;
        }

        return dict;
    }

    private static string UnescapeJavaPropertyValue(string raw)
    {
        if (!raw.Contains('\\'))
            return raw;

        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch == '\\' && i + 1 < raw.Length)
            {
                var next = raw[++i];
                switch (next)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u' when i + 4 < raw.Length &&
                                  int.TryParse(raw.AsSpan(i + 1, 4), System.Globalization.NumberStyles.HexNumber, null, out var code):
                        sb.Append((char)code);
                        i += 4;
                        break;
                    default:
                        sb.Append(next);
                        break;
                }
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static string SanitizePropertyValueForWrite(string value) =>
        (value ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);

    public async Task WriteServerPropertiesAsync(
        LocalHostedServerConfig config,
        IReadOnlyDictionary<string, string> updates,
        CancellationToken ct = default)
    {
        var dir = GetServerDirectory(config);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "server.properties");

        var remaining = new Dictionary<string, string>(updates, StringComparer.OrdinalIgnoreCase);
        var output = new List<string>();

        if (File.Exists(path))
        {
            var existingLines = await File.ReadAllLinesAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
            foreach (var raw in existingLines)
            {
                var trimmed = raw.Trim();
                if (!string.IsNullOrEmpty(trimmed) && !trimmed.StartsWith('#'))
                {
                    var eq = trimmed.IndexOf('=');
                    if (eq > 0)
                    {
                        var key = trimmed[..eq].Trim();
                        if (remaining.TryGetValue(key, out var newVal))
                        {
                            output.Add($"{key}={SanitizePropertyValueForWrite(newVal)}");
                            remaining.Remove(key);
                            continue;
                        }
                    }
                }
                output.Add(raw);
            }
        }
        else
        {
            output.Add("# Minecraft server properties (managed by Wyden)");
        }

        foreach (var (k, v) in remaining)
            output.Add($"{k}={SanitizePropertyValueForWrite(v)}");

        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllLinesAsync(tmp, output, new UTF8Encoding(false), ct).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true);
    }

    public Task<IReadOnlyList<LocalServerFileEntry>> ListFilesAsync(
        LocalHostedServerConfig config,
        string? relativeSubDir = null,
        CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<LocalServerFileEntry>>(() =>
        {
            var root = GetServerDirectory(config);
            var target = string.IsNullOrWhiteSpace(relativeSubDir)
                ? root
                : ZipSlipGuard.GetSafeExtractPath(root, relativeSubDir);

            if (!Directory.Exists(target))
                return [];

            var list = new List<LocalServerFileEntry>();
            foreach (var d in Directory.EnumerateDirectories(target))
            {
                ct.ThrowIfCancellationRequested();
                var di = new DirectoryInfo(d);
                if (string.IsNullOrWhiteSpace(relativeSubDir) &&
                    di.Name.Equals(BackupsFolderName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var rel = Path.GetRelativePath(root, di.FullName).Replace('\\', '/');
                list.Add(new LocalServerFileEntry(di.Name, di.FullName, IsDirectory: true, 0, di.LastWriteTimeUtc, IsEnabled: true, RelativePath: rel));
            }

            foreach (var f in Directory.EnumerateFiles(target))
            {
                ct.ThrowIfCancellationRequested();
                var fi = new FileInfo(f);
                if (string.IsNullOrWhiteSpace(relativeSubDir) &&
                    (fi.Name.Equals(ServerMetaFileName, StringComparison.OrdinalIgnoreCase) ||
                     fi.Name.Equals(ServerPidFileName, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                var rel = Path.GetRelativePath(root, fi.FullName).Replace('\\', '/');
                list.Add(new LocalServerFileEntry(fi.Name, fi.FullName, IsDirectory: false, fi.Length, fi.LastWriteTimeUtc, IsEnabled: true, RelativePath: rel));
            }

            return list
                .OrderByDescending(e => e.IsDirectory)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);
    }

    public async Task<string> ReadTextFileAsync(LocalHostedServerConfig config, string relativePath, CancellationToken ct = default)
    {
        const long maxEditableBytes = 2 * 1024 * 1024;
        var root = GetServerDirectory(config);
        var target = ResolveSafeRelativePath(root, relativePath);
        if (!File.Exists(target))
            throw new FileNotFoundException("Файл не найден.", relativePath);

        var fi = new FileInfo(target);
        if (fi.Length > maxEditableBytes)
            throw new InvalidOperationException("Файл превышает 2 МБ — откройте его внешним редактором.");

        var bytes = await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false);
        var sampleLen = Math.Min(bytes.Length, 4096);
        for (var i = 0; i < sampleLen; i++)
        {
            if (bytes[i] == 0)
                throw new InvalidOperationException("Бинарный файл нельзя редактировать как текст.");
        }

        return Encoding.UTF8.GetString(bytes);
    }

    public async Task WriteTextFileAsync(LocalHostedServerConfig config, string relativePath, string content, CancellationToken ct = default)
    {
        var root = GetServerDirectory(config);
        var target = ResolveSafeRelativePath(root, relativePath);
        EnsureNotProtectedSystemEntry(root, target);

        var parent = Path.GetDirectoryName(target);
        if (!string.IsNullOrWhiteSpace(parent))
            Directory.CreateDirectory(parent);

        var tmp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, content ?? string.Empty, new UTF8Encoding(false), ct).ConfigureAwait(false);
            File.Move(tmp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { /* ignore */ }
            }
        }
    }

    public Task CreateDirectoryAsync(LocalHostedServerConfig config, string relativeParentDir, string folderName, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var safeName = ValidateEntryName(folderName);
            var root = GetServerDirectory(config);
            var parent = ResolveSafeRelativePath(root, relativeParentDir);
            Directory.CreateDirectory(parent);
            var dest = ZipSlipGuard.GetSafeExtractPath(parent, safeName);
            EnsureNotProtectedSystemEntry(root, dest);

            if (Directory.Exists(dest) || File.Exists(dest))
                throw new IOException($"Элемент «{safeName}» уже существует.");

            Directory.CreateDirectory(dest);
        }, ct);
    }

    public async Task CreateEmptyFileAsync(LocalHostedServerConfig config, string relativeParentDir, string fileName, CancellationToken ct = default)
    {
        var safeName = ValidateEntryName(fileName);
        var root = GetServerDirectory(config);
        var parent = ResolveSafeRelativePath(root, relativeParentDir);
        Directory.CreateDirectory(parent);
        var dest = ZipSlipGuard.GetSafeExtractPath(parent, safeName);
        EnsureNotProtectedSystemEntry(root, dest);

        if (File.Exists(dest) || Directory.Exists(dest))
            throw new IOException($"Элемент «{safeName}» уже существует.");

        await File.WriteAllTextAsync(dest, string.Empty, new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    public Task RenameEntryAsync(LocalHostedServerConfig config, string relativePath, string newName, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var safeName = ValidateEntryName(newName);
            var root = GetServerDirectory(config);
            var src = ResolveSafeRelativePath(root, relativePath);
            EnsureNotProtectedSystemEntry(root, src);

            var isDir = Directory.Exists(src);
            var isFile = File.Exists(src);
            if (!isDir && !isFile)
                throw new FileNotFoundException("Элемент не найден.", relativePath);

            var parent = Path.GetDirectoryName(src)!;
            var dest = ZipSlipGuard.GetSafeExtractPath(parent, safeName);
            EnsureNotProtectedSystemEntry(root, dest);

            if (string.Equals(src, dest, StringComparison.Ordinal))
                return;

            var isCaseOnlyRename = string.Equals(src, dest, StringComparison.OrdinalIgnoreCase);
            if (!isCaseOnlyRename && (File.Exists(dest) || Directory.Exists(dest)))
                throw new IOException($"Элемент «{safeName}» уже существует.");

            if (isCaseOnlyRename)
            {
                var tmp = Path.Combine(parent, $".wyden-ren-{Guid.NewGuid():N}");
                if (isDir)
                {
                    Directory.Move(src, tmp);
                    Directory.Move(tmp, dest);
                }
                else
                {
                    File.Move(src, tmp);
                    File.Move(tmp, dest);
                }
            }
            else if (isDir)
            {
                Directory.Move(src, dest);
            }
            else
            {
                File.Move(src, dest);
            }
        }, ct);
    }

    public Task MoveEntryAsync(LocalHostedServerConfig config, string sourceRelativePath, string destinationRelativeDir, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var root = GetServerDirectory(config);
            var src = ResolveSafeRelativePath(root, sourceRelativePath);
            EnsureNotProtectedSystemEntry(root, src);

            var isDir = Directory.Exists(src);
            var isFile = File.Exists(src);
            if (!isDir && !isFile)
                throw new FileNotFoundException("Элемент не найден.", sourceRelativePath);

            var normalizedDestDir = (destinationRelativeDir ?? string.Empty).Trim().Trim('/');
            var destDir = string.IsNullOrWhiteSpace(normalizedDestDir)
                ? Path.GetFullPath(root)
                : ResolveSafeRelativePath(root, normalizedDestDir);

            Directory.CreateDirectory(destDir);
            var dest = ZipSlipGuard.GetSafeExtractPath(destDir, Path.GetFileName(src));
            EnsureNotProtectedSystemEntry(root, dest);

            if (string.Equals(src, dest, StringComparison.OrdinalIgnoreCase))
                return;

            if (isDir && dest.StartsWith(src + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Нельзя переместить папку внутрь самой себя.");

            if (File.Exists(dest) || Directory.Exists(dest))
                throw new IOException($"В папке назначения уже существует «{Path.GetFileName(src)}».");

            if (isDir)
                Directory.Move(src, dest);
            else
                File.Move(src, dest);
        }, ct);
    }

    public Task DuplicateEntryAsync(LocalHostedServerConfig config, string relativePath, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var root = GetServerDirectory(config);
            var src = ResolveSafeRelativePath(root, relativePath);
            EnsureNotProtectedSystemEntry(root, src);

            var isDir = Directory.Exists(src);
            var isFile = File.Exists(src);
            if (!isDir && !isFile)
                throw new FileNotFoundException("Элемент не найден.", relativePath);

            var parent = Path.GetDirectoryName(src)!;
            var baseName = isDir ? Path.GetFileName(src) : Path.GetFileNameWithoutExtension(src);
            var ext = isDir ? string.Empty : Path.GetExtension(src);

            var candidate = Path.Combine(parent, $"{baseName} (copy){ext}");
            var n = 2;
            while (File.Exists(candidate) || Directory.Exists(candidate))
            {
                candidate = Path.Combine(parent, $"{baseName} (copy {n}){ext}");
                n++;
            }

            if (isDir)
                CopyDirectoryRecursive(src, candidate, ct);
            else
                File.Copy(src, candidate, overwrite: false);
        }, ct);
    }

    public Task DeleteEntriesAsync(LocalHostedServerConfig config, IEnumerable<string> relativePaths, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var root = GetServerDirectory(config);
            foreach (var rel in relativePaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(rel))
                    continue;

                var target = ResolveSafeRelativePath(root, rel);
                EnsureNotProtectedSystemEntry(root, target);

                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
                else if (File.Exists(target))
                    File.Delete(target);
            }
        }, ct);
    }

    public Task<string> ArchiveEntriesToZipAsync(
        LocalHostedServerConfig config,
        string relativeParentDir,
        IEnumerable<string> relativePaths,
        string? archiveName = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var items = relativePaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (items.Count == 0)
                throw new InvalidOperationException("Выберите хотя бы один файл или папку для архивации.");

            var root = GetServerDirectory(config);
            var parentDir = ResolveSafeRelativePath(root, relativeParentDir);
            Directory.CreateDirectory(parentDir);

            string fileName;
            if (!string.IsNullOrWhiteSpace(archiveName))
            {
                fileName = ValidateEntryName(archiveName);
                if (!fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    fileName += ".zip";
            }
            else if (items.Count == 1)
            {
                var singlePath = ResolveSafeRelativePath(root, items[0]);
                var stem = Directory.Exists(singlePath) ? Path.GetFileName(singlePath) : Path.GetFileNameWithoutExtension(singlePath);
                fileName = $"{stem}.zip";
            }
            else
            {
                fileName = $"archive_{DateTime.Now:yyyyMMdd-HHmmss}.zip";
            }

            var zipDest = ZipSlipGuard.GetSafeExtractPath(parentDir, fileName);
            var stemNoExt = Path.GetFileNameWithoutExtension(fileName);
            var suffix = 2;
            while (File.Exists(zipDest))
            {
                fileName = $"{stemNoExt}_{suffix}.zip";
                zipDest = ZipSlipGuard.GetSafeExtractPath(parentDir, fileName);
                suffix++;
            }

            var tmpZip = $"{zipDest}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var zip = ZipFile.Open(tmpZip, ZipArchiveMode.Create))
                {
                    foreach (var rel in items)
                    {
                        ct.ThrowIfCancellationRequested();
                        var full = ResolveSafeRelativePath(root, rel);
                        if (string.Equals(full, zipDest, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (Directory.Exists(full))
                        {
                            var dirRelPrefix = Path.GetRelativePath(parentDir, full).Replace('\\', '/');
                            if (dirRelPrefix.StartsWith("..", StringComparison.Ordinal))
                                dirRelPrefix = Path.GetFileName(full);
                            var hasFiles = false;
                            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                            {
                                ct.ThrowIfCancellationRequested();
                                if (Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                var entryName = Path.GetRelativePath(parentDir, file).Replace('\\', '/');
                                if (entryName.StartsWith("..", StringComparison.Ordinal))
                                    entryName = $"{dirRelPrefix}/{Path.GetRelativePath(full, file).Replace('\\', '/')}";
                                AddFileToZipShared(zip, file, entryName, ct);
                                hasFiles = true;
                            }

                            if (!hasFiles)
                                zip.CreateEntry(dirRelPrefix.TrimEnd('/') + "/");
                        }
                        else if (File.Exists(full))
                        {
                            if (Path.GetFileName(full).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                                continue;
                            var entryName = Path.GetRelativePath(parentDir, full).Replace('\\', '/');
                            if (entryName.StartsWith("..", StringComparison.Ordinal))
                                entryName = Path.GetFileName(full);
                            AddFileToZipShared(zip, full, entryName, ct);
                        }
                    }
                }

                File.Move(tmpZip, zipDest, overwrite: true);
                return fileName;
            }
            finally
            {
                if (File.Exists(tmpZip))
                {
                    try { File.Delete(tmpZip); } catch { /* ignore */ }
                }
            }
        }, ct);
    }

    public Task ExtractZipAsync(LocalHostedServerConfig config, string zipRelativePath, string? targetRelativeDir = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var root = GetServerDirectory(config);
            var zipPath = ResolveSafeRelativePath(root, zipRelativePath);
            if (!File.Exists(zipPath))
                throw new FileNotFoundException("Архив не найден.", zipRelativePath);

            var destDir = string.IsNullOrWhiteSpace(targetRelativeDir)
                ? Path.GetDirectoryName(zipPath)!
                : ResolveSafeRelativePath(root, targetRelativeDir);
            Directory.CreateDirectory(destDir);

            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Name))
                {
                    var dirTarget = ZipSlipGuard.GetSafeExtractPath(destDir, entry.FullName);
                    Directory.CreateDirectory(dirTarget);
                    continue;
                }

                var fileTarget = ZipSlipGuard.GetSafeExtractPath(destDir, entry.FullName);
                EnsureNotProtectedSystemEntry(root, fileTarget);
                var parent = Path.GetDirectoryName(fileTarget);
                if (!string.IsNullOrWhiteSpace(parent))
                    Directory.CreateDirectory(parent);
                entry.ExtractToFile(fileTarget, overwrite: true);
            }
        }, ct);
    }

    public Task<int> UploadFilesAsync(LocalHostedServerConfig config, string relativeTargetDir, IEnumerable<string> sourceHostPaths, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var root = GetServerDirectory(config);
            var destDir = ResolveSafeRelativePath(root, relativeTargetDir);
            Directory.CreateDirectory(destDir);

            var count = 0;
            foreach (var src in sourceHostPaths)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(src) || !File.Exists(src))
                    continue;

                var fileName = ValidateEntryName(Path.GetFileName(src));
                var dest = ZipSlipGuard.GetSafeExtractPath(destDir, fileName);
                EnsureNotProtectedSystemEntry(root, dest);
                File.Copy(src, dest, overwrite: true);
                count++;
            }

            return count;
        }, ct);
    }

    private static string ResolveSafeRelativePath(string serverRoot, string? relativePath)
    {
        var fullRoot = Path.GetFullPath(serverRoot);
        if (string.IsNullOrWhiteSpace(relativePath))
            return fullRoot;

        var trimmed = relativePath.Trim().Trim('/', '\\');
        if (string.IsNullOrWhiteSpace(trimmed))
            return fullRoot;

        return ZipSlipGuard.GetSafeExtractPath(fullRoot, trimmed);
    }

    private static string ValidateEntryName(string rawName)
    {
        var name = (rawName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
            throw new ArgumentException("Укажите корректное имя файла или папки.");

        if (name.Contains('/') || name.Contains('\\') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException($"Недопустимые символы в имени «{name}».");

        if (name.Equals(ServerMetaFileName, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(ServerPidFileName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Системный файл метаданных сервера защищён от изменений.");

        return name;
    }

    private static void EnsureNotProtectedSystemEntry(string serverRoot, string fullTargetPath)
    {
        var normRoot = Path.GetFullPath(serverRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normTarget = Path.GetFullPath(fullTargetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(normRoot, normTarget, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Нельзя изменять корневую папку сервера напрямую.");

        var metaPath = Path.Combine(normRoot, ServerMetaFileName);
        var pidPath = Path.Combine(normRoot, ServerPidFileName);
        if (string.Equals(metaPath, normTarget, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(pidPath, normTarget, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Системный файл метаданных сервера защищён от изменений.");
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            if (Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                continue;
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            CopyDirectoryRecursive(dir, Path.Combine(destDir, Path.GetFileName(dir)), ct);
        }
    }

    public Task<IReadOnlyList<LocalServerFileEntry>> ListPluginsOrModsAsync(
        LocalHostedServerConfig config,
        CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<LocalServerFileEntry>>(() =>
        {
            var folder = GetExtensionsFolder(config);
            if (!Directory.Exists(folder))
                return [];

            var list = new List<LocalServerFileEntry>();
            foreach (var f in Directory.EnumerateFiles(folder))
            {
                ct.ThrowIfCancellationRequested();
                if (!f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) &&
                    !f.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fi = new FileInfo(f);
                var enabled = !fi.Name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                list.Add(new LocalServerFileEntry(fi.Name, fi.FullName, IsDirectory: false, fi.Length, fi.LastWriteTimeUtc, enabled));
            }

            return list.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }, ct);
    }

    public async Task<IReadOnlyList<string>> ImportPluginsOrModsAsync(
        LocalHostedServerConfig config,
        IEnumerable<string> jarPaths,
        CancellationToken ct = default)
    {
        var folder = GetExtensionsFolder(config);
        Directory.CreateDirectory(folder);

        var imported = new List<string>();
        await Task.Run(() =>
        {
            foreach (var src in jarPaths)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(src) || !File.Exists(src))
                    continue;
                var name = Path.GetFileName(src);
                if (!name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                    continue;

                File.Copy(src, Path.Combine(folder, name), overwrite: true);
                imported.Add(name);
            }
        }, ct).ConfigureAwait(false);

        return imported;
    }

    public Task<IReadOnlyList<LocalServerBackupInfo>> ListBackupsAsync(
        LocalHostedServerConfig config,
        CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<LocalServerBackupInfo>>(() =>
        {
            var dir = Path.Combine(GetServerDirectory(config), BackupsFolderName);
            if (!Directory.Exists(dir))
                return [];

            return Directory.EnumerateFiles(dir, "*.zip")
                .Select(f =>
                {
                    var fi = new FileInfo(f);
                    return new LocalServerBackupInfo(fi.Name, fi.FullName, fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero));
                })
                .OrderByDescending(b => b.CreatedAt)
                .ToList();
        }, ct);
    }

    public async Task<LocalServerBackupInfo> CreateWorldBackupAsync(LocalHostedServerConfig config, CancellationToken ct = default)
    {
        var serverDir = GetServerDirectory(config);
        var backupsDir = Path.Combine(serverDir, BackupsFolderName);
        Directory.CreateDirectory(backupsDir);

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var zipPath = Path.Combine(backupsDir, $"world_{stamp}.zip");
        var tmpPath = $"{zipPath}.{Guid.NewGuid():N}.tmp";

        var props = await ReadServerPropertiesAsync(config, ct).ConfigureAwait(false);
        var levelName = ResolveSafeWorldFolderName(props.TryGetValue("level-name", out var ln) ? ln : null);
        string[] worldDirs = [levelName, $"{levelName}_nether", $"{levelName}_the_end"];

        var pausedAutoSave = false;
        if (GetMetrics(config.Id).IsReady)
        {
            try
            {
                await SendCommandAsync(config.Id, "save-off", ct).ConfigureAwait(false);
                pausedAutoSave = true;
                await SendCommandAsync(config.Id, "save-all", ct).ConfigureAwait(false);
                await Task.Delay(800, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (pausedAutoSave && IsRunning(config.Id))
                {
                    try { await SendCommandAsync(config.Id, "save-on", CancellationToken.None).ConfigureAwait(false); } catch { /* ignore */ }
                }
                throw;
            }
            catch
            {
                // Server may have stopped concurrently; proceed with shared-read snapshot
            }
        }

        try
        {
            await Task.Run(() =>
            {
                var foundAny = false;
                using (var zip = ZipFile.Open(tmpPath, ZipArchiveMode.Create))
                {
                    foreach (var w in worldDirs)
                    {
                        var full = ZipSlipGuard.GetSafeExtractPath(serverDir, w);
                        if (!Directory.Exists(full)) continue;
                        foundAny = true;

                        foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                        {
                            ct.ThrowIfCancellationRequested();
                            var name = Path.GetFileName(file);
                            if (name.Equals("session.lock", StringComparison.OrdinalIgnoreCase)
                                || name.Equals("level.dat_new", StringComparison.OrdinalIgnoreCase)
                                || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                                continue;

                            var rel = Path.GetRelativePath(serverDir, file).Replace('\\', '/');
                            AddFileToZipShared(zip, file, rel, ct);
                        }
                    }

                    if (!foundAny)
                        throw new DirectoryNotFoundException($"Папка мира «{levelName}» ещё не создана — сначала запустите сервер хотя бы один раз.");
                }

                File.Move(tmpPath, zipPath, overwrite: true);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            if (pausedAutoSave && IsRunning(config.Id))
            {
                try { await SendCommandAsync(config.Id, "save-on", CancellationToken.None).ConfigureAwait(false); }
                catch { /* ignore */ }
            }

            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { /* ignore */ }
            }
        }

        var fi = new FileInfo(zipPath);
        return new LocalServerBackupInfo(fi.Name, fi.FullName, fi.Length, DateTimeOffset.UtcNow);
    }

    private static void AddFileToZipShared(ZipArchive zip, string sourcePath, string entryName, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string? stagedCopy = null;
            try
            {
                DateTime mtime;
                try { mtime = File.GetLastWriteTimeUtc(sourcePath); } catch { mtime = DateTime.UtcNow; }

                // Stage file bytes before creating the ZIP entry so a mid-read IO retry never leaves a truncated duplicate entry
                using var src = new FileStream(
                    sourcePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 65536,
                    FileOptions.SequentialScan);

                MemoryStream? memBuf = null;
                if (src.Length <= 8 * 1024 * 1024)
                {
                    memBuf = new MemoryStream((int)Math.Max(0, src.Length));
                    src.CopyTo(memBuf);
                    memBuf.Position = 0;
                }
                else
                {
                    stagedCopy = Path.Combine(Path.GetTempPath(), $"wyden-bak-{Guid.NewGuid():N}.tmp");
                    using var tmpOut = new FileStream(stagedCopy, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
                    src.CopyTo(tmpOut);
                }

                try
                {
                    var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                    if (mtime.Year is >= 1980 and <= 2107)
                        entry.LastWriteTime = new DateTimeOffset(mtime, TimeSpan.Zero);

                    using var dst = entry.Open();
                    if (memBuf is not null)
                    {
                        memBuf.CopyTo(dst);
                    }
                    else if (stagedCopy is not null)
                    {
                        using var tmpIn = new FileStream(stagedCopy, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                        tmpIn.CopyTo(dst);
                    }
                    return;
                }
                finally
                {
                    memBuf?.Dispose();
                }
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(80 * (attempt + 1));
            }
            finally
            {
                if (stagedCopy is not null && File.Exists(stagedCopy))
                {
                    try { File.Delete(stagedCopy); } catch { /* ignore */ }
                }
            }
        }
    }

    public async Task RestoreWorldBackupAsync(LocalHostedServerConfig config, string backupZipPath, CancellationToken ct = default)
    {
        CancelPendingAutoRestart(config.Id);
        if (IsRunning(config.Id))
            throw new InvalidOperationException("Остановите сервер перед восстановлением бэкапа.");
        if (!File.Exists(backupZipPath))
            throw new FileNotFoundException("Файл бэкапа не найден.", backupZipPath);

        var serverDir = GetServerDirectory(config);
        await Task.Run(() =>
        {
            using var zip = ZipFile.OpenRead(backupZipPath);

            // Validate all entries first (ZipSlip + protected metadata guard) and collect top-level world folders to replace cleanly
            var topDirsToClear = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var normalized = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrWhiteSpace(normalized)) continue;
                var dest = ZipSlipGuard.GetSafeExtractPath(serverDir, entry.FullName);
                EnsureNotProtectedSystemEntry(serverDir, dest);

                var slash = normalized.IndexOf('/');
                if (slash > 0)
                {
                    var top = normalized[..slash];
                    if (!top.Equals(BackupsFolderName, StringComparison.OrdinalIgnoreCase))
                        topDirsToClear.Add(top);
                }
            }

            foreach (var top in topDirsToClear)
            {
                var existingDir = ZipSlipGuard.GetSafeExtractPath(serverDir, top);
                if (Directory.Exists(existingDir))
                    Directory.Delete(existingDir, recursive: true);
            }

            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Name))
                    continue;

                var dest = ZipSlipGuard.GetSafeExtractPath(serverDir, entry.FullName);
                EnsureNotProtectedSystemEntry(serverDir, dest);
                var parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrWhiteSpace(parent))
                    Directory.CreateDirectory(parent);
                entry.ExtractToFile(dest, overwrite: true);
            }
        }, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<LocalServerPlayerEntry>> ReadPlayersAsync(LocalHostedServerConfig config, CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<LocalServerPlayerEntry>>(() =>
        {
            var dir = GetServerDirectory(config);
            var map = new Dictionary<string, (string? Uuid, bool Op, bool Wl, bool Ban)>(StringComparer.OrdinalIgnoreCase);

            void Merge(string fileName, Action<string, string?> apply)
            {
                var p = Path.Combine(dir, fileName);
                if (!File.Exists(p)) return;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(p, Encoding.UTF8));
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var name = el.TryGetProperty("name", out var n) ? n.GetString() : null;
                        var uuid = el.TryGetProperty("uuid", out var u) ? u.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(name))
                            apply(name, uuid);
                    }
                }
                catch { /* ignore malformed json */ }
            }

            Merge("ops.json", (n, u) =>
            {
                map.TryGetValue(n, out var cur);
                map[n] = (u ?? cur.Uuid, true, cur.Wl, cur.Ban);
            });
            Merge("whitelist.json", (n, u) =>
            {
                map.TryGetValue(n, out var cur);
                map[n] = (u ?? cur.Uuid, cur.Op, true, cur.Ban);
            });
            Merge("banned-players.json", (n, u) =>
            {
                map.TryGetValue(n, out var cur);
                map[n] = (u ?? cur.Uuid, cur.Op, cur.Wl, true);
            });

            return map
                .Select(kv => new LocalServerPlayerEntry(kv.Key, kv.Value.Uuid, kv.Value.Op, kv.Value.Wl, kv.Value.Ban))
                .OrderByDescending(p => p.IsOp)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);
    }

    public async Task<ServerCoreSwitchPlan> AnalyzeCoreSwitchAsync(
        LocalHostedServerConfig config,
        LocalServerCoreType targetCore,
        string targetMcVersion,
        CancellationToken ct = default)
    {
        var serverDir = GetServerDirectory(config);
        var props = await ReadServerPropertiesAsync(config, ct).ConfigureAwait(false);
        var levelName = props.TryGetValue("level-name", out var ln) && !string.IsNullOrWhiteSpace(ln) ? ln.Trim() : "world";

        return await Task.Run(() =>
        {
            var conflicts = new List<ServerCoreSwitchConflict>();
            if (!Directory.Exists(serverDir))
                return new ServerCoreSwitchPlan(config.Core, config.MinecraftVersion, targetCore, targetMcVersion.Trim(), conflicts);

            var cleanTargetVer = targetMcVersion.Trim();
            var isCoreChange = config.Core != targetCore;
            var versionCmp = !string.IsNullOrWhiteSpace(config.MinecraftVersion) && !string.IsNullOrWhiteSpace(cleanTargetVer)
                ? SemanticVersionComparer.Compare(cleanTargetVer, config.MinecraftVersion)
                : 0;
            var isDowngrade = versionCmp < 0;
            var isVersionChange = versionCmp != 0;

            // Inspect latest.log to detect already-occurring startup crash signatures (e.g., world version mismatch)
            var latestLogPath = Path.Combine(serverDir, "logs", "latest.log");
            var logText = string.Empty;
            if (File.Exists(latestLogPath))
            {
                try
                {
                    var fi = new FileInfo(latestLogPath);
                    if (fi.Length <= 2 * 1024 * 1024)
                        logText = File.ReadAllText(latestLogPath, Encoding.UTF8);
                }
                catch { /* ignore */ }
            }

            var hasWorldLoadCrash =
                logText.Contains("No key dimensions", StringComparison.OrdinalIgnoreCase) ||
                logText.Contains("Failed to load datapacks", StringComparison.OrdinalIgnoreCase) ||
                logText.Contains("getLevelDataAndDimensions", StringComparison.OrdinalIgnoreCase) ||
                logText.Contains("Cannot downgrade world", StringComparison.OrdinalIgnoreCase);

            var hasModCrash =
                logText.Contains("Incompatible mods found", StringComparison.OrdinalIgnoreCase) ||
                logText.Contains("ModResolutionException", StringComparison.OrdinalIgnoreCase) ||
                logText.Contains("ModLoadingException", StringComparison.OrdinalIgnoreCase);

            var hasJavaVersionCrash =
                logText.Contains("UnsupportedClassVersionError", StringComparison.OrdinalIgnoreCase) ||
                logText.Contains("compiled by a more recent version of the Java Runtime", StringComparison.OrdinalIgnoreCase);

            // World downgrade / core mismatch / broken world check
            var worldDirs = new[] { levelName, $"{levelName}_nether", $"{levelName}_the_end" }
                .Select(n => Path.Combine(serverDir, n))
                .Where(Directory.Exists)
                .ToList();

            var sourceCaps = config.Core.GetCapabilities();
            var targetCaps = targetCore.GetCapabilities();

            if (worldDirs.Count > 0)
            {
                var worldSizeMb = worldDirs.Sum(CalculateDirectorySizeSafe) / (1024.0 * 1024.0);
                var worldSummary = string.Join(", ", worldDirs.Select(Path.GetFileName)) + $" ({worldSizeMb:0.#} МБ)";

                if (isDowngrade || hasWorldLoadCrash)
                {
                    conflicts.Add(new ServerCoreSwitchConflict(
                        ActionKind: ServerCoreFixActionKind.BackupAndResetWorld,
                        Severity: ServerCoreConflictSeverity.Critical,
                        TitleRu: "Несовместимый формат мира (сбросить мир с резервной копией)",
                        TitleEn: "Incompatible world format (backup & reset world)",
                        DescriptionRu: isDowngrade
                            ? $"Мир создан на более новой версии ({config.MinecraftVersion} → {cleanTargetVer}). Minecraft не умеет понижать версию мира — сервер упадёт при запуске. Перед удалением мир автоматически сохранится в ZIP-бэкап."
                            : "В логе последнего запуска обнаружена ошибка загрузки мира/датапаков (No key dimensions / DataFixer). Перед удалением мир автоматически сохранится в ZIP-бэкап.",
                        DescriptionEn: isDowngrade
                            ? $"World was created on a newer version ({config.MinecraftVersion} → {cleanTargetVer}). Minecraft cannot downgrade worlds and will crash on startup. A ZIP backup will be created automatically before resetting."
                            : "Latest server log shows a world/datapack load crash (No key dimensions / DataFixer). A ZIP backup will be created automatically before resetting.",
                        RecommendedByDefault: true,
                        AffectedSummary: worldSummary));
                }
                else if (isCoreChange && (sourceCaps.SupportsMods != targetCaps.SupportsMods))
                {
                    conflicts.Add(new ServerCoreSwitchConflict(
                        ActionKind: ServerCoreFixActionKind.BackupAndResetWorld,
                        Severity: ServerCoreConflictSeverity.Warning,
                        TitleRu: "Смена между модовым и плагинным/ванильным ядром (бэкап и сброс мира)",
                        TitleEn: "Switching between modded and plugin/vanilla core (backup & reset world)",
                        DescriptionRu: "Модовый мир может содержать кастомные блоки, биомы или измерения, из-за которых новое ядро не сможет загрузить карту. При необходимости мир можно сохранить в ZIP-бэкап и пересоздать.",
                        DescriptionEn: "Modded worlds may contain custom blocks, biomes, or dimensions that prevent the new core from loading. Optionally back up to ZIP and generate a fresh world.",
                        RecommendedByDefault: false,
                        AffectedSummary: worldSummary));
                }
            }

            // Leftover runtime caches/libraries from previous core
            var runtimeItems = new List<string>();
            foreach (var d in new[] { "cache", "versions", "libraries", ".arclight", ".fabric", ".quilt" })
            {
                if (Directory.Exists(Path.Combine(serverDir, d)))
                    runtimeItems.Add($"{d}/");
            }
            foreach (var f in new[] { "quilt-server-launch.jar", "run.bat", "run.sh", "user_jvm_args.txt" })
            {
                if (File.Exists(Path.Combine(serverDir, f)))
                    runtimeItems.Add(f);
            }
            if (runtimeItems.Count > 0 && (isCoreChange || isVersionChange || hasWorldLoadCrash))
            {
                conflicts.Add(new ServerCoreSwitchConflict(
                    ActionKind: ServerCoreFixActionKind.CleanOldCoreRuntime,
                    Severity: ServerCoreConflictSeverity.Warning,
                    TitleRu: "Очистить кэш и библиотеки старого ядра",
                    TitleEn: "Clean old core cache and runtime libraries",
                    DescriptionRu: "Удаляет временные библиотеки и загрузчики предыдущего ядра, чтобы избежать конфликтов классов при первом запуске нового ядра.",
                    DescriptionEn: "Removes leftover libraries and bootstrap caches from the previous core to prevent classloader conflicts.",
                    RecommendedByDefault: true,
                    AffectedSummary: string.Join(", ", runtimeItems)));
            }

            // Incompatible mods/
            var modsDir = Path.Combine(serverDir, "mods");
            if (Directory.Exists(modsDir))
            {
                var activeMods = Directory.EnumerateFiles(modsDir, "*.jar").ToList();
                var modLoaderChanged = !targetCaps.SupportsMods ||
                                       (sourceCaps.ModLoader.HasValue && sourceCaps.ModLoader != targetCaps.ModLoader);
                if (activeMods.Count > 0 && (modLoaderChanged || isVersionChange || hasModCrash))
                {
                    var critical = modLoaderChanged || hasModCrash;
                    conflicts.Add(new ServerCoreSwitchConflict(
                        ActionKind: ServerCoreFixActionKind.DisableIncompatibleMods,
                        Severity: critical ? ServerCoreConflictSeverity.Critical : ServerCoreConflictSeverity.Warning,
                        TitleRu: !targetCaps.SupportsMods
                            ? $"Отключить несовместимые моды ({activeMods.Count} шт.)"
                            : $"Отключить моды от прошлой версии/ядра ({activeMods.Count} шт.)",
                        TitleEn: !targetCaps.SupportsMods
                            ? $"Disable unsupported mods ({activeMods.Count})"
                            : $"Disable mods from previous core/version ({activeMods.Count})",
                        DescriptionRu: !targetCaps.SupportsMods
                            ? $"Ядро {targetCore} не поддерживает моды из папки mods/. Файлы будут безопасно переименованы в .jar.disabled."
                            : "Старые моды часто несовместимы с другим загрузчиком или версией Minecraft и вызывают краш при старте. Они будут безопасно отключены (.jar.disabled).",
                        DescriptionEn: !targetCaps.SupportsMods
                            ? $"{targetCore} does not support mods in mods/. Files will be safely renamed to .jar.disabled."
                            : "Existing mods are often incompatible with a different loader or MC version and crash startup. They will be safely disabled (.jar.disabled).",
                        RecommendedByDefault: critical,
                        AffectedSummary: $"mods/ ({activeMods.Count} .jar)"));
                }
            }

            // Incompatible plugins/
            var pluginsDir = Path.Combine(serverDir, "plugins");
            if (Directory.Exists(pluginsDir))
            {
                var activePlugins = Directory.EnumerateFiles(pluginsDir, "*.jar").ToList();
                if (activePlugins.Count > 0 && (!targetCaps.SupportsPlugins || isVersionChange))
                {
                    var critical = !targetCaps.SupportsPlugins;
                    conflicts.Add(new ServerCoreSwitchConflict(
                        ActionKind: ServerCoreFixActionKind.DisableIncompatiblePlugins,
                        Severity: critical ? ServerCoreConflictSeverity.Warning : ServerCoreConflictSeverity.Info,
                        TitleRu: !targetCaps.SupportsPlugins
                            ? $"Отключить плагины ({activePlugins.Count} шт. — не поддерживаются {targetCore})"
                            : $"Отключить плагины перед сменой версии ({activePlugins.Count} шт.)",
                        TitleEn: !targetCaps.SupportsPlugins
                            ? $"Disable plugins ({activePlugins.Count} — unsupported by {targetCore})"
                            : $"Disable plugins before version switch ({activePlugins.Count})",
                        DescriptionRu: "Плагины будут переименованы в .jar.disabled (без удаления конфигов), чтобы исключить ошибки запуска.",
                        DescriptionEn: "Plugins will be renamed to .jar.disabled (keeping their config folders) to prevent startup errors.",
                        RecommendedByDefault: critical,
                        AffectedSummary: $"plugins/ ({activePlugins.Count} .jar)"));
                }
            }

            // Datapacks inside world/datapacks
            var dpDir = Path.Combine(serverDir, levelName, "datapacks");
            if (Directory.Exists(dpDir))
            {
                var activeDps = Directory.EnumerateFiles(dpDir, "*.zip").ToList();
                if (activeDps.Count > 0 && (isVersionChange || hasWorldLoadCrash))
                {
                    conflicts.Add(new ServerCoreSwitchConflict(
                        ActionKind: ServerCoreFixActionKind.DisableDatapacks,
                        Severity: hasWorldLoadCrash ? ServerCoreConflictSeverity.Critical : ServerCoreConflictSeverity.Warning,
                        TitleRu: $"Отключить датапаки мира ({activeDps.Count} шт.)",
                        TitleEn: $"Disable world datapacks ({activeDps.Count})",
                        DescriptionRu: "Датапаки зависят от формата тегов и генерации конкретной версии Minecraft и могут блокировать загрузку сервера.",
                        DescriptionEn: "Datapacks depend on version-specific data formats and can block server startup after switching versions.",
                        RecommendedByDefault: isDowngrade || hasWorldLoadCrash,
                        AffectedSummary: $"{levelName}/datapacks/ ({activeDps.Count} .zip)"));
                }
            }

            // Java profile compatibility check
            var requiredJava = ResolveRequiredJavaMajor("auto", cleanTargetVer, targetCore);
            var currentJava = ResolveRequiredJavaMajor(config.JavaProfile, cleanTargetVer, targetCore);
            if ((!string.Equals(config.JavaProfile, "auto", StringComparison.OrdinalIgnoreCase) && currentJava != requiredJava) || hasJavaVersionCrash)
            {
                conflicts.Add(new ServerCoreSwitchConflict(
                    ActionKind: ServerCoreFixActionKind.ResetJavaToAuto,
                    Severity: ServerCoreConflictSeverity.Critical,
                    TitleRu: $"Переключить Java на «Авто» (рекомендуется Java {requiredJava})",
                    TitleEn: $"Switch Java runtime to Auto (recommended: Java {requiredJava})",
                    DescriptionRu: $"Для Minecraft {cleanTargetVer} требуется Java {requiredJava}. Автоподбор OpenJDK исключит ошибки UnsupportedClassVersionError.",
                    DescriptionEn: $"Minecraft {cleanTargetVer} requires Java {requiredJava}. Auto-selecting OpenJDK prevents UnsupportedClassVersionError.",
                    RecommendedByDefault: true,
                    AffectedSummary: $"Java {requiredJava}"));
            }

            // Optional cleanup of old core configs
            var coreConfigEntries = new List<string>();
            foreach (var cd in new[] { "config", "paper-config", "defaultconfigs", "mohist-config", "youer-config", "banner-config" })
            {
                if (Directory.Exists(Path.Combine(serverDir, cd))) coreConfigEntries.Add($"{cd}/");
            }
            foreach (var cf in new[] { "bukkit.yml", "spigot.yml", "paper.yml", "purpur.yml", "arclight.conf", "commands.yml", "permissions.yml" })
            {
                if (File.Exists(Path.Combine(serverDir, cf))) coreConfigEntries.Add(cf);
            }
            if (coreConfigEntries.Count > 0 && isCoreChange)
            {
                conflicts.Add(new ServerCoreSwitchConflict(
                    ActionKind: ServerCoreFixActionKind.CleanOldCoreConfigs,
                    Severity: ServerCoreConflictSeverity.Info,
                    TitleRu: "Удалить конфиги прошлого ядра (опционально)",
                    TitleEn: "Delete old core configs (optional)",
                    DescriptionRu: "Убирает оставшиеся файлы конфигурации предыдущего ядра. Полезно для полностью чистой установки.",
                    DescriptionEn: "Removes configuration files left by the previous core for a completely clean setup.",
                    RecommendedByDefault: false,
                    AffectedSummary: string.Join(", ", coreConfigEntries)));
            }

            return new ServerCoreSwitchPlan(config.Core, config.MinecraftVersion, targetCore, cleanTargetVer, conflicts);
        }, ct).ConfigureAwait(false);
    }

    public async Task ApplyConflictFixesAsync(
        LocalHostedServerConfig config,
        ServerCoreSwitchOptions options,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        if (IsRunning(config.Id))
            throw new InvalidOperationException("Остановите сервер перед исправлением конфликтов.");

        var serverDir = GetServerDirectory(config);
        if (!Directory.Exists(serverDir))
            return;

        await EnsureNoOrphanedServerLocksAsync(config, serverDir, ct).ConfigureAwait(false);

        var props = await ReadServerPropertiesAsync(config, ct).ConfigureAwait(false);
        var levelName = ResolveSafeWorldFolderName(props.TryGetValue("level-name", out var ln) ? ln : null);

        if (options.BackupAndResetWorld)
        {
            var worldDirs = new[] { levelName, $"{levelName}_nether", $"{levelName}_the_end" }
                .Select(n => ZipSlipGuard.GetSafeExtractPath(serverDir, n))
                .Where(Directory.Exists)
                .ToList();

            if (worldDirs.Count > 0)
            {
                var hasAnyWorldFiles = worldDirs.Any(wd =>
                    Directory.EnumerateFiles(wd, "*", SearchOption.AllDirectories)
                        .Any(f => !Path.GetFileName(f).Equals("session.lock", StringComparison.OrdinalIgnoreCase)));

                if (hasAnyWorldFiles)
                {
                    statusProgress?.Report("Создание резервной копии мира перед сбросом...");
                    await CreateWorldBackupAsync(config, ct).ConfigureAwait(false);
                }

                statusProgress?.Report("Сброс несовместимых папок мира...");
                await Task.Run(() =>
                {
                    foreach (var wd in worldDirs)
                    {
                        if (Directory.Exists(wd))
                            Directory.Delete(wd, recursive: true);
                    }
                }, ct).ConfigureAwait(false);
            }
        }

        if (options.CleanOldCoreRuntime)
        {
            statusProgress?.Report("Очистка кэша и библиотек старого ядра...");
            await CleanOldCoreRuntimeAsync(serverDir, ct).ConfigureAwait(false);
        }

        if (options.DisableIncompatibleMods)
        {
            statusProgress?.Report("Отключение несовместимых модов...");
            await DisableFilesInDirectoryAsync(Path.Combine(serverDir, "mods"), ".jar", ct).ConfigureAwait(false);
        }

        if (options.DisableIncompatiblePlugins)
        {
            statusProgress?.Report("Отключение плагинов...");
            await DisableFilesInDirectoryAsync(Path.Combine(serverDir, "plugins"), ".jar", ct).ConfigureAwait(false);
        }

        if (options.DisableDatapacks)
        {
            statusProgress?.Report("Отключение датапаков...");
            var dpDir = ZipSlipGuard.GetSafeExtractPath(serverDir, Path.Combine(levelName, "datapacks"));
            await DisableFilesInDirectoryAsync(dpDir, ".zip", ct).ConfigureAwait(false);
        }

        if (options.CleanOldCoreConfigs)
        {
            statusProgress?.Report("Очистка конфигов старого ядра...");
            await Task.Run(() =>
            {
                foreach (var cd in new[] { "config", "paper-config", "defaultconfigs", "mohist-config", "youer-config", "banner-config" })
                {
                    var cfgDir = Path.Combine(serverDir, cd);
                    if (Directory.Exists(cfgDir))
                    {
                        try { Directory.Delete(cfgDir, recursive: true); } catch { /* ignore */ }
                    }
                }
                foreach (var cf in new[] { "bukkit.yml", "spigot.yml", "paper.yml", "purpur.yml", "arclight.conf", "commands.yml", "permissions.yml" })
                {
                    var full = Path.Combine(serverDir, cf);
                    if (File.Exists(full))
                    {
                        try { File.Delete(full); } catch { /* ignore */ }
                    }
                }
            }, ct).ConfigureAwait(false);
        }

        if (options.ResetJavaToAuto && !string.Equals(config.JavaProfile, "auto", StringComparison.OrdinalIgnoreCase))
        {
            config.JavaProfile = "auto";
            await SaveServerConfigAsync(config, ct).ConfigureAwait(false);
        }
    }

    private static Task DisableFilesInDirectoryAsync(string dir, string ext, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, $"*{ext}"))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var dest = f + ".disabled";
                    if (File.Exists(dest)) File.Delete(dest);
                    File.Move(f, dest);
                }
                catch { /* ignore individual locked file */ }
            }
        }, ct);
    }

    private static Task CleanOldCoreRuntimeAsync(string serverDir, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            foreach (var d in new[] { "cache", "versions", "libraries", ".arclight", ".fabric", ".quilt" })
            {
                var full = Path.Combine(serverDir, d);
                if (Directory.Exists(full))
                {
                    try { Directory.Delete(full, recursive: true); } catch { /* ignore */ }
                }
            }
            foreach (var f in new[] { "quilt-server-launch.jar", "run.bat", "run.sh", "user_jvm_args.txt" })
            {
                var full = Path.Combine(serverDir, f);
                if (File.Exists(full))
                {
                    try { File.Delete(full); } catch { /* ignore */ }
                }
            }
            foreach (var forgeJar in Directory.EnumerateFiles(serverDir, "*forge*.jar"))
            {
                var name = Path.GetFileName(forgeJar);
                if (name.StartsWith(".wyden-", StringComparison.OrdinalIgnoreCase))
                    continue;
                try { File.Delete(forgeJar); } catch { /* ignore */ }
            }
        }, ct);
    }

    public async Task UpdateCoreVersionAsync(
        LocalHostedServerConfig config,
        LocalServerCoreType newCore,
        string newMcVersion,
        IProgress<string>? statusProgress = null,
        ServerCoreSwitchOptions? switchOptions = null,
        CancellationToken ct = default)
    {
        CancelPendingAutoRestart(config.Id);
        if (IsRunning(config.Id))
            throw new InvalidOperationException("Остановите сервер перед сменой ядра или версии.");

        var serverDir = GetServerDirectory(config);
        Directory.CreateDirectory(serverDir);

        // If an orphaned Java server process from a previous launcher session is still locking server.jar, stop it first
        await EnsureNoOrphanedServerLocksAsync(config, serverDir, ct).ConfigureAwait(false);

        // Stage changes on a copy so a failed download/install never corrupts the saved server metadata or wipes worlds/mods prematurely
        var staged = new LocalHostedServerConfig
        {
            Id = config.Id,
            Name = config.Name,
            FolderName = config.FolderName,
            Core = newCore,
            MinecraftVersion = newMcVersion.Trim(),
            CoreBuild = null,
            RamMb = config.RamMb,
            Port = config.Port,
            JvmArgs = config.JvmArgs,
            JavaProfile = switchOptions?.ResetJavaToAuto == true ? "auto" : config.JavaProfile,
            AutoRestartOnCrash = config.AutoRestartOnCrash,
            EulaAccepted = config.EulaAccepted,
            ServerJarFileName = "server.jar",
            UseArgFileLaunch = false,
            ArgFilePath = null,
            CreatedAt = config.CreatedAt,
            LastStartedAt = config.LastStartedAt
        };

        var cleanRuntimeBeforeInstaller = switchOptions?.CleanOldCoreRuntime == true &&
                                          newCore is LocalServerCoreType.Quilt or LocalServerCoreType.Forge or LocalServerCoreType.NeoForge;

        await DownloadAndInstallCoreAsync(
            staged,
            serverDir,
            statusProgress,
            ct,
            cleanRuntimeBeforeInstaller ? () => CleanOldCoreRuntimeAsync(serverDir, ct) : null).ConfigureAwait(false);

        if (switchOptions is not null)
        {
            var postOptions = cleanRuntimeBeforeInstaller
                ? switchOptions with { CleanOldCoreRuntime = false }
                : switchOptions;
            await ApplyConflictFixesAsync(config, postOptions, statusProgress, ct).ConfigureAwait(false);
        }

        config.Core = staged.Core;
        config.MinecraftVersion = staged.MinecraftVersion;
        config.CoreBuild = staged.CoreBuild;
        config.JavaProfile = staged.JavaProfile;
        config.ServerJarFileName = staged.ServerJarFileName;
        config.UseArgFileLaunch = staged.UseArgFileLaunch;
        config.ArgFilePath = staged.ArgFilePath;

        await SaveServerConfigAsync(config, ct).ConfigureAwait(false);
    }

    public async Task StopAllServersAsync()
    {
        var ids = _running.Keys.ToList();
        foreach (var id in ids)
        {
            try { await StopServerAsync(id, forceKill: false).ConfigureAwait(false); } catch { /* ignore */ }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        try { _serviceCts.Cancel(); } catch { /* ignore */ }
        foreach (var id in _autoRestartCts.Keys.ToList())
            CancelPendingAutoRestart(id);

        var handles = _running.Values.ToList();
        if (handles.Count == 0)
            return;

        foreach (var handle in handles)
        {
            handle.UserRequestedStop = true;
            try
            {
                if (!SafeHasExited(handle.Process))
                {
                    handle.Process.StandardInput.WriteLine("stop");
                    handle.Process.StandardInput.Flush();
                }
            }
            catch { /* ignore */ }
        }

        var deadline = DateTime.UtcNow.AddSeconds(4);
        foreach (var handle in handles)
        {
            try
            {
                var remainingMs = Math.Max(0, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                if (!SafeHasExited(handle.Process) && remainingMs > 0)
                    handle.Process.WaitForExit(remainingMs);
                if (!SafeHasExited(handle.Process))
                    handle.Process.Kill(entireProcessTree: true);
            }
            catch { /* ignore */ }
            finally
            {
                TryDeletePidFile(GetServerDirectory(handle.Config));
            }
        }
    }

    private async Task DownloadAndInstallCoreAsync(
        LocalHostedServerConfig config,
        string serverDir,
        IProgress<string>? statusProgress,
        CancellationToken ct,
        Func<Task>? beforeInstallerRunAsync = null)
    {
        var targetJar = Path.Combine(serverDir, "server.jar");
        using var client = _httpFactory.CreateClient("WyDen-ServerHost");
        client.Timeout = TimeSpan.FromMinutes(5);

        switch (config.Core)
        {
            case LocalServerCoreType.Paper:
            case LocalServerCoreType.Folia:
            {
                var slug = config.Core == LocalServerCoreType.Folia ? "folia" : "paper";
                var display = config.Core == LocalServerCoreType.Folia ? "Folia" : "Paper";
                statusProgress?.Report($"Поиск сборки {display} для Minecraft {config.MinecraftVersion}...");
                var buildsUrl = $"https://fill.papermc.io/v3/projects/{slug}/versions/{Uri.EscapeDataString(config.MinecraftVersion)}/builds";
                using var buildsResp = await client.GetAsync(buildsUrl, ct).ConfigureAwait(false);
                if (!buildsResp.IsSuccessStatusCode)
                    throw new InvalidOperationException($"{display} не имеет сборок для Minecraft {config.MinecraftVersion} (HTTP {(int)buildsResp.StatusCode}).");

                var buildsJson = await buildsResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var chosen = ParseLatestPaperFillBuild(buildsJson)
                    ?? throw new InvalidOperationException($"Сборки {display} для Minecraft {config.MinecraftVersion} не найдены.");

                statusProgress?.Report($"Скачивание {display} #{chosen.BuildNumber}...");
                await DownloadFileAsync(client, chosen.DownloadUrl, targetJar, expectedSha256: chosen.Sha256, ct: ct).ConfigureAwait(false);
                config.CoreBuild = $"#{chosen.BuildNumber}";
                config.ServerJarFileName = "server.jar";
                config.UseArgFileLaunch = false;
                break;
            }

            case LocalServerCoreType.Spigot:
            {
                statusProgress?.Report($"Поиск сборки Spigot для Minecraft {config.MinecraftVersion}...");
                var spigotBuilds = await FetchSpigotBuildsMapAsync(ct).ConfigureAwait(false);
                if (!spigotBuilds.TryGetValue(config.MinecraftVersion, out var chosen))
                    throw new InvalidOperationException($"Сборка Spigot для Minecraft {config.MinecraftVersion} не найдена.");

                statusProgress?.Report($"Скачивание Spigot {chosen.BuildLabel} ({config.MinecraftVersion})...");
                try
                {
                    await DownloadFileAsync(client, chosen.DownloadUrl, targetJar, expectedSha256: chosen.Sha256, ct: ct).ConfigureAwait(false);
                    config.CoreBuild = chosen.BuildLabel;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    // Automatic CDN fallback to GetBukkit (verified SHA-256) if primary MCJars mirror fails
                    var fallbackMap = await FetchSpigotGetBukkitMapAsync(ct).ConfigureAwait(false);
                    if (!fallbackMap.TryGetValue(config.MinecraftVersion, out var fallbackBuild) ||
                        string.Equals(fallbackBuild.DownloadUrl, chosen.DownloadUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        throw;
                    }

                    statusProgress?.Report($"Переключение на резервное зеркало Spigot ({config.MinecraftVersion})...");
                    await DownloadFileAsync(client, fallbackBuild.DownloadUrl, targetJar, expectedSha256: fallbackBuild.Sha256, ct: ct).ConfigureAwait(false);
                    config.CoreBuild = fallbackBuild.BuildLabel;
                }

                config.ServerJarFileName = "server.jar";
                config.UseArgFileLaunch = false;
                break;
            }

            case LocalServerCoreType.Mohist:
            case LocalServerCoreType.Youer:
            case LocalServerCoreType.Banner:
            {
                var (slug, display) = config.Core switch
                {
                    LocalServerCoreType.Youer => ("youer", "Youer"),
                    LocalServerCoreType.Banner => ("banner", "Banner"),
                    _ => ("mohist", "Mohist")
                };
                statusProgress?.Report($"Поиск сборки {display} для Minecraft {config.MinecraftVersion}...");
                var buildsMap = await FetchMohistFamilyBuildsMapAsync(slug, ct).ConfigureAwait(false);
                if (!buildsMap.TryGetValue(config.MinecraftVersion, out var chosen))
                    throw new InvalidOperationException($"Сборка {display} для Minecraft {config.MinecraftVersion} не найдена.");

                statusProgress?.Report($"Скачивание {display} {chosen.BuildLabel} ({config.MinecraftVersion})...");
                await DownloadFileAsync(client, chosen.DownloadUrl, targetJar, expectedSha256: chosen.Sha256, ct: ct).ConfigureAwait(false);
                config.CoreBuild = chosen.BuildLabel;
                config.ServerJarFileName = "server.jar";
                config.UseArgFileLaunch = false;
                break;
            }

            case LocalServerCoreType.ArclightForge:
            case LocalServerCoreType.ArclightNeoForge:
            case LocalServerCoreType.ArclightFabric:
            {
                var loaderKey = config.Core switch
                {
                    LocalServerCoreType.ArclightNeoForge => "neoforge",
                    LocalServerCoreType.ArclightFabric => "fabric",
                    _ => "forge"
                };
                statusProgress?.Report($"Поиск сборки Arclight ({loaderKey}) для Minecraft {config.MinecraftVersion}...");
                var buildsMap = await FetchArclightBuildsMapAsync(loaderKey, ct).ConfigureAwait(false);
                if (!buildsMap.TryGetValue(config.MinecraftVersion, out var chosen))
                    throw new InvalidOperationException($"Сборка Arclight ({loaderKey}) для Minecraft {config.MinecraftVersion} не найдена.");

                statusProgress?.Report($"Скачивание Arclight {chosen.BuildLabel} ({config.MinecraftVersion})...");
                await DownloadFileAsync(client, chosen.DownloadUrl, targetJar, expectedSha256: chosen.Sha256, ct: ct).ConfigureAwait(false);
                config.CoreBuild = chosen.BuildLabel;
                config.ServerJarFileName = "server.jar";
                config.UseArgFileLaunch = false;
                break;
            }

            case LocalServerCoreType.Purpur:
            {
                statusProgress?.Report($"Скачивание Purpur для Minecraft {config.MinecraftVersion}...");
                var dlUrl = $"https://api.purpurmc.org/v2/purpur/{Uri.EscapeDataString(config.MinecraftVersion)}/latest/download";
                using (var headResp = await client.GetAsync(dlUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!headResp.IsSuccessStatusCode)
                        throw new InvalidOperationException($"Purpur не имеет сборок для Minecraft {config.MinecraftVersion} (HTTP {(int)headResp.StatusCode}).");
                }
                await DownloadFileAsync(client, dlUrl, targetJar, ct: ct).ConfigureAwait(false);
                config.CoreBuild = "latest";
                config.ServerJarFileName = "server.jar";
                config.UseArgFileLaunch = false;
                break;
            }

            case LocalServerCoreType.Fabric:
            {
                statusProgress?.Report($"Поиск Fabric Server для Minecraft {config.MinecraftVersion}...");
                var loaders = await _modLoaderService.GetAvailableVersionsAsync(ModLoaderType.Fabric, config.MinecraftVersion, includeUnstable: false, ct).ConfigureAwait(false);
                var loaderVer = loaders.FirstOrDefault()?.Version
                    ?? throw new InvalidOperationException($"Fabric Loader для Minecraft {config.MinecraftVersion} не найден.");

                var instJson = await client.GetStringAsync("https://meta.fabricmc.net/v2/versions/installer", ct).ConfigureAwait(false);
                using var instDoc = JsonDocument.Parse(instJson);
                var installerVer = instDoc.RootElement[0].GetProperty("version").GetString() ?? "1.0.1";

                var dlUrl = $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(config.MinecraftVersion)}/{Uri.EscapeDataString(loaderVer)}/{Uri.EscapeDataString(installerVer)}/server/jar";
                statusProgress?.Report($"Скачивание Fabric Server {loaderVer}...");
                await DownloadFileAsync(client, dlUrl, targetJar, ct: ct).ConfigureAwait(false);
                config.CoreBuild = loaderVer;
                config.ServerJarFileName = "server.jar";
                config.UseArgFileLaunch = false;
                break;
            }

            case LocalServerCoreType.Quilt:
            {
                statusProgress?.Report($"Поиск Quilt Server для Minecraft {config.MinecraftVersion}...");
                var loaders = await _modLoaderService.GetAvailableVersionsAsync(ModLoaderType.Quilt, config.MinecraftVersion, includeUnstable: false, ct).ConfigureAwait(false);
                var loaderVer = loaders.FirstOrDefault()?.Version
                    ?? throw new InvalidOperationException($"Quilt Loader для Minecraft {config.MinecraftVersion} не найден.");

                var instJson = await client.GetStringAsync("https://meta.quiltmc.org/v3/versions/installer", ct).ConfigureAwait(false);
                using var instDoc = JsonDocument.Parse(instJson);
                string? installerUrl = null;
                string? bestInstVer = null;
                if (instDoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in instDoc.RootElement.EnumerateArray())
                    {
                        var ver = el.TryGetProperty("version", out var vp) ? vp.GetString() : null;
                        var url = el.TryGetProperty("url", out var up) ? up.GetString() : null;
                        if (string.IsNullOrWhiteSpace(ver) || string.IsNullOrWhiteSpace(url)) continue;
                        if (bestInstVer is null || SemanticVersionComparer.Compare(ver, bestInstVer) > 0)
                        {
                            bestInstVer = ver;
                            installerUrl = url;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(installerUrl))
                    throw new InvalidOperationException("Не удалось найти установщик Quilt Server в Quilt Meta.");

                var installerPath = Path.Combine(serverDir, ".wyden-quilt-installer.jar");
                statusProgress?.Report($"Скачивание установщика Quilt {bestInstVer}...");
                await DownloadFileAsync(client, installerUrl, installerPath, ct: ct).ConfigureAwait(false);

                try
                {
                    // Quilt Installer 0.15+ requires Java 17+ even when installing older MC 1.14.4-1.17.1 servers.
                    var installerJavaMajor = Math.Max(17, ResolveRequiredJavaMajor(config.JavaProfile, config.MinecraftVersion));
                    var java = await _javaManager.EnsureJavaMajorVersionAsync(installerJavaMajor, null, ct).ConfigureAwait(false);
                    if (beforeInstallerRunAsync is not null)
                        await beforeInstallerRunAsync().ConfigureAwait(false);
                    var consoleJava = ResolveConsoleJavaExe(java.ExecutablePath);
                    string? launchJar = null;
                    string lastDiagnostic = string.Empty;

                    for (var attempt = 1; attempt <= 2; attempt++)
                    {
                        statusProgress?.Report(attempt == 1
                            ? $"Установка серверных библиотек Quilt {loaderVer}..."
                            : $"Повторная установка библиотек Quilt {loaderVer} (попытка 2/2)...");

                        var psi = new ProcessStartInfo
                        {
                            FileName = consoleJava,
                            WorkingDirectory = serverDir,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true
                        };
                        psi.ArgumentList.Add("-Djava.net.preferIPv4Stack=true");
                        psi.ArgumentList.Add("-jar");
                        psi.ArgumentList.Add(installerPath);
                        psi.ArgumentList.Add("install");
                        psi.ArgumentList.Add("server");
                        psi.ArgumentList.Add(config.MinecraftVersion);
                        psi.ArgumentList.Add(loaderVer);
                        psi.ArgumentList.Add("--download-server");
                        psi.ArgumentList.Add($"--install-dir={serverDir}");

                        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить установщик Quilt Server.");
                        using var cancelKill = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ } });
                        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
                        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
                        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                        var stdout = await stdoutTask.ConfigureAwait(false);
                        var stderr = await stderrTask.ConfigureAwait(false);

                        // Quilt Installer can print CompletionException to stderr yet still exit with code 0;
                        // always verify the actual launch JAR exists and capture real error diagnostics.
                        launchJar = File.Exists(Path.Combine(serverDir, "quilt-server-launch.jar"))
                            ? "quilt-server-launch.jar"
                            : Directory.EnumerateFiles(serverDir, "*quilt*launch*.jar").Select(Path.GetFileName).FirstOrDefault();

                        if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(launchJar))
                            break;

                        lastDiagnostic = ExtractInstallerErrorSummary(stderr, stdout, proc.ExitCode);
                        if (attempt < 2)
                            await Task.Delay(1500, ct).ConfigureAwait(false);
                    }

                    if (string.IsNullOrWhiteSpace(launchJar))
                    {
                        var suffix = string.IsNullOrWhiteSpace(lastDiagnostic) ? string.Empty : $" ({lastDiagnostic})";
                        throw new InvalidOperationException($"Не удалось установить Quilt Server {loaderVer}: файл quilt-server-launch.jar не создан{suffix}");
                    }

                    config.CoreBuild = loaderVer;
                    config.ServerJarFileName = launchJar;
                    config.UseArgFileLaunch = false;
                    config.ArgFilePath = null;
                }
                finally
                {
                    if (File.Exists(installerPath))
                    {
                        try { File.Delete(installerPath); } catch { /* ignore */ }
                    }
                }
                break;
            }

            case LocalServerCoreType.Vanilla:
            {
                statusProgress?.Report($"Поиск официального Vanilla Server {config.MinecraftVersion}...");
                var versionJsonPath = await _versionCatalog.EnsureVersionJsonAsync(config.MinecraftVersion, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(versionJsonPath, Encoding.UTF8, ct).ConfigureAwait(false));
                if (!doc.RootElement.TryGetProperty("downloads", out var dls) ||
                    !dls.TryGetProperty("server", out var srv) ||
                    !srv.TryGetProperty("url", out var urlEl))
                {
                    throw new InvalidOperationException($"Для версии Minecraft {config.MinecraftVersion} отсутствует официальный серверный JAR.");
                }

                var dlUrl = urlEl.GetString()!;
                var sha1 = srv.TryGetProperty("sha1", out var s1) ? s1.GetString() : null;
                statusProgress?.Report($"Скачивание Vanilla Server {config.MinecraftVersion}...");
                await DownloadFileAsync(client, dlUrl, targetJar, expectedSha1: sha1, ct: ct).ConfigureAwait(false);
                config.CoreBuild = config.MinecraftVersion;
                config.ServerJarFileName = "server.jar";
                config.UseArgFileLaunch = false;
                break;
            }

            case LocalServerCoreType.NeoForge:
            case LocalServerCoreType.Forge:
            {
                var loaderType = config.Core == LocalServerCoreType.NeoForge ? ModLoaderType.NeoForge : ModLoaderType.Forge;
                statusProgress?.Report($"Поиск установщика {config.Core} для {config.MinecraftVersion}...");
                var versions = await _modLoaderService.GetAvailableVersionsAsync(loaderType, config.MinecraftVersion, includeUnstable: true, ct).ConfigureAwait(false);
                var chosen = versions.FirstOrDefault(v => v.IsStable) ?? versions.FirstOrDefault()
                    ?? throw new InvalidOperationException($"Нет доступных сборок {config.Core} для Minecraft {config.MinecraftVersion}.");

                string installerUrl;
                string? fallbackInstallerUrl = null;
                if (config.Core == LocalServerCoreType.NeoForge)
                {
                    if (string.Equals(config.MinecraftVersion, "1.20.1", StringComparison.OrdinalIgnoreCase))
                    {
                        var nfCoord = chosen.Version.StartsWith("1.20.1-", StringComparison.OrdinalIgnoreCase)
                            ? chosen.Version
                            : $"1.20.1-{chosen.Version}";
                        installerUrl = $"https://maven.neoforged.net/releases/net/neoforged/forge/{nfCoord}/forge-{nfCoord}-installer.jar";
                    }
                    else
                    {
                        installerUrl = $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{chosen.Version}/neoforge-{chosen.Version}-installer.jar";
                    }
                }
                else
                {
                    installerUrl = $"https://maven.minecraftforge.net/net/minecraftforge/forge/{config.MinecraftVersion}-{chosen.Version}/forge-{config.MinecraftVersion}-{chosen.Version}-installer.jar";
                    fallbackInstallerUrl = $"https://maven.minecraftforge.net/net/minecraftforge/forge/{config.MinecraftVersion}-{chosen.Version}-{config.MinecraftVersion}/forge-{config.MinecraftVersion}-{chosen.Version}-{config.MinecraftVersion}-installer.jar";
                }

                var installerPath = Path.Combine(serverDir, ".wyden-installer.jar");
                statusProgress?.Report($"Скачивание установщика {config.Core} {chosen.Version}...");
                try
                {
                    await DownloadFileAsync(client, installerUrl, installerPath, ct: ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (fallbackInstallerUrl is not null && ex is HttpRequestException or IOException)
                {
                    await DownloadFileAsync(client, fallbackInstallerUrl, installerPath, ct: ct).ConfigureAwait(false);
                }

                try
                {
                    var javaMajor = ResolveRequiredJavaMajor(config.JavaProfile, config.MinecraftVersion);
                    var java = await _javaManager.EnsureJavaMajorVersionAsync(javaMajor, null, ct).ConfigureAwait(false);
                    if (beforeInstallerRunAsync is not null)
                        await beforeInstallerRunAsync().ConfigureAwait(false);
                    statusProgress?.Report($"Установка серверных библиотек {config.Core}...");

                    var psi = new ProcessStartInfo
                    {
                        FileName = ResolveConsoleJavaExe(java.ExecutablePath),
                        WorkingDirectory = serverDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    psi.ArgumentList.Add("-Djava.net.preferIPv4Stack=true");
                    psi.ArgumentList.Add("-jar");
                    psi.ArgumentList.Add(installerPath);
                    psi.ArgumentList.Add("--installServer");

                    using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить установщик сервера.");
                    using var cancelKill = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ } });
                    var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
                    var stderrTask = proc.StandardError.ReadToEndAsync(ct);
                    await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                    await stdoutTask.ConfigureAwait(false);
                    var stderr = await stderrTask.ConfigureAwait(false);
                    if (proc.ExitCode != 0)
                        throw new InvalidOperationException($"Установщик {config.Core} завершился с кодом {proc.ExitCode}: {stderr.Trim()}");

                    var allWinArgs = Directory.EnumerateFiles(serverDir, "win_args.txt", SearchOption.AllDirectories)
                        .OrderByDescending(f => f.Contains(chosen.Version, StringComparison.OrdinalIgnoreCase))
                        .ThenByDescending(File.GetLastWriteTimeUtc)
                        .ToList();
                    var winArgs = allWinArgs.FirstOrDefault();
                    if (winArgs is not null)
                    {
                        config.UseArgFileLaunch = true;
                        config.ArgFilePath = Path.GetRelativePath(serverDir, winArgs);
                    }
                    else
                    {
                        var forgeJar = Directory.EnumerateFiles(serverDir, "*forge*.jar")
                            .Where(f => !f.EndsWith("installer.jar", StringComparison.OrdinalIgnoreCase))
                            .OrderByDescending(f => Path.GetFileName(f).Contains(chosen.Version, StringComparison.OrdinalIgnoreCase))
                            .ThenByDescending(File.GetLastWriteTimeUtc)
                            .FirstOrDefault();
                        if (forgeJar is null)
                            throw new InvalidOperationException($"После установки {config.Core} не найден файл запуска сервера.");
                        config.UseArgFileLaunch = false;
                        config.ServerJarFileName = Path.GetFileName(forgeJar);
                    }

                    config.CoreBuild = chosen.Version;
                }
                finally
                {
                    if (File.Exists(installerPath))
                    {
                        try { File.Delete(installerPath); } catch { /* ignore */ }
                    }
                }
                break;
            }
        }
    }

    private void HandleProcessExited(string serverId, RunningServerHandle handle)
    {
        var exitCode = 0;
        try { exitCode = handle.Process.ExitCode; } catch { /* ignore */ }

        _running.TryRemove(new KeyValuePair<string, RunningServerHandle>(serverId, handle));
        try { handle.Process.Dispose(); } catch { /* ignore */ }
        TryDeletePidFile(GetServerDirectory(handle.Config));

        var unexpectedCrash = !handle.UserRequestedStop && exitCode != 0;
        LogReceived?.Invoke(this, new LocalServerLogEventArgs(
            serverId,
            DateTimeOffset.Now,
            unexpectedCrash
                ? $"[Wyden] Сервер завершился аварийно (код {exitCode})."
                : $"[Wyden] Сервер остановлен (код {exitCode}).",
            isError: unexpectedCrash));

        StateChanged?.Invoke(this, new LocalServerStateChangedEventArgs(serverId, isRunning: false, exitCode: exitCode));

        if (!_disposed && unexpectedCrash && handle.Config.AutoRestartOnCrash)
        {
            var history = _crashHistoryByServerId.GetOrAdd(serverId, _ => new Queue<DateTime>());
            bool shouldRestart;
            lock (history)
            {
                var now = DateTime.UtcNow;
                while (history.Count > 0 && (now - history.Peek()).TotalMinutes > 5)
                    history.Dequeue();

                shouldRestart = history.Count < 3;
                if (shouldRestart)
                    history.Enqueue(now);
            }

            if (shouldRestart)
            {
                CancelPendingAutoRestart(serverId);
                var restartCts = CancellationTokenSource.CreateLinkedTokenSource(_serviceCts.Token);
                _autoRestartCts[serverId] = restartCts;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(2500, restartCts.Token).ConfigureAwait(false);
                        if (_disposed || restartCts.IsCancellationRequested) return;
                        await StartServerAsync(serverId, null, restartCts.Token).ConfigureAwait(false);
                    }
                    catch { /* ignore cancellation or restart failure */ }
                    finally
                    {
                        _autoRestartCts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(serverId, restartCts));
                        restartCts.Dispose();
                    }
                });
            }
            else
            {
                LogReceived?.Invoke(this, new LocalServerLogEventArgs(
                    serverId,
                    DateTimeOffset.Now,
                    "[Wyden] Автоперезапуск приостановлен: 3 аварийных завершения за 5 минут (защита от crash-loop).",
                    isError: true));
            }
        }
    }

    private async Task<LocalHostedServerConfig?> ResolveConfigAsync(string serverId, CancellationToken ct)
    {
        if (_configs.TryGetValue(serverId, out var cached))
            return cached;

        var all = await ListServersAsync(ct).ConfigureAwait(false);
        return all.FirstOrDefault(s => s.Id == serverId);
    }

    private string GetExtensionsFolder(LocalHostedServerConfig config)
    {
        var sub = config.Core.GetCapabilities().SupportsPlugins ? "plugins" : "mods";
        return Path.Combine(GetServerDirectory(config), sub);
    }

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private string ResolveUniqueFolderName(string rawName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(rawName.Length);
        foreach (var ch in rawName.Trim())
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        var baseName = sb.ToString().Trim().Trim('.');
        if (string.IsNullOrWhiteSpace(baseName) || WindowsReservedNames.Contains(baseName))
            baseName = "LocalServer";

        var candidate = baseName;
        var suffix = 2;
        while (Directory.Exists(Path.Combine(ServersRootDir, candidate)))
        {
            candidate = $"{baseName} ({suffix})";
            suffix++;
        }
        return candidate;
    }

    private async Task DownloadFileAsync(
        HttpClient client,
        string url,
        string destinationPath,
        string? expectedSha256 = null,
        string? expectedSha1 = null,
        CancellationToken ct = default)
    {
        // Route through DownloadManager when available so server cores benefit from 4-6 parallel HTTP Range streams, stall timeouts, and retries
        if (_downloadManager is not null)
        {
            var dlTmp = $"{destinationPath}.{Guid.NewGuid():N}.dl";
            try
            {
                await _downloadManager.DownloadFileAsync(new DownloadTaskItem
                {
                    Title = Path.GetFileName(destinationPath),
                    Url = url,
                    DestinationPath = dlTmp,
                    ExpectedSha256 = expectedSha256,
                    ExpectedSha1 = expectedSha1
                }, null, ct).ConfigureAwait(false);

                await ReplaceFileWithRetryAsync(dlTmp, destinationPath, ct).ConfigureAwait(false);
                return;
            }
            finally
            {
                if (File.Exists(dlTmp))
                {
                    try { File.Delete(dlTmp); } catch { /* ignore */ }
                }
            }
        }

        var tmp = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using (var net = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true))
            {
                await net.CopyToAsync(fs, ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                await using var check = File.OpenRead(tmp);
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(check, ct).ConfigureAwait(false));
                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Контрольная сумма SHA-256 ядра сервера не совпала.");
            }
            else if (!string.IsNullOrWhiteSpace(expectedSha1))
            {
                await using var check = File.OpenRead(tmp);
                var actual = Convert.ToHexString(await SHA1.HashDataAsync(check, ct).ConfigureAwait(false));
                if (!string.Equals(actual, expectedSha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Контрольная сумма SHA-1 ядра сервера не совпала.");
            }

            await ReplaceFileWithRetryAsync(tmp, destinationPath, ct).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { /* ignore */ }
            }
        }
    }

    private static async Task ReplaceFileWithRetryAsync(string sourceTmpPath, string destinationPath, CancellationToken ct)
    {
        Exception? lastEx = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(destinationPath))
                {
                    var attrs = File.GetAttributes(destinationPath);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(destinationPath, attrs & ~FileAttributes.ReadOnly);
                }

                File.Move(sourceTmpPath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                lastEx = ex;
                // On the first failure, check if an orphaned Java process holds a lock on this exact file
                if (attempt == 1 && TryKillLockingJavaProcesses(destinationPath))
                {
                    await Task.Delay(350, ct).ConfigureAwait(false);
                    continue;
                }

                if (attempt < 4)
                    await Task.Delay(150 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }

        var fileName = Path.GetFileName(destinationPath);
        throw new IOException(
            $"Нет доступа к файлу «{fileName}» — он занят другим процессом (вероятно, фоновый процесс Java от прошлого запуска сервера). Закройте процесс java.exe в диспетчере задач и повторите попытку.",
            lastEx);
    }

    private static void TryWritePidFile(string serverDir, Process process)
    {
        try
        {
            var pidPath = Path.Combine(serverDir, ServerPidFileName);
            var startTicks = process.StartTime.ToFileTimeUtc();
            File.WriteAllText(pidPath, $"{process.Id}|{startTicks}", Encoding.ASCII);
        }
        catch { /* non-fatal */ }
    }

    private static void TryDeletePidFile(string serverDir)
    {
        try
        {
            var pidPath = Path.Combine(serverDir, ServerPidFileName);
            if (File.Exists(pidPath))
                File.Delete(pidPath);
        }
        catch { /* non-fatal */ }
    }

    private static async Task EnsureNoOrphanedServerLocksAsync(LocalHostedServerConfig config, string serverDir, CancellationToken ct)
    {
        // Check persisted .wyden-server.pid from a previous launcher session
        var pidPath = Path.Combine(serverDir, ServerPidFileName);
        if (File.Exists(pidPath))
        {
            try
            {
                var raw = (await File.ReadAllTextAsync(pidPath, Encoding.ASCII, ct).ConfigureAwait(false)).Trim();
                var parts = raw.Split('|');
                if (parts.Length >= 1 && int.TryParse(parts[0], out var pid) && pid > 0)
                {
                    using var proc = Process.GetProcessById(pid);
                    var startMatches = parts.Length < 2 ||
                                       !long.TryParse(parts[1], out var expectedTicks) ||
                                       proc.StartTime.ToFileTimeUtc() == expectedTicks;
                    if (startMatches && !proc.HasExited &&
                        proc.ProcessName.StartsWith("java", StringComparison.OrdinalIgnoreCase))
                    {
                        proc.Kill(entireProcessTree: true);
                        await Task.Run(() => proc.WaitForExit(3000), ct).ConfigureAwait(false);
                    }
                }
            }
            catch { /* already exited or inaccessible */ }
            finally
            {
                TryDeletePidFile(serverDir);
            }
        }

        // Also detect legacy/untracked orphaned java.exe holding a lock specifically on this server's JAR
        var candidateJars = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(serverDir, "server.jar")
        };
        if (!string.IsNullOrWhiteSpace(config.ServerJarFileName))
            candidateJars.Add(Path.Combine(serverDir, config.ServerJarFileName));

        var killedAny = false;
        foreach (var jar in candidateJars)
        {
            if (File.Exists(jar) && TryKillLockingJavaProcesses(jar))
                killedAny = true;
        }

        if (killedAny)
            await Task.Delay(350, ct).ConfigureAwait(false);
    }

    private static bool TryKillLockingJavaProcesses(string filePath)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(filePath))
            return false;

        var pids = GetLockingProcessIdsWindows(filePath);
        if (pids.Count == 0)
            return false;

        var killed = false;
        foreach (var pid in pids)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!proc.HasExited && proc.ProcessName.StartsWith("java", StringComparison.OrdinalIgnoreCase))
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                    killed = true;
                }
            }
            catch { /* ignore */ }
        }

        return killed;
    }

    private static List<int> GetLockingProcessIdsWindows(string filePath)
    {
        var result = new List<int>();
        var sessionKey = Guid.NewGuid().ToString("N");
        if (RmStartSession(out var handle, 0, sessionKey) != 0)
            return result;

        try
        {
            string[] resources = [Path.GetFullPath(filePath)];
            if (RmRegisterResources(handle, (uint)resources.Length, resources, 0, null, 0, null) != 0)
                return result;

            uint pnProcInfoNeeded = 0;
            uint pnProcInfo = 0;
            uint lpdwRebootReasons = 0;
            var res = RmGetList(handle, out pnProcInfoNeeded, ref pnProcInfo, null, ref lpdwRebootReasons);
            if (res == 234 /* ERROR_MORE_DATA */ && pnProcInfoNeeded > 0)
            {
                var processInfo = new RM_PROCESS_INFO[pnProcInfoNeeded];
                pnProcInfo = pnProcInfoNeeded;
                if (RmGetList(handle, out pnProcInfoNeeded, ref pnProcInfo, processInfo, ref lpdwRebootReasons) == 0)
                {
                    for (var i = 0; i < pnProcInfo; i++)
                        result.Add(processInfo[i].Process.dwProcessId);
                }
            }
        }
        catch { /* non-fatal */ }
        finally
        {
            try { RmEndSession(handle); } catch { /* ignore */ }
        }

        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[] rgsFilenames,
        uint nApplications,
        RM_UNIQUE_PROCESS[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
        ref uint lpdwRebootReasons);

    private static async Task WriteEulaAsync(string serverDir, bool accepted, CancellationToken ct)
    {
        var path = Path.Combine(serverDir, "eula.txt");
        var text = $"# Accepted via Wyden Local Server Host ({DateTime.UtcNow:O})\neula={(accepted ? "true" : "false")}\n";
        await File.WriteAllTextAsync(path, text, new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    public static (int BuildNumber, string DownloadUrl, string? Sha256)? ParseLatestPaperFillBuild(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return null;

            JsonElement? stableBest = null;
            JsonElement? anyBest = null;

            foreach (var b in doc.RootElement.EnumerateArray())
            {
                if (!b.TryGetProperty("downloads", out var dls) || dls.ValueKind != JsonValueKind.Object)
                    continue;

                anyBest ??= b;
                var channel = b.TryGetProperty("channel", out var ch) ? ch.GetString() : null;
                if (string.Equals(channel, "STABLE", StringComparison.OrdinalIgnoreCase))
                {
                    stableBest = b;
                    break;
                }
            }

            var target = stableBest ?? anyBest;
            if (target is null)
                return null;

            var buildId = target.Value.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : 0;
            var downloads = target.Value.GetProperty("downloads");
            JsonElement dlEntry;
            if (!downloads.TryGetProperty("server:default", out dlEntry))
            {
                using var enumerator = downloads.EnumerateObject();
                if (!enumerator.MoveNext())
                    return null;
                dlEntry = enumerator.Current.Value;
            }

            var url = dlEntry.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(url))
                return null;

            string? sha256 = null;
            if (dlEntry.TryGetProperty("checksums", out var cs) && cs.TryGetProperty("sha256", out var s256))
                sha256 = s256.GetString();

            return (buildId, url, sha256);
        }
        catch
        {
            return null;
        }
    }

    public static int ResolveRequiredJavaMajor(string javaProfile, string mcVersion, LocalServerCoreType? core = null)
    {
        if (!string.IsNullOrWhiteSpace(javaProfile))
        {
            if (javaProfile.Contains("25", StringComparison.Ordinal)) return 25;
            if (javaProfile.Contains("21", StringComparison.Ordinal)) return 21;
            if (javaProfile.Contains("17", StringComparison.Ordinal)) return 17;
            if (javaProfile.Contains("16", StringComparison.Ordinal)) return 16;
            if (javaProfile.Contains("11", StringComparison.Ordinal)) return 11;
            if (javaProfile.Equals("8", StringComparison.Ordinal) ||
                javaProfile.Contains("Java 8", StringComparison.OrdinalIgnoreCase))
            {
                return 8;
            }
        }

        // Mohist 1.16.5 bytecode targets Java 11 (class file version 55.0) and fails to launch on Java 8
        if (core == LocalServerCoreType.Mohist &&
            SemanticVersionComparer.Compare(mcVersion, "1.16") >= 0 &&
            SemanticVersionComparer.Compare(mcVersion, "1.17") < 0)
        {
            return 11;
        }

        // Auto-select by Minecraft version:
        // MC 26.x+ -> Java 25; 1.20.5.1.21.x -> Java 21; 1.18.1.20.4 -> Java 17; 1.17.1.17.1 -> Java 16; <=1.16.5 -> Java 8
        if (SemanticVersionComparer.Compare(mcVersion, "26.0") >= 0) return 25;
        if (SemanticVersionComparer.Compare(mcVersion, "1.20.5") >= 0) return 21;
        if (SemanticVersionComparer.Compare(mcVersion, "1.18") >= 0) return 17;
        if (SemanticVersionComparer.Compare(mcVersion, "1.17") >= 0) return 16;
        return 8;
    }

    private static string ResolveConsoleJavaExe(string executablePath)
    {
        if (executablePath.EndsWith("javaw.exe", StringComparison.OrdinalIgnoreCase))
        {
            var javaSibling = Path.Combine(Path.GetDirectoryName(executablePath)!, "java.exe");
            if (File.Exists(javaSibling))
                return javaSibling;
        }
        return executablePath;
    }

    private static IEnumerable<string> SplitArgs(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            yield break;

        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var ch in raw)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
            yield return current.ToString();
    }

    private static string ExtractInstallerErrorSummary(string? stderr, string? stdout, int exitCode)
    {
        var combined = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        if (!string.IsNullOrWhiteSpace(combined))
        {
            var lines = combined
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var causedBy = lines.LastOrDefault(l => l.StartsWith("Caused by:", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(causedBy))
                return causedBy.Length > 180 ? causedBy[..180] : causedBy;

            var errorLine = lines.LastOrDefault(l =>
                l.Contains("Exception", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("requires Java", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(errorLine))
                return errorLine.Length > 180 ? errorLine[..180] : errorLine;

            var last = lines.LastOrDefault();
            if (!string.IsNullOrWhiteSpace(last))
                return last.Length > 180 ? last[..180] : last;
        }

        return exitCode != 0 ? $"код выхода {exitCode}" : string.Empty;
    }

    private static long CalculateDirectorySizeSafe(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            long sum = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { sum += new FileInfo(f).Length; } catch { /* ignore */ }
            }
            return sum;
        }
        catch
        {
            return 0;
        }
    }
}
