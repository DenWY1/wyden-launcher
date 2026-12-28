using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Catalog;

public sealed class CurseForgeCatalogProvider : IModPlatformClient, IDisposable
{
    public const string ApiBase = "https://api.curseforge.com/v1";
    public const string UserAgentValue = "WyDenLauncher/0.2.0";
    private const int MinecraftGameId = 432;
    private static readonly Lock LogFileLock = new();

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly ISettingsStore _settingsStore;
    private readonly ISecretProtector _secretProtector;
    private readonly IPathService _pathService;
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, ModSearchResult Result)> _searchCache = new(StringComparer.Ordinal);

    public CurseForgeCatalogProvider(
        IHttpClientFactoryService httpFactory,
        ISettingsStore settingsStore,
        ISecretProtector secretProtector,
        IPathService pathService)
    {
        _httpFactory = httpFactory;
        _settingsStore = settingsStore;
        _secretProtector = secretProtector;
        _pathService = pathService;
        _settingsStore.SettingsChanged += OnSettingsChanged;
    }

    public ModPlatform Platform => ModPlatform.CurseForge;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ResolveApiKey());

    public void Dispose()
    {
        _settingsStore.SettingsChanged -= OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, LauncherSettings settings)
    {
        _searchCache.Clear();
    }

    public IReadOnlyDictionary<string, string>? GetDownloadHeaders()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = UserAgentValue
        };

        var key = ResolveApiKey();
        if (!string.IsNullOrWhiteSpace(key))
            headers["x-api-key"] = key;

        return headers;
    }

    public async Task<ModSearchResult> SearchAsync(ModSearchQuery query, CancellationToken ct = default)
    {
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new ModSearchResult(
                [],
                0,
                "CurseForge: не указан API-ключ");
        }

        var sortField = query.SortBy.ToLowerInvariant() switch
        {
            "relevance" => 1, // Featured / Relevance
            "follows" => 2,   // Popularity
            "updated" => 3,   // LastUpdated
            "newest" => 11,   // ReleasedDate
            _ => 6            // TotalDownloads
        };

        var requestedLimit = Math.Clamp(query.Limit, 1, 100);
        if (requestedLimit > 50)
        {
            var first = await SearchSinglePageAsync(apiKey, query with { Limit = 50 }, sortField, ct).ConfigureAwait(false);
            if (first.Hits.Count < 50 || first.TotalHits <= query.Offset + 50 || !string.IsNullOrWhiteSpace(first.WarningMessage))
                return first;

            var second = await SearchSinglePageAsync(
                apiKey,
                query with { Offset = query.Offset + 50, Limit = requestedLimit - 50 },
                sortField,
                ct).ConfigureAwait(false);

            var merged = new List<ModSearchHit>(first.Hits.Count + second.Hits.Count);
            merged.AddRange(first.Hits);
            merged.AddRange(second.Hits);
            return new ModSearchResult(merged, Math.Max(first.TotalHits, second.TotalHits), first.WarningMessage ?? second.WarningMessage);
        }

        return await SearchSinglePageAsync(apiKey, query with { Limit = requestedLimit }, sortField, ct).ConfigureAwait(false);
    }

    private sealed record SearchHttpOutcome(ModSearchResult Result, int StatusCode, string? ErrorBodySnippet, HttpResponseMessage? FailedResponse);

    private async Task<ModSearchResult> SearchSinglePageAsync(string apiKey, ModSearchQuery query, int sortField, CancellationToken ct)
    {
        var outcome = await SearchSinglePageCoreAsync(apiKey, query, sortField, bypassCache: false, ct).ConfigureAwait(false);
        outcome.FailedResponse?.Dispose();

        // Quilt runs Fabric mods too; if Quilt-tagged results do not fill the page, backfill with Fabric hits.
        if (query.ContentType == ModContentType.Mod &&
            query.LoaderType == ModLoaderType.Quilt &&
            string.IsNullOrWhiteSpace(outcome.Result.WarningMessage) &&
            outcome.Result.Hits.Count < query.Limit)
        {
            var fabricOutcome = await SearchSinglePageCoreAsync(
                apiKey,
                query with { LoaderType = ModLoaderType.Fabric },
                sortField,
                bypassCache: false,
                ct).ConfigureAwait(false);
            fabricOutcome.FailedResponse?.Dispose();

            if (fabricOutcome.Result.Hits.Count > 0)
            {
                var seen = new HashSet<string>(outcome.Result.Hits.Select(h => h.ProjectId), StringComparer.OrdinalIgnoreCase);
                var merged = new List<ModSearchHit>(outcome.Result.Hits);
                foreach (var hit in fabricOutcome.Result.Hits)
                {
                    if (merged.Count >= query.Limit)
                        break;
                    if (seen.Add(hit.ProjectId))
                        merged.Add(hit);
                }

                return new ModSearchResult(merged, Math.Max(outcome.Result.TotalHits, fabricOutcome.Result.TotalHits));
            }
        }

        return outcome.Result;
    }

    private async Task<SearchHttpOutcome> SearchSinglePageCoreAsync(
        string apiKey,
        ModSearchQuery query,
        int sortField,
        bool bypassCache,
        CancellationToken ct)
    {
        var sb = new StringBuilder($"{ApiBase}/mods/search?gameId={MinecraftGameId}");
        sb.Append("&classId=").Append(MapClassId(query.ContentType));
        sb.Append("&sortField=").Append(sortField);
        sb.Append("&sortOrder=desc");
        sb.Append("&index=").Append(Math.Max(0, query.Offset));
        sb.Append("&pageSize=").Append(Math.Clamp(query.Limit, 1, 50));

        if (!string.IsNullOrWhiteSpace(query.Query))
            sb.Append("&searchFilter=").Append(Uri.EscapeDataString(query.Query.Trim()));

        if (!string.IsNullOrWhiteSpace(query.MinecraftVersion))
            sb.Append("&gameVersion=").Append(Uri.EscapeDataString(query.MinecraftVersion));

        if (query.ContentType == ModContentType.Mod &&
            query.LoaderType is { } loader && TryMapLoaderType(loader, out var cfLoader))
        {
            sb.Append("&modLoaderType=").Append(cfLoader);
        }

        if (query.ContentType == ModContentType.Mod &&
            !string.IsNullOrWhiteSpace(query.Category) &&
            TryMapCurseForgeCategoryId(query.Category, out var cfCategoryId))
        {
            sb.Append("&categoryId=").Append(cfCategoryId);
        }

        // Direct numeric CurseForge Project ID lookup (works via GET /v1/mods/{id})
        if (!bypassCache && !string.IsNullOrWhiteSpace(query.Query) && int.TryParse(query.Query.Trim(), out var directModId) && directModId > 0)
        {
            var directHit = await GetProjectAsync(directModId.ToString(), ct).ConfigureAwait(false);
            if (directHit is not null)
                return new SearchHttpOutcome(new ModSearchResult([directHit], 1), 200, null, null);
        }

        var requestUrl = sb.ToString();
        var cacheKey = $"{apiKey.GetHashCode()}|{requestUrl}";
        if (!bypassCache && _searchCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return new SearchHttpOutcome(cached.Result, 200, null, null);

        using var client = CreateAuthedClient(_httpFactory);
        var (resp, body) = await SendApiAsync(client, HttpMethod.Get, requestUrl, apiKey, null, ct).ConfigureAwait(false);
        var statusCode = (int)resp.StatusCode;
        if (!resp.IsSuccessStatusCode)
        {
            var failResult = new ModSearchResult([], 0, $"CurseForge: ошибка {statusCode}");
            return new SearchHttpOutcome(failResult, statusCode, body, resp);
        }

        resp.Dispose();
        using var doc = JsonDocument.Parse(body ?? "{}");
        var root = doc.RootElement;

        var total = 0;
        if (root.TryGetProperty("pagination", out var pag) && pag.TryGetProperty("totalCount", out var tc))
            total = tc.GetInt32();

        var hits = new List<ModSearchHit>();
        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dataEl.EnumerateArray())
            {
                var parsed = ParseModElement(item, query.ContentType);
                if (parsed is not null)
                    hits.Add(parsed);
            }
        }

        var okResult = new ModSearchResult(hits, total);
        if (!bypassCache)
        {
            if (_searchCache.Count >= 120)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var kv in _searchCache)
                {
                    if (kv.Value.ExpiresAt <= now)
                        _searchCache.TryRemove(kv.Key, out _);
                }
                if (_searchCache.Count >= 120)
                    _searchCache.Clear();
            }

            _searchCache[cacheKey] = (DateTimeOffset.UtcNow.AddSeconds(60), okResult);
        }

        return new SearchHttpOutcome(okResult, statusCode, null, null);
    }

    public async Task<ModSearchHit?> GetProjectAsync(string projectId, CancellationToken ct = default)
    {
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey) || !int.TryParse(projectId, out var modId))
            return null;

        using var client = CreateAuthedClient(_httpFactory);
        using var resp = await SendWithRetryAsync(client, HttpMethod.Get, $"{ApiBase}/mods/{modId}", apiKey, null, _pathService.LogsDirectory, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("data", out var data)
            ? ParseModElement(data, ModContentType.Mod)
            : null;
    }

    public async Task<IReadOnlyDictionary<string, ModSearchHit>> GetProjectsBatchAsync(IEnumerable<string> projectIds, CancellationToken ct = default)
    {
        var result = new Dictionary<string, ModSearchHit>(StringComparer.OrdinalIgnoreCase);
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            return result;

        var intIds = projectIds
            .Select(s => int.TryParse(s, out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        if (intIds.Count == 0)
            return result;

        using var client = CreateAuthedClient(_httpFactory);
        foreach (var chunk in intIds.Chunk(80))
        {
            var payload = JsonSerializer.Serialize(new { modIds = chunk });
            using var resp = await SendWithRetryAsync(client, HttpMethod.Post, $"{ApiBase}/mods", apiKey, payload, _pathService.LogsDirectory, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                continue;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in arr.EnumerateArray())
            {
                var parsed = ParseModElement(item, ModContentType.Mod);
                if (parsed is not null)
                    result[parsed.ProjectId] = parsed;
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
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey) || !int.TryParse(projectId, out var modId))
            return [];

        if (contentType is ModContentType.Mod or ModContentType.Modpack && loaderType == ModLoaderType.Quilt)
        {
            var quiltTask = FetchVersionsForLoaderAsync(apiKey, modId, projectId, minecraftVersion, ModLoaderType.Quilt, contentType, ct);
            var fabricTask = FetchVersionsForLoaderAsync(apiKey, modId, projectId, minecraftVersion, ModLoaderType.Fabric, contentType, ct);
            await Task.WhenAll(quiltTask, fabricTask).ConfigureAwait(false);

            var merged = new List<ModVersionFile>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in (await quiltTask.ConfigureAwait(false)).Concat(await fabricTask.ConfigureAwait(false)))
            {
                if (seenIds.Add(v.VersionId))
                    merged.Add(v);
            }

            return merged.OrderByDescending(v => v.PublishedAt).ToList();
        }

        return await FetchVersionsForLoaderAsync(apiKey, modId, projectId, minecraftVersion, loaderType, contentType, ct).ConfigureAwait(false);
    }

    private async Task<List<ModVersionFile>> FetchVersionsForLoaderAsync(
        string apiKey,
        int modId,
        string projectId,
        string? minecraftVersion,
        ModLoaderType? loaderType,
        ModContentType contentType,
        CancellationToken ct)
    {
        var sb = new StringBuilder($"{ApiBase}/mods/{modId}/files?pageSize=30");
        if (!string.IsNullOrWhiteSpace(minecraftVersion))
            sb.Append("&gameVersion=").Append(Uri.EscapeDataString(minecraftVersion));

        if (contentType is ModContentType.Mod or ModContentType.Modpack &&
            loaderType is { } loader && TryMapLoaderType(loader, out var cfLoader))
        {
            sb.Append("&modLoaderType=").Append(cfLoader);
        }

        using var client = CreateAuthedClient(_httpFactory);
        using var resp = await SendWithRetryAsync(client, HttpMethod.Get, sb.ToString(), apiKey, null, _pathService.LogsDirectory, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return [];

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ModVersionFile>();
        foreach (var fileEl in dataEl.EnumerateArray())
        {
            var parsed = ParseFileElement(fileEl, projectId);
            if (parsed is not null)
                list.Add(parsed);
        }

        return list;
    }

    public async Task<ModVersionFile?> GetFileByIdAsync(int modId, int fileId, CancellationToken ct = default)
    {
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            return null;

        using var client = CreateAuthedClient(_httpFactory);
        using var resp = await SendWithRetryAsync(client, HttpMethod.Get, $"{ApiBase}/mods/{modId}/files/{fileId}", apiKey, null, _pathService.LogsDirectory, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("data", out var data)
            ? ParseFileElement(data, modId.ToString())
            : null;
    }

    public async Task<IReadOnlyDictionary<uint, (ModVersionFile InstalledFile, IReadOnlyList<ModVersionFile> LatestFiles)>> LookupByMurmur2Async(
        IEnumerable<uint> fingerprints,
        CancellationToken ct = default)
    {
        var result = new Dictionary<uint, (ModVersionFile, IReadOnlyList<ModVersionFile>)>();
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            return result;

        var unique = fingerprints.Where(f => f != 0).Distinct().ToList();
        if (unique.Count == 0)
            return result;

        using var client = CreateAuthedClient(_httpFactory);
        var payload = JsonSerializer.Serialize(new { fingerprints = unique });
        using var resp = await SendWithRetryAsync(
            client,
            HttpMethod.Post,
            $"{ApiBase}/fingerprints/{MinecraftGameId}",
            apiKey,
            payload,
            _pathService.LogsDirectory,
            ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
            return result;

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("exactMatches", out var matches) ||
            matches.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var match in matches.EnumerateArray())
        {
            var modId = match.TryGetProperty("id", out var idP) ? idP.GetInt32().ToString() : string.Empty;
            if (!match.TryGetProperty("file", out var fileEl)) continue;

            var fp = fileEl.TryGetProperty("fileFingerprint", out var fpProp) && fpProp.ValueKind == JsonValueKind.Number
                ? fpProp.GetUInt32()
                : 0u;
            var installedFile = ParseFileElement(fileEl, modId);
            if (fp == 0 || installedFile is null) continue;

            var latestList = new List<ModVersionFile>();
            if (match.TryGetProperty("latestFiles", out var latestEl) && latestEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var lf in latestEl.EnumerateArray())
                {
                    var parsedLatest = ParseFileElement(lf, modId);
                    if (parsedLatest is not null)
                        latestList.Add(parsedLatest);
                }
            }

            result[fp] = (installedFile, latestList);
        }

        return result;
    }

    public async Task<CurseForgeKeyDiagnosticResult> VerifyKeyAsync(string? rawKey, CancellationToken ct = default)
    {
        var usingBuiltIn = string.IsNullOrWhiteSpace(rawKey);
        var normalized = usingBuiltIn ? NormalizeApiKey(CurseForgeBuiltInKey.Value) : NormalizeApiKey(rawKey);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return new CurseForgeKeyDiagnosticResult(
                false, false, 0, 0, 0, false, 0, 0, null,
                "Введите CurseForge API Key перед проверкой.", null);
        }

        var hasPrefix = normalized.StartsWith("$2a$", StringComparison.Ordinal) ||
                        normalized.StartsWith("$2b$", StringComparison.Ordinal);
        var dollars = normalized.Count(c => c == '$');
        var diagLogPath = Path.Combine(_pathService.LogsDirectory, "curseforge-http.log");

        // Check /v1/games/432 through the shared SendApiAsync pipeline
        int gamesCode;
        bool gamesOk;
        string? gamesBody;
        using (var client = CreateAuthedClient(_httpFactory))
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            var gamesUrl = $"{ApiBase}/games/{MinecraftGameId}";
            var (gamesResp, gBody) = await SendApiAsync(client, HttpMethod.Get, gamesUrl, normalized, null, ct).ConfigureAwait(false);
            using (gamesResp)
            {
                gamesCode = (int)gamesResp.StatusCode;
                gamesOk = gamesResp.IsSuccessStatusCode;
                gamesBody = gamesOk ? null : gBody;
            }
        }

        // Check /v1/mods/search through the exact same SearchSinglePageCoreAsync method used by the live catalog
        var probeQuery = new ModSearchQuery(
            Query: string.Empty,
            ContentType: ModContentType.Mod,
            MinecraftVersion: null,
            LoaderType: null,
            Category: null,
            SortBy: "downloads",
            Offset: 0,
            Limit: 1);

        var searchOutcome = await SearchSinglePageCoreAsync(normalized, probeQuery, sortField: 6, bypassCache: true, ct).ConfigureAwait(false);
        using var failedSearchResp = searchOutcome.FailedResponse;

        var searchCode = searchOutcome.StatusCode;
        var searchOk = failedSearchResp is null && searchCode is >= 200 and < 300;
        var snippet = !string.IsNullOrWhiteSpace(searchOutcome.ErrorBodySnippet)
            ? searchOutcome.ErrorBodySnippet
            : gamesBody;
        if (snippet is { Length: > 180 })
            snippet = snippet[..180] + "...";

        if (searchOk && gamesOk)
        {
            _searchCache.Clear();
            var scopeLabel = usingBuiltIn ? "Встроенный ключ Wyden" : "Ключ действителен";
            var savedSuffix = usingBuiltIn ? string.Empty : " и сохранён";
            return new CurseForgeKeyDiagnosticResult(
                true,
                true,
                gamesCode,
                searchCode,
                normalized.Length,
                hasPrefix,
                dollars,
                searchOutcome.Result.TotalHits,
                null,
                $"{scopeLabel}: /v1/games/432 и /v1/mods/search: HTTP 200 OK ({searchOutcome.Result.TotalHits:N0} модов){savedSuffix}.",
                diagLogPath);
        }

        if (gamesOk && searchCode == 403)
        {
            var reason = string.IsNullOrWhiteSpace(snippet) ? string.Empty : $" Ответ: «{snippet}».";
            return new CurseForgeKeyDiagnosticResult(
                false,
                true,
                gamesCode,
                searchCode,
                normalized.Length,
                hasPrefix,
                dollars,
                0,
                snippet,
                $"Частичный доступ: /v1/games/432 = 200 OK, но /v1/mods/search = 403.{reason} Если ключ создан только что, подождите 2-5 минут (активация поиска на стороне CurseForge) и нажмите «Проверить» снова.",
                diagLogPath);
        }

        var formatted = failedSearchResp is not null
            ? FormatHttpErrorMessage(failedSearchResp, normalized, snippet)
            : $"CurseForge API вернул ошибку HTTP {(searchCode != 200 ? searchCode : gamesCode)}.";

        return new CurseForgeKeyDiagnosticResult(
            searchOk,
            gamesOk,
            gamesCode,
            searchCode,
            normalized.Length,
            hasPrefix,
            dollars,
            searchOutcome.Result.TotalHits,
            snippet,
            formatted,
            diagLogPath);
    }

    private string? ResolveApiKey()
    {
        if (_settingsStore.Current.DeveloperModeEnabled && _settingsStore.Current.UseCustomCurseForgeApiKey)
        {
            var decrypted = _secretProtector.Unprotect(_settingsStore.Current.EncryptedCurseForgeApiKeyBase64);
            var normalized = NormalizeApiKey(decrypted);
            if (!string.IsNullOrWhiteSpace(normalized))
                return normalized;
        }

        var envRaw = Environment.GetEnvironmentVariable("CURSEFORGE_API_KEY", EnvironmentVariableTarget.Process)
                     ?? Environment.GetEnvironmentVariable("CURSEFORGE_API_KEY", EnvironmentVariableTarget.User)
                     ?? Environment.GetEnvironmentVariable("CURSEFORGE_API_KEY", EnvironmentVariableTarget.Machine);
        var envKey = NormalizeApiKey(envRaw);
        if (!string.IsNullOrWhiteSpace(envKey))
            return envKey;

        return NormalizeApiKey(CurseForgeBuiltInKey.Value);
    }

    public static string? NormalizeApiKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var s = raw.Trim().Trim('\uFEFF', '\u200B', '\r', '\n', ' ', '\t');
        if (s.StartsWith("x-api-key:", StringComparison.OrdinalIgnoreCase))
            s = s["x-api-key:".Length..].Trim();

        s = s.Trim('"', '\'', '`').Trim();

        // Restore escaped \$ if the key was copied from a bash/PowerShell command line
        if (s.Contains("\\$", StringComparison.Ordinal))
            s = s.Replace("\\$", "$", StringComparison.Ordinal);

        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    public static string FormatHttpErrorMessage(HttpResponseMessage resp, string apiKey, string? bodySnippet = null)
    {
        var code = (int)resp.StatusCode;
        if (code == 429)
            return "CurseForge временно ограничил частоту запросов (HTTP 429). Подождите 15-30 секунд и повторите.";
        if (code != 403)
            return $"CurseForge API вернул ошибку HTTP {code}.";

        if (Guid.TryParse(apiKey, out _))
            return "HTTP 403: вставлен Author/Upload Token (UUID), а не Core API Key. Нужен ключ из console.curseforge.com → API Keys (60 символов, начинается с $2a$10$).";

        if (!apiKey.StartsWith("$2a$", StringComparison.Ordinal) && !apiKey.StartsWith("$2b$", StringComparison.Ordinal))
            return $"HTTP 403: нестандартный формат ключа (длина {apiKey.Length}, символов '$': {apiKey.Count(c => c == '$')}). Ключ Core API начинается с $2a$10$ и имеет длину 60 символов.";

        if (apiKey.Length != 60)
            return $"HTTP 403: неполный ключ (сейчас {apiKey.Length} симв., требуется 60). Скопируйте ключ заново из console.curseforge.com → API Keys.";

        var detail = string.IsNullOrWhiteSpace(bodySnippet) ? string.Empty : $" Ответ сервера: «{bodySnippet}».";
        var viaKestrel = resp.Headers.TryGetValues("Server", out var srv) &&
                         srv.Any(v => v.Contains("Kestrel", StringComparison.OrdinalIgnoreCase));

        if (viaKestrel || (bodySnippet?.Contains("API Key", StringComparison.OrdinalIgnoreCase) ?? false))
            return $"HTTP 403: сервер CurseForge отклонил ключ (длина 60, формат $2a$10$ верный).{detail} Убедитесь, что вставлен актуальный ключ из console.curseforge.com → API Keys и нажато «Сохранить».";

        var viaCloudFront = resp.Headers.TryGetValues("X-Cache", out var xc) &&
                            xc.Any(v => v.Contains("cloudfront", StringComparison.OrdinalIgnoreCase));

        return viaCloudFront
            ? $"HTTP 403 от CurseForge/CloudFront (длина ключа 60, формат $2a$10$).{detail} Проверьте актуальность ключа в console.curseforge.com или настройки прокси/VPN."
            : $"HTTP 403: CurseForge отклонил ключ (длина 60, формат $2a$10$).{detail}";
    }

    private async Task<(HttpResponseMessage Response, string? Body)> SendApiAsync(
        HttpClient client,
        HttpMethod method,
        string url,
        string apiKey,
        string? jsonBody,
        CancellationToken ct)
    {
        var resp = await SendWithRetryAsync(client, method, url, apiKey, jsonBody, _pathService.LogsDirectory, ct).ConfigureAwait(false);
        var body = await SafeReadBodyAsync(resp, ct).ConfigureAwait(false);
        return (resp, body);
    }

    private static HttpClient CreateAuthedClient(IHttpClientFactoryService httpFactory)
    {
        var client = httpFactory.CreateClient("WyDen-CurseForge");
        // Clear default headers so CreateRequest sets Accept, User-Agent, and x-api-key exactly once without duplication
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Remove("x-api-key");
        return client;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string apiKey, string? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgentValue);
        req.Headers.TryAddWithoutValidation("x-api-key", apiKey);

        if (jsonBody is not null)
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        return req;
    }

    private static async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpClient client,
        HttpMethod method,
        string url,
        string apiKey,
        string? jsonBody,
        string? logsDirectory,
        CancellationToken ct)
    {
        using var firstReq = CreateRequest(method, url, apiKey, jsonBody);
        var resp = await client.SendAsync(firstReq, ct).ConfigureAwait(false);
        var code = (int)resp.StatusCode;

        if (code is 429 or 502 or 503 or 504)
        {
            resp.Dispose();
            await Task.Delay(650, ct).ConfigureAwait(false);
            using var retryReq = CreateRequest(method, url, apiKey, jsonBody);
            resp = await client.SendAsync(retryReq, ct).ConfigureAwait(false);
        }

        if (!resp.IsSuccessStatusCode)
        {
            var body = await SafeReadBodyAsync(resp, ct).ConfigureAwait(false);
            LogDiagnosticFailure(method, url, apiKey, resp, body, logsDirectory);
        }

        return resp;
    }

    private static async Task<string?> SafeReadBodyAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static void LogDiagnosticFailure(
        HttpMethod method,
        string url,
        string apiKey,
        HttpResponseMessage resp,
        string? body,
        string? logsDirectory)
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'")).Append("] ");
        sb.Append(method.Method).Append(' ').Append(url);
        sb.Append(" -> HTTP ").Append((int)resp.StatusCode).Append(' ').Append(resp.StatusCode);
        sb.Append(" (HTTP/").Append(resp.Version).Append(')');
        sb.Append(" | keyLen=").Append(apiKey.Length);
        sb.Append(" prefixOk=").Append(apiKey.StartsWith("$2a$", StringComparison.Ordinal) || apiKey.StartsWith("$2b$", StringComparison.Ordinal));
        sb.Append(" dollars=").Append(apiKey.Count(c => c == '$'));
        sb.Append(" ua=").Append(UserAgentValue);
        sb.AppendLine();

        foreach (var h in resp.Headers)
        {
            if (h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ||
                h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                h.Key.Equals("x-api-key", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            sb.Append("  Header ").Append(h.Key).Append(": ").AppendLine(string.Join(", ", h.Value));
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            var sanitized = string.IsNullOrEmpty(apiKey)
                ? body
                : body.Replace(apiKey, "[REDACTED]", StringComparison.Ordinal);
            var trimmed = sanitized.Length > 500 ? sanitized[..500] + "..." : sanitized;
            sb.Append("  Body: ").AppendLine(trimmed);
        }

        var entry = sb.ToString();
        Debug.WriteLine(entry);

        if (string.IsNullOrWhiteSpace(logsDirectory))
            return;

        try
        {
            Directory.CreateDirectory(logsDirectory);
            var logPath = Path.Combine(logsDirectory, "curseforge-http.log");
            lock (LogFileLock)
            {
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 131_072)
                    File.WriteAllText(logPath, string.Empty, Encoding.UTF8);

                File.AppendAllText(logPath, entry, Encoding.UTF8);
            }
        }
        catch
        {
            // Diagnostic logging must never break API calls
        }
    }

    private static ModSearchHit? ParseModElement(JsonElement el, ModContentType fallbackType)
    {
        if (!el.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.Number)
            return null;

        var id = idProp.GetInt32().ToString();
        var slug = GetStr(el, "slug") ?? id;
        var name = GetStr(el, "name") ?? slug;
        var summary = GetStr(el, "summary") ?? string.Empty;
        var downloads = el.TryGetProperty("downloadCount", out var dl) && dl.ValueKind == JsonValueKind.Number ? dl.GetInt64() : 0;
        var allowDist = !el.TryGetProperty("allowModDistribution", out var ad) || ad.ValueKind != JsonValueKind.False;

        string? iconUrl = null;
        if (el.TryGetProperty("logo", out var logoEl) && logoEl.ValueKind == JsonValueKind.Object)
            iconUrl = GetStr(logoEl, "thumbnailUrl") ?? GetStr(logoEl, "url");

        string? projectUrl = null;
        if (el.TryGetProperty("links", out var linksEl) && linksEl.ValueKind == JsonValueKind.Object)
            projectUrl = GetStr(linksEl, "websiteUrl");
        projectUrl ??= $"https://www.curseforge.com/projects/{id}";

        string? author = null;
        if (el.TryGetProperty("authors", out var authorsEl) && authorsEl.ValueKind == JsonValueKind.Array && authorsEl.GetArrayLength() > 0)
            author = GetStr(authorsEl[0], "name");

        var cats = new List<string>();
        if (el.TryGetProperty("categories", out var catsEl) && catsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in catsEl.EnumerateArray())
            {
                var cn = GetStr(c, "name");
                if (!string.IsNullOrWhiteSpace(cn)) cats.Add(cn);
            }
        }

        var contentType = fallbackType;
        if (el.TryGetProperty("classId", out var classProp) && classProp.ValueKind == JsonValueKind.Number)
        {
            contentType = classProp.GetInt32() switch
            {
                5 => ModContentType.Plugin,
                4471 => ModContentType.Modpack,
                12 => ModContentType.ResourcePack,
                6552 => ModContentType.ShaderPack,
                6945 => ModContentType.DataPack,
                _ => ModContentType.Mod
            };
        }

        return new ModSearchHit(
            Platform: ModPlatform.CurseForge,
            ProjectId: id,
            Slug: slug,
            Title: name,
            Summary: summary,
            IconUrl: iconUrl,
            Downloads: downloads,
            Categories: cats,
            ContentType: contentType,
            Author: author,
            ProjectUrl: projectUrl,
            AllowDistribution: allowDist);
    }

    private static ModVersionFile? ParseFileElement(JsonElement el, string fallbackModId)
    {
        if (!el.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.Number)
            return null;

        var fileId = idProp.GetInt32().ToString();
        var modId = el.TryGetProperty("modId", out var mid) && mid.ValueKind == JsonValueKind.Number
            ? mid.GetInt32().ToString()
            : fallbackModId;
        var displayName = GetStr(el, "displayName") ?? fileId;
        var fileName = GetStr(el, "fileName") ?? $"{modId}-{fileId}.jar";
        var downloadUrl = GetStr(el, "downloadUrl");
        var fileSize = el.TryGetProperty("fileLength", out var fl) && fl.ValueKind == JsonValueKind.Number ? fl.GetInt64() : 0;
        var published = DateTimeOffset.TryParse(GetStr(el, "fileDate"), out var dt) ? dt : DateTimeOffset.UtcNow;

        var isAvailable = !el.TryGetProperty("isAvailable", out var av) || av.ValueKind != JsonValueKind.False;
        var allowDist = isAvailable && !string.IsNullOrWhiteSpace(downloadUrl);

        string? sha1 = null;
        if (el.TryGetProperty("hashes", out var hashesEl) && hashesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in hashesEl.EnumerateArray())
            {
                if (h.TryGetProperty("algo", out var algo) && algo.GetInt32() == 1)
                {
                    sha1 = GetStr(h, "value");
                    break;
                }
            }
        }

        var gameVersions = new List<string>();
        var loaders = new List<ModLoaderType>();
        if (el.TryGetProperty("gameVersions", out var gvEl) && gvEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in gvEl.EnumerateArray())
            {
                var s = g.GetString();
                if (string.IsNullOrWhiteSpace(s)) continue;
                if (s.Equals("Fabric", StringComparison.OrdinalIgnoreCase)) loaders.Add(ModLoaderType.Fabric);
                else if (s.Equals("Quilt", StringComparison.OrdinalIgnoreCase)) loaders.Add(ModLoaderType.Quilt);
                else if (s.Equals("Forge", StringComparison.OrdinalIgnoreCase)) loaders.Add(ModLoaderType.Forge);
                else if (s.Equals("NeoForge", StringComparison.OrdinalIgnoreCase)) loaders.Add(ModLoaderType.NeoForge);
                else if (char.IsDigit(s[0])) gameVersions.Add(s);
            }
        }

        var deps = new List<ModDependencyRef>();
        if (el.TryGetProperty("dependencies", out var depEl) && depEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in depEl.EnumerateArray())
            {
                if (!d.TryGetProperty("modId", out var depMod) || depMod.ValueKind != JsonValueKind.Number)
                    continue;
                var rel = d.TryGetProperty("relationType", out var rt) ? rt.GetInt32() : 2;
                var depType = rel switch
                {
                    3 => ModDependencyType.Required,
                    5 => ModDependencyType.Incompatible,
                    1 => ModDependencyType.Embedded,
                    _ => ModDependencyType.Optional
                };

                deps.Add(new ModDependencyRef
                {
                    ProjectId = depMod.GetInt32().ToString(),
                    DependencyType = depType
                });
            }
        }

        var releaseTypeNum = el.TryGetProperty("releaseType", out var relTypeProp) && relTypeProp.ValueKind == JsonValueKind.Number
            ? relTypeProp.GetInt32()
            : 1;
        var versionType = releaseTypeNum switch
        {
            2 => "beta",
            3 => "alpha",
            _ => "release"
        };

        var manualUrl = $"https://www.curseforge.com/projects/{modId}/files/{fileId}";

        return new ModVersionFile(
            Platform: ModPlatform.CurseForge,
            ProjectId: modId,
            VersionId: fileId,
            VersionNumber: displayName,
            DisplayName: displayName,
            FileName: fileName,
            DownloadUrl: downloadUrl,
            FileSize: fileSize,
            Sha1: sha1,
            Sha512: null,
            GameVersions: gameVersions,
            Loaders: loaders,
            Dependencies: deps,
            PublishedAt: published,
            AllowDistribution: allowDist,
            ManualDownloadPageUrl: manualUrl,
            VersionType: versionType);
    }

    private static int MapClassId(ModContentType type) => type switch
    {
        ModContentType.Modpack => 4471,
        ModContentType.ResourcePack => 12,
        ModContentType.ShaderPack => 6552,
        ModContentType.DataPack => 6945,
        ModContentType.Plugin => 5,
        _ => 6
    };

    private static bool TryMapLoaderType(ModLoaderType loader, out int cfLoader)
    {
        switch (loader)
        {
            case ModLoaderType.Forge: cfLoader = 1; return true;
            case ModLoaderType.Fabric: cfLoader = 4; return true;
            case ModLoaderType.Quilt: cfLoader = 5; return true;
            case ModLoaderType.NeoForge: cfLoader = 6; return true;
            default: cfLoader = 0; return false;
        }
    }

    private static bool TryMapCurseForgeCategoryId(string slug, out int categoryId)
    {
        categoryId = slug.ToLowerInvariant() switch
        {
            "technology" => 412,
            "magic" => 419,
            "adventure" => 422,
            "decoration" => 420,
            "library" => 421,
            "worldgen" => 406,
            "food" => 436,
            "equipment" => 434,
            "mobs" => 411,
            "utility" => 5191,
            "optimization" => 423,
            _ => 0
        };
        return categoryId > 0;
    }

    private static string? GetStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
