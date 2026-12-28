using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Catalog;

public sealed class ModrinthCatalogProvider : IModPlatformClient
{
    private const string ApiBase = "https://api.modrinth.com/v2";
    private const int MaxCachedSearches = 48;
    private static readonly TimeSpan SearchCacheTtl = TimeSpan.FromSeconds(90);

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, ModSearchResult Result)> _searchCache = new(StringComparer.Ordinal);

    public ModrinthCatalogProvider(IHttpClientFactoryService httpFactory)
    {
        _httpFactory = httpFactory;
    }

    public ModPlatform Platform => ModPlatform.Modrinth;
    public bool IsConfigured => true;

    public async Task<ModSearchResult> SearchAsync(ModSearchQuery query, CancellationToken ct = default)
    {
        var facets = new List<string[]>
        {
            new[] { $"project_type:{MapProjectType(query.ContentType)}" }
        };

        if (!string.IsNullOrWhiteSpace(query.MinecraftVersion))
            facets.Add([$"versions:{query.MinecraftVersion}"]);

        if (query.ContentType == ModContentType.Plugin)
        {
            var pluginSlugs = query.PluginLoaders is { Count: > 0 }
                ? query.PluginLoaders.Select(s => $"categories:{s}").ToArray()
                : ["categories:paper", "categories:purpur", "categories:spigot", "categories:bukkit", "categories:folia"];
            facets.Add(pluginSlugs);
        }
        else if (query.ContentType is ModContentType.Mod or ModContentType.Modpack &&
                 query.LoaderType is { } loader && loader != ModLoaderType.Vanilla)
        {
            if (loader == ModLoaderType.Quilt && query.ContentType == ModContentType.Mod)
                facets.Add(["categories:quilt", "categories:fabric"]);
            else
                facets.Add([$"categories:{MapLoaderSlug(loader)}"]);
        }

        if (!string.IsNullOrWhiteSpace(query.Category))
            facets.Add([$"categories:{query.Category}"]);

        switch (query.Environment)
        {
            case ModEnvironmentFilter.Client:
                facets.Add(["client_side:required", "client_side:optional"]);
                break;
            case ModEnvironmentFilter.Server:
                facets.Add(["server_side:required", "server_side:optional"]);
                break;
            case ModEnvironmentFilter.ClientAndServer:
                facets.Add(["client_side:required"]);
                facets.Add(["server_side:required"]);
                break;
        }

        if (query.OpenSourceOnly)
            facets.Add(["open_source:true"]);

        var index = query.SortBy.ToLowerInvariant() switch
        {
            "relevance" => "relevance",
            "newest" => "newest",
            "updated" => "updated",
            "follows" => "follows",
            _ => "downloads"
        };

        var facetsJson = JsonSerializer.Serialize(facets);
        var sb = new StringBuilder($"{ApiBase}/search?");
        if (!string.IsNullOrWhiteSpace(query.Query))
            sb.Append("query=").Append(Uri.EscapeDataString(query.Query.Trim())).Append('&');
        sb.Append("facets=").Append(Uri.EscapeDataString(facetsJson));
        sb.Append("&index=").Append(index);
        sb.Append("&offset=").Append(Math.Max(0, query.Offset));
        sb.Append("&limit=").Append(Math.Clamp(query.Limit, 1, 100));

        var requestUrl = sb.ToString();
        var now = DateTimeOffset.UtcNow;
        if (_searchCache.TryGetValue(requestUrl, out var cached) && cached.ExpiresAt > now)
            return cached.Result;

        using var client = _httpFactory.CreateClient("Wyden-Modrinth");
        using var resp = await client.GetAsync(requestUrl, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var totalHits = root.TryGetProperty("total_hits", out var th) ? th.GetInt32() : 0;
        var hits = new List<ModSearchHit>();

        if (root.TryGetProperty("hits", out var hitsEl) && hitsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in hitsEl.EnumerateArray())
            {
                var id = GetStr(h, "project_id") ?? string.Empty;
                var slug = GetStr(h, "slug") ?? id;
                var title = GetStr(h, "title") ?? slug;
                var desc = GetStr(h, "description") ?? string.Empty;
                var icon = GetStr(h, "icon_url");
                var downloads = h.TryGetProperty("downloads", out var dl) && dl.ValueKind == JsonValueKind.Number ? dl.GetInt64() : 0;
                var author = GetStr(h, "author");
                var ptype = query.ContentType == ModContentType.DataPack
                    ? ModContentType.DataPack
                    : ParseProjectType(GetStr(h, "project_type"), query.ContentType);

                var cats = new List<string>();
                if (h.TryGetProperty("categories", out var catsEl) && catsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in catsEl.EnumerateArray())
                    {
                        var cs = c.GetString();
                        if (!string.IsNullOrWhiteSpace(cs)) cats.Add(cs);
                    }
                }

                var sectionUrl = MapWebSection(ptype);
                hits.Add(new ModSearchHit(
                    Platform: ModPlatform.Modrinth,
                    ProjectId: id,
                    Slug: slug,
                    Title: title,
                    Summary: desc,
                    IconUrl: icon,
                    Downloads: downloads,
                    Categories: cats,
                    ContentType: ptype,
                    Author: author,
                    ProjectUrl: $"https://modrinth.com/{sectionUrl}/{slug}",
                    AllowDistribution: true));
            }
        }

        var searchResult = new ModSearchResult(hits, totalHits);
        if (_searchCache.Count >= MaxCachedSearches)
        {
            var expiredKeys = _searchCache.Where(kv => kv.Value.ExpiresAt <= now).Select(kv => kv.Key).ToList();
            foreach (var k in expiredKeys)
                _searchCache.TryRemove(k, out _);
            if (_searchCache.Count >= MaxCachedSearches)
                _searchCache.Clear();
        }
        _searchCache[requestUrl] = (now.Add(SearchCacheTtl), searchResult);
        return searchResult;
    }

    public async Task<ModSearchHit?> GetProjectAsync(string projectId, CancellationToken ct = default)
    {
        var map = await GetProjectsBatchAsync([projectId], ct).ConfigureAwait(false);
        return map.TryGetValue(projectId, out var hit) ? hit : null;
    }

    public async Task<IReadOnlyDictionary<string, ModSearchHit>> GetProjectsBatchAsync(IEnumerable<string> projectIds, CancellationToken ct = default)
    {
        var uniqueIds = projectIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new Dictionary<string, ModSearchHit>(StringComparer.OrdinalIgnoreCase);
        if (uniqueIds.Count == 0)
            return result;

        using var client = _httpFactory.CreateClient("Wyden-Modrinth");

        foreach (var chunk in uniqueIds.Chunk(80))
        {
            var idsJson = JsonSerializer.Serialize(chunk);
            var url = $"{ApiBase}/projects?ids={Uri.EscapeDataString(idsJson)}";
            using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                continue;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var p in doc.RootElement.EnumerateArray())
            {
                var id = GetStr(p, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;

                var slug = GetStr(p, "slug") ?? id;
                var title = GetStr(p, "title") ?? slug;
                var desc = GetStr(p, "description") ?? string.Empty;
                var icon = GetStr(p, "icon_url");
                var downloads = p.TryGetProperty("downloads", out var dl) && dl.ValueKind == JsonValueKind.Number ? dl.GetInt64() : 0;
                var ptype = ParseProjectType(GetStr(p, "project_type"), ModContentType.Mod);

                var cats = new List<string>();
                if (p.TryGetProperty("categories", out var catsEl) && catsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in catsEl.EnumerateArray())
                    {
                        var cs = c.GetString();
                        if (!string.IsNullOrWhiteSpace(cs)) cats.Add(cs);
                    }
                }

                result[id] = new ModSearchHit(
                    Platform: ModPlatform.Modrinth,
                    ProjectId: id,
                    Slug: slug,
                    Title: title,
                    Summary: desc,
                    IconUrl: icon,
                    Downloads: downloads,
                    Categories: cats,
                    ContentType: ptype,
                    ProjectUrl: $"https://modrinth.com/{MapWebSection(ptype)}/{slug}",
                    AllowDistribution: true);
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<ModVersionFile>> GetVersionsAsync(
        string projectId,
        string? minecraftVersion,
        ModLoaderType? loaderType,
        ModContentType contentType = ModContentType.Mod,
        CancellationToken ct = default,
        IReadOnlyList<string>? pluginLoaders = null)
    {
        var queryParts = new List<string>();

        if (!string.IsNullOrWhiteSpace(minecraftVersion))
            queryParts.Add("game_versions=" + Uri.EscapeDataString(JsonSerializer.Serialize(new[] { minecraftVersion })));

        if (contentType == ModContentType.DataPack)
        {
            queryParts.Add("loaders=" + Uri.EscapeDataString(JsonSerializer.Serialize(new[] { "datapack" })));
        }
        else if (contentType == ModContentType.Plugin)
        {
            var loadersToUse = pluginLoaders is { Count: > 0 }
                ? pluginLoaders
                : ["paper", "purpur", "spigot", "bukkit", "folia"];
            queryParts.Add("loaders=" + Uri.EscapeDataString(JsonSerializer.Serialize(loadersToUse)));
        }
        else if (contentType is ModContentType.Mod or ModContentType.Modpack &&
                 loaderType is { } loader && loader != ModLoaderType.Vanilla)
        {
            var loaderSlugs = loader == ModLoaderType.Quilt && contentType == ModContentType.Mod
                ? new[] { "quilt", "fabric" }
                : new[] { MapLoaderSlug(loader) };
            queryParts.Add("loaders=" + Uri.EscapeDataString(JsonSerializer.Serialize(loaderSlugs)));
        }

        var url = $"{ApiBase}/project/{Uri.EscapeDataString(projectId)}/version";
        if (queryParts.Count > 0)
            url += "?" + string.Join('&', queryParts);

        using var client = _httpFactory.CreateClient("Wyden-Modrinth");
        using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return [];

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ModVersionFile>();
        foreach (var v in doc.RootElement.EnumerateArray())
        {
            var parsed = ParseVersionElement(v, projectId);
            if (parsed is not null)
                list.Add(parsed);
        }

        return list;
    }

    public async Task<ModVersionFile?> GetVersionByIdAsync(string versionId, CancellationToken ct = default)
    {
        using var client = _httpFactory.CreateClient("Wyden-Modrinth");
        using var resp = await client.GetAsync($"{ApiBase}/version/{Uri.EscapeDataString(versionId)}", ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var pid = GetStr(doc.RootElement, "project_id") ?? string.Empty;
        return ParseVersionElement(doc.RootElement, pid);
    }

    public async Task<ModVersionFile?> LookupVersionBySha1Async(string? sha1, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sha1))
            return null;

        try
        {
            using var client = _httpFactory.CreateClient("Wyden-Modrinth");
            using var resp = await client.GetAsync(
                $"{ApiBase}/version_file/{Uri.EscapeDataString(sha1.Trim())}?algorithm=sha1",
                ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var pid = GetStr(doc.RootElement, "project_id") ?? string.Empty;
            return ParseVersionElement(doc.RootElement, pid);
        }
        catch
        {
            return null;
        }
    }

    public async Task<IReadOnlyDictionary<string, ModVersionFile>> LookupVersionsBySha512Async(
        IEnumerable<string> sha512Hashes,
        CancellationToken ct = default)
    {
        var hashes = sha512Hashes.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var map = new Dictionary<string, ModVersionFile>(StringComparer.OrdinalIgnoreCase);
        if (hashes.Count == 0)
            return map;

        using var client = _httpFactory.CreateClient("Wyden-Modrinth");
        var payload = JsonSerializer.Serialize(new { hashes, algorithm = "sha512" });
        using var resp = await client.PostAsync(
            $"{ApiBase}/version_files",
            new StringContent(payload, Encoding.UTF8, "application/json"),
            ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
            return map;

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return map;

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            var pid = GetStr(prop.Value, "project_id") ?? string.Empty;
            var parsed = ParseVersionElement(prop.Value, pid);
            if (parsed is not null)
                map[prop.Name] = parsed;
        }

        return map;
    }

    public async Task<IReadOnlyDictionary<string, ModVersionFile>> CheckUpdatesBySha512Async(
        IEnumerable<string> sha512Hashes,
        string minecraftVersion,
        ModLoaderType loaderType,
        CancellationToken ct = default)
    {
        var hashes = sha512Hashes.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var map = new Dictionary<string, ModVersionFile>(StringComparer.OrdinalIgnoreCase);
        if (hashes.Count == 0)
            return map;

        var loaders = loaderType switch
        {
            ModLoaderType.Vanilla => new[] { "minecraft" },
            ModLoaderType.Quilt => new[] { "quilt", "fabric" },
            _ => new[] { MapLoaderSlug(loaderType) }
        };

        using var client = _httpFactory.CreateClient("Wyden-Modrinth");
        var payload = JsonSerializer.Serialize(new
        {
            hashes,
            algorithm = "sha512",
            loaders,
            game_versions = new[] { minecraftVersion }
        });

        using var resp = await client.PostAsync(
            $"{ApiBase}/version_files/update",
            new StringContent(payload, Encoding.UTF8, "application/json"),
            ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
            return map;

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return map;

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            var pid = GetStr(prop.Value, "project_id") ?? string.Empty;
            var parsed = ParseVersionElement(prop.Value, pid);
            if (parsed is not null)
                map[prop.Name] = parsed;
        }

        return map;
    }

    private static ModVersionFile? ParseVersionElement(JsonElement v, string fallbackProjectId)
    {
        var versionId = GetStr(v, "id");
        if (string.IsNullOrWhiteSpace(versionId))
            return null;

        var projectId = GetStr(v, "project_id") ?? fallbackProjectId;
        var versionNumber = GetStr(v, "version_number") ?? versionId;
        var name = GetStr(v, "name") ?? versionNumber;
        var published = DateTimeOffset.TryParse(GetStr(v, "date_published"), out var dt) ? dt : DateTimeOffset.UtcNow;

        if (!v.TryGetProperty("files", out var filesEl) || filesEl.ValueKind != JsonValueKind.Array || filesEl.GetArrayLength() == 0)
            return null;

        JsonElement primaryFile = filesEl[0];
        foreach (var f in filesEl.EnumerateArray())
        {
            if (f.TryGetProperty("primary", out var pr) && pr.ValueKind == JsonValueKind.True)
            {
                primaryFile = f;
                break;
            }
        }

        var fileName = GetStr(primaryFile, "filename") ?? $"{projectId}-{versionNumber}.jar";
        var downloadUrl = GetStr(primaryFile, "url");
        var size = primaryFile.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0;

        string? sha1 = null;
        string? sha512 = null;
        if (primaryFile.TryGetProperty("hashes", out var hashesEl) && hashesEl.ValueKind == JsonValueKind.Object)
        {
            sha1 = GetStr(hashesEl, "sha1");
            sha512 = GetStr(hashesEl, "sha512");
        }

        var gameVersions = new List<string>();
        if (v.TryGetProperty("game_versions", out var gvEl) && gvEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in gvEl.EnumerateArray())
            {
                var gs = g.GetString();
                if (!string.IsNullOrWhiteSpace(gs)) gameVersions.Add(gs);
            }
        }

        var loaders = new List<ModLoaderType>();
        if (v.TryGetProperty("loaders", out var ldEl) && ldEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in ldEl.EnumerateArray())
            {
                if (TryParseLoader(l.GetString(), out var parsedLoader))
                    loaders.Add(parsedLoader);
            }
        }

        var deps = new List<ModDependencyRef>();
        if (v.TryGetProperty("dependencies", out var depEl) && depEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in depEl.EnumerateArray())
            {
                var depProjId = GetStr(d, "project_id") ?? string.Empty;
                var depVerId = GetStr(d, "version_id");
                var depTypeStr = GetStr(d, "dependency_type") ?? "optional";
                if (string.IsNullOrWhiteSpace(depProjId) && string.IsNullOrWhiteSpace(depVerId))
                    continue;

                var depType = depTypeStr.ToLowerInvariant() switch
                {
                    "required" => ModDependencyType.Required,
                    "incompatible" => ModDependencyType.Incompatible,
                    "embedded" => ModDependencyType.Embedded,
                    _ => ModDependencyType.Optional
                };

                deps.Add(new ModDependencyRef
                {
                    ProjectId = depProjId,
                    VersionId = depVerId,
                    DependencyType = depType
                });
            }
        }

        var versionType = (GetStr(v, "version_type") ?? "release").ToLowerInvariant();

        return new ModVersionFile(
            Platform: ModPlatform.Modrinth,
            ProjectId: projectId,
            VersionId: versionId,
            VersionNumber: versionNumber,
            DisplayName: name,
            FileName: fileName,
            DownloadUrl: downloadUrl,
            FileSize: size,
            Sha1: sha1,
            Sha512: sha512,
            GameVersions: gameVersions,
            Loaders: loaders,
            Dependencies: deps,
            PublishedAt: published,
            AllowDistribution: true,
            ManualDownloadPageUrl: $"https://modrinth.com/project/{projectId}/version/{versionId}",
            VersionType: versionType);
    }

    private static string MapProjectType(ModContentType type) => type switch
    {
        ModContentType.Modpack => "modpack",
        ModContentType.ResourcePack => "resourcepack",
        ModContentType.ShaderPack => "shader",
        ModContentType.DataPack => "datapack",
        ModContentType.Plugin => "plugin",
        _ => "mod"
    };

    private static string MapWebSection(ModContentType type) => type switch
    {
        ModContentType.Modpack => "modpack",
        ModContentType.ResourcePack => "resourcepack",
        ModContentType.ShaderPack => "shader",
        ModContentType.DataPack => "datapack",
        ModContentType.Plugin => "plugin",
        _ => "mod"
    };

    private static ModContentType ParseProjectType(string? raw, ModContentType fallback) => raw?.ToLowerInvariant() switch
    {
        "mod" => ModContentType.Mod,
        "modpack" => ModContentType.Modpack,
        "resourcepack" => ModContentType.ResourcePack,
        "shader" => ModContentType.ShaderPack,
        "datapack" => ModContentType.DataPack,
        "plugin" => ModContentType.Plugin,
        _ => fallback
    };

    private static string MapLoaderSlug(ModLoaderType loader) => loader switch
    {
        ModLoaderType.Fabric => "fabric",
        ModLoaderType.Quilt => "quilt",
        ModLoaderType.Forge => "forge",
        ModLoaderType.NeoForge => "neoforge",
        _ => "minecraft"
    };

    private static bool TryParseLoader(string? slug, out ModLoaderType loader)
    {
        switch (slug?.ToLowerInvariant())
        {
            case "fabric": loader = ModLoaderType.Fabric; return true;
            case "quilt": loader = ModLoaderType.Quilt; return true;
            case "forge": loader = ModLoaderType.Forge; return true;
            case "neoforge": loader = ModLoaderType.NeoForge; return true;
            default: loader = ModLoaderType.Vanilla; return false;
        }
    }

    private static string? GetStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
