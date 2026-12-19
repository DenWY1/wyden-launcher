using System.Text.Json;
using System.Xml.Linq;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Loaders;

public sealed class ForgeModLoaderInstaller : IModLoaderInstaller
{
    private const string ForgeMavenBase = "https://maven.minecraftforge.net/";
    private const string PromotionsUrl = "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json";
    private const string MavenMetadataUrl = "https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml";

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly IPathService _pathService;
    private readonly IDownloadManager _downloadManager;
    private readonly ForgeInstallerProcessor _processor;

    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private Dictionary<string, string> _promotions = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _allMavenVersions = [];

    public ForgeModLoaderInstaller(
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

    public ModLoaderType LoaderType => ModLoaderType.Forge;

    public async Task<IReadOnlySet<string>?> GetSupportedMinecraftVersionsAsync(CancellationToken ct = default)
    {
        try
        {
            await EnsureMetadataCachedAsync(ct).ConfigureAwait(false);
            if (_allMavenVersions.Count == 0 && _promotions.Count == 0)
                return null;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mv in _allMavenVersions)
            {
                var dash = mv.IndexOf('-');
                if (dash > 0)
                    set.Add(mv[..dash]);
            }

            foreach (var key in _promotions.Keys)
            {
                if (key.EndsWith("-recommended", StringComparison.OrdinalIgnoreCase))
                    set.Add(key[..^"-recommended".Length]);
                else if (key.EndsWith("-latest", StringComparison.OrdinalIgnoreCase))
                    set.Add(key[..^"-latest".Length]);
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

        await EnsureMetadataCachedAsync(ct).ConfigureAwait(false);

        _promotions.TryGetValue($"{minecraftVersion}-recommended", out var recommendedVer);
        _promotions.TryGetValue($"{minecraftVersion}-latest", out var latestVer);

        var prefix = $"{minecraftVersion}-";
        var matched = new List<ModLoaderVersionInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Maven metadata XML lists versions newest-first (or oldest-first depending on mirror) — inspect order via promotions/version compare
        var rawMatches = _allMavenVersions
            .Where(v => v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(v => v[prefix.Length..])
            .Where(shortVer => !string.IsNullOrWhiteSpace(shortVer))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(ParseSortableVersion)
            .ToList();

        // Fallback to promotions if maven-metadata.xml failed to fetch
        if (rawMatches.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(latestVer)) rawMatches.Add(latestVer);
            if (!string.IsNullOrWhiteSpace(recommendedVer) &&
                !string.Equals(recommendedVer, latestVer, StringComparison.OrdinalIgnoreCase))
            {
                rawMatches.Add(recommendedVer);
            }
        }

        foreach (var shortVer in rawMatches)
        {
            // Strip trailing legacy -<mcVersion> suffix for clean display, but keep exact comparison
            var displayVer = StripTrailingMcSuffix(shortVer, minecraftVersion);
            if (!seen.Add(displayVer)) continue;

            var isRecommended = !string.IsNullOrWhiteSpace(recommendedVer) &&
                                string.Equals(displayVer, recommendedVer, StringComparison.OrdinalIgnoreCase);
            var isLatest = !string.IsNullOrWhiteSpace(latestVer) &&
                           string.Equals(displayVer, latestVer, StringComparison.OrdinalIgnoreCase);

            string? badge = isRecommended ? "Recommended" : (isLatest ? "Latest" : null);
            matched.Add(new ModLoaderVersionInfo(displayVer, isRecommended, minecraftVersion, badge));
        }

        return matched;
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
        progress?.Report(new ModLoaderInstallProgress("Подбор версии Forge...", 5, mcVersion));

        var resolvedShortVersion = await ResolveLoaderVersionAsync(mcVersion, requestedLoaderVersion, ct).ConfigureAwait(false);
        var fullMavenVersion = ResolveFullMavenCoordinateVersion(mcVersion, resolvedShortVersion);

        var expectedProfileId = $"{mcVersion}-forge-{resolvedShortVersion}";
        if (_processor.IsProfileAlreadyInstalled(expectedProfileId, out var existingJsonPath))
        {
            logCallback?.Invoke($"Профиль Forge {expectedProfileId} уже установлен.");
            progress?.Report(new ModLoaderInstallProgress("Forge готов", 100, resolvedShortVersion));
            return new ModLoaderInstallResult(expectedProfileId, existingJsonPath, resolvedShortVersion);
        }

        var installerUrl = $"{ForgeMavenBase}net/minecraftforge/forge/{fullMavenVersion}/forge-{fullMavenVersion}-installer.jar";
        var installersDir = Path.Combine(_pathService.CacheDirectory, "installers");
        Directory.CreateDirectory(installersDir);
        var installerJarPath = Path.Combine(installersDir, $"forge-{fullMavenVersion}-installer.jar");

        logCallback?.Invoke($"Загрузка установщика Forge {fullMavenVersion}...");
        await _downloadManager.DownloadFileAsync(new DownloadTaskItem
        {
            Title = $"Forge {fullMavenVersion} Installer",
            Url = installerUrl,
            DestinationPath = installerJarPath
        }, new Progress<double>(p =>
            progress?.Report(new ModLoaderInstallProgress("Загрузка установщика Forge...", 5 + p * 0.15, $"{p:0}%"))),
            ct).ConfigureAwait(false);

        return await _processor.ExecuteInstallerAsync(
            installerJarPath,
            resolvedShortVersion,
            minecraftClientJarPath,
            javaExecutablePath,
            ForgeMavenBase,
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
            var trimmed = requested.Trim();
            var mcPrefix = $"{mcVersion}-";
            return trimmed.StartsWith(mcPrefix, StringComparison.OrdinalIgnoreCase)
                ? trimmed[mcPrefix.Length..]
                : trimmed;
        }

        var versions = await GetAvailableVersionsAsync(mcVersion, ct).ConfigureAwait(false);
        if (versions.Count == 0)
            throw new InvalidOperationException($"Для Minecraft {mcVersion} нет доступных сборок Minecraft Forge.");

        if (string.Equals(requested, "stable", StringComparison.OrdinalIgnoreCase))
            return (versions.FirstOrDefault(v => v.IsStable) ?? versions[0]).Version;

        return versions[0].Version;
    }

    private string ResolveFullMavenCoordinateVersion(string mcVersion, string shortVersion)
    {
        var exactPrefix = $"{mcVersion}-{shortVersion}";
        // Check exact match in maven-metadata first (important for 1.7.10-10.13.4.1614-1.7.10 etc.)
        var exact = _allMavenVersions.FirstOrDefault(v => string.Equals(v, exactPrefix, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        var legacyWithSuffix = _allMavenVersions.FirstOrDefault(v =>
            v.StartsWith(exactPrefix + "-", StringComparison.OrdinalIgnoreCase));
        return legacyWithSuffix ?? exactPrefix;
    }

    private async Task EnsureMetadataCachedAsync(CancellationToken ct)
    {
        if ((_promotions.Count > 0 || _allMavenVersions.Count > 0) &&
            DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromMinutes(15))
        {
            return;
        }

        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if ((_promotions.Count > 0 || _allMavenVersions.Count > 0) &&
                DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromMinutes(15))
            {
                return;
            }

            using var client = _httpFactory.CreateClient("Wyden-ForgeMaven");
            client.Timeout = TimeSpan.FromSeconds(18);

            var promoTask = FetchPromotionsAsync(client, ct);
            var mavenTask = FetchMavenMetadataAsync(client, ct);
            await Task.WhenAll(promoTask, mavenTask).ConfigureAwait(false);

            _promotions = await promoTask.ConfigureAwait(false);
            _allMavenVersions = await mavenTask.ConfigureAwait(false);
            _cachedAt = DateTimeOffset.UtcNow;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private static async Task<Dictionary<string, string>> FetchPromotionsAsync(HttpClient client, CancellationToken ct)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var resp = await client.GetAsync(PromotionsUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return dict;
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("promos", out var promos) && promos.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in promos.EnumerateObject())
                {
                    var val = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(val))
                        dict[prop.Name] = val;
                }
            }
        }
        catch
        {
            // Graceful fallback
        }

        return dict;
    }

    private static async Task<List<string>> FetchMavenMetadataAsync(HttpClient client, CancellationToken ct)
    {
        var list = new List<string>();
        try
        {
            using var resp = await client.GetAsync(MavenMetadataUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return list;
            var xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var xdoc = XDocument.Parse(xml);
            foreach (var el in xdoc.Descendants("version"))
            {
                var v = el.Value.Trim();
                if (!string.IsNullOrWhiteSpace(v))
                    list.Add(v);
            }
        }
        catch
        {
            // Graceful fallback to promotions_slim.json
        }

        return list;
    }

    private static string StripTrailingMcSuffix(string shortVer, string mcVersion)
    {
        var suffix = $"-{mcVersion}";
        return shortVer.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? shortVer[..^suffix.Length]
            : shortVer;
    }

    private static Version ParseSortableVersion(string raw)
    {
        var clean = raw.Split('-', ' ')[0];
        var parts = clean.Split('.');
        var nums = new int[4];
        for (var i = 0; i < Math.Min(4, parts.Length); i++)
            int.TryParse(parts[i], out nums[i]);
        return new Version(nums[0], nums[1], nums[2], nums[3]);
    }
}
