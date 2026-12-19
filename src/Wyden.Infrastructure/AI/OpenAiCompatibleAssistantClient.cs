using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Catalog;

namespace Wyden.Infrastructure.AI;

/// <summary>
/// Optional OpenAI-compatible client (Ollama, LM Studio, or external API; disabled by default).
/// Sanitizes auth tokens and local user paths before crash analysis and verifies mod suggestions against Modrinth API v2.
/// </summary>
public sealed class OpenAiCompatibleAssistantClient : IAiAssistantClient
{
    private static readonly Regex AccessTokenRegex = new(@"(--accessToken\s+)\S+|(Bearer\s+)[A-Za-z0-9\-_\.=]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UserPathRegex = new(@"[A-Za-z]:\\Users\\[^\\/\r\n]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JsonFenceRegex = new(@"```(?:json)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ISettingsStore _settingsStore;
    private readonly ISecretProtector _secretProtector;
    private readonly IHttpClientFactoryService _httpFactory;
    private readonly ModrinthCatalogProvider _modrinth;

    public OpenAiCompatibleAssistantClient(
        ISettingsStore settingsStore,
        ISecretProtector secretProtector,
        IHttpClientFactoryService httpFactory,
        ModrinthCatalogProvider modrinth)
    {
        _settingsStore = settingsStore;
        _secretProtector = secretProtector;
        _httpFactory = httpFactory;
        _modrinth = modrinth;
    }

    public bool IsEnabled => _settingsStore.Current.AiAssistant.IsEnabled;

    public async Task<string> AnalyzeCrashAsync(CrashReport report, CancellationToken ct = default)
    {
        var cfg = RequireEnabledSettings();
        var isEn = string.Equals(_settingsStore.Current.Language, "en", StringComparison.OrdinalIgnoreCase);

        var sanitizedExcerpt = SanitizeLogForAi(report.LogExcerpt);
        if (sanitizedExcerpt.Length > 6000)
            sanitizedExcerpt = sanitizedExcerpt[^6000..];

        var systemPrompt = isEn
            ? "You are an expert Minecraft modded crash analyst. Respond concisely in plain text (no markdown tables or excessive hashtags). Give: 1) Exact root cause, 2) Culprit mod/component if visible, 3) Concrete numbered steps to fix."
            : "Ты эксперт по диагностике крашей Minecraft и модпаков (Fabric/Forge/NeoForge). Отвечай кратко и по делу на русском языке (без лишней воды и сложных markdown-таблиц). Укажи: 1) Точную причину падения, 2) Виновный мод или компонент (если виден), 3) Пошаговый план исправления.";

        var userMsg = new StringBuilder();
        userMsg.AppendLine($"Instance: {report.InstanceName}");
        userMsg.AppendLine($"ExitCode: {report.ExitCode}");
        userMsg.AppendLine($"Offline diagnosis: {report.Title} — {report.Explanation}");
        if (report.SuspectedMods.Count > 0)
            userMsg.AppendLine($"Suspected items: {string.Join(", ", report.SuspectedMods)}");
        userMsg.AppendLine("Sanitized crash/log excerpt:");
        userMsg.AppendLine(sanitizedExcerpt);

        return await SendChatCompletionAsync(cfg, systemPrompt, userMsg.ToString(), maxTokens: 900, ct).ConfigureAwait(false);
    }

    public async Task<string> RecommendModsAsync(
        string userPrompt,
        string minecraftVersion,
        ModLoaderType loaderType,
        CancellationToken ct = default)
    {
        var result = await RecommendVerifiedModsAsync(userPrompt, minecraftVersion, loaderType, ct).ConfigureAwait(false);
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(result.Summary))
            sb.AppendLine(result.Summary).AppendLine();

        foreach (var item in result.VerifiedMods)
            sb.AppendLine($"• {item.VerifiedMod.Title} — {item.Reason}");

        return sb.ToString().Trim();
    }

    public async Task<AiModRecommendationResult> RecommendVerifiedModsAsync(
        string userPrompt,
        string minecraftVersion,
        ModLoaderType loaderType,
        CancellationToken ct = default)
    {
        var cfg = RequireEnabledSettings();
        var isEn = string.Equals(_settingsStore.Current.Language, "en", StringComparison.OrdinalIgnoreCase);

        var loaderLabel = loaderType == ModLoaderType.Vanilla ? "Fabric" : loaderType.ToString();
        var systemPrompt = isEn
            ? "You are a Minecraft modpack curator. Suggest 6 to 10 real, popular Minecraft mods available on Modrinth that match the user's request, Minecraft version, and loader. Reply STRICTLY with valid JSON only (no extra prose): {\"summary\":\"short 1-sentence summary\",\"mods\":[{\"name\":\"Mod Display Name\",\"query\":\"exact Modrinth slug or search term\",\"reason\":\"short 1-sentence reason\"}]}"
            : "Ты опытный куратор сборок Minecraft. Подбери от 6 до 10 реальных, популярных модов, существующих на Modrinth, под запрос игрока, версию Minecraft и загрузчик. Ответь СТРОГО валидным JSON (без пояснений вокруг): {\"summary\":\"короткое описание подборки на русском\",\"mods\":[{\"name\":\"Название мода\",\"query\":\"точный slug или название для поиска на Modrinth на английском\",\"reason\":\"короткая причина выбора на русском (1 предложение)\"}]}";

        var prompt = $"Minecraft version: {minecraftVersion}\nMod loader: {loaderLabel}\nUser request: {userPrompt.Trim()}";
        var rawResponse = await SendChatCompletionAsync(cfg, systemPrompt, prompt, maxTokens: 1100, ct).ConfigureAwait(false);

        var (summary, suggestions) = ParseSuggestionsJson(rawResponse);
        if (suggestions.Count == 0)
        {
            return new AiModRecommendationResult(
                string.IsNullOrWhiteSpace(summary) ? rawResponse : summary,
                [],
                []);
        }

        // Verify EVERY AI suggestion concurrently against live Modrinth API v2!
        var verified = new List<AiModRecommendationItem>();
        var unmatched = new List<string>();
        var seenProjectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var gate = new SemaphoreSlim(4, 4);
        var tasks = suggestions.Take(12).Select(async s =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var queryText = string.IsNullOrWhiteSpace(s.Query) ? s.Name : s.Query;
                var effectiveLoader = loaderType == ModLoaderType.Vanilla ? (ModLoaderType?)null : loaderType;

                var search = await _modrinth.SearchAsync(new ModSearchQuery(
                    Query: queryText,
                    ContentType: ModContentType.Mod,
                    MinecraftVersion: string.IsNullOrWhiteSpace(minecraftVersion) ? null : minecraftVersion,
                    LoaderType: effectiveLoader,
                    SortBy: "relevance",
                    Offset: 0,
                    Limit: 4), ct).ConfigureAwait(false);

                var best = PickBestHit(search.Hits, s.Name, queryText);
                if (best is null && !string.IsNullOrWhiteSpace(minecraftVersion))
                {
                    // Retry without exact MC version filter only if needed? No — keep version compatibility strict so user can install immediately!
                    return (Suggestion: s, Hit: (ModSearchHit?)null);
                }

                return (Suggestion: s, Hit: best);
            }
            catch
            {
                return (Suggestion: s, Hit: (ModSearchHit?)null);
            }
            finally
            {
                gate.Release();
            }
        });

        var resolved = await Task.WhenAll(tasks).ConfigureAwait(false);
        foreach (var (s, hit) in resolved)
        {
            if (hit is not null && seenProjectIds.Add(hit.ProjectId))
                verified.Add(new AiModRecommendationItem(s.Name, s.Reason, hit));
            else if (hit is null)
                unmatched.Add(s.Name);
        }

        return new AiModRecommendationResult(summary, verified, unmatched);
    }

    private AiAssistantSettings RequireEnabledSettings()
    {
        var cfg = _settingsStore.Current.AiAssistant;
        if (!cfg.IsEnabled)
            throw new InvalidOperationException("ИИ-помощник выключен. Включите его в «Настройки → Интеграции и ИИ».");
        if (string.IsNullOrWhiteSpace(cfg.EndpointUrl))
            throw new InvalidOperationException("Не указан Endpoint URL для ИИ-помощника.");
        if (string.IsNullOrWhiteSpace(cfg.ModelName))
            throw new InvalidOperationException("Не указано имя модели ИИ.");
        return cfg;
    }

    private async Task<string> SendChatCompletionAsync(
        AiAssistantSettings cfg,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        CancellationToken ct)
    {
        var endpoint = NormalizeCompletionsUrl(cfg.EndpointUrl);
        var apiKey = _secretProtector.Unprotect(cfg.EncryptedApiKeyBase64);

        using var client = _httpFactory.CreateClient("Wyden-AI");
        client.Timeout = TimeSpan.FromSeconds(90);

        var bodyObj = new
        {
            model = cfg.ModelName.Trim(),
            temperature = 0.25,
            max_tokens = maxTokens,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            }
        };

        var json = JsonSerializer.Serialize(bodyObj);
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        var respText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            var sanitized = string.IsNullOrWhiteSpace(apiKey)
                ? respText
                : respText.Replace(apiKey.Trim(), "[REDACTED]", StringComparison.Ordinal);
            var snippet = sanitized.Length > 260 ? sanitized[..260] : sanitized;
            throw new InvalidOperationException($"ИИ-сервер вернул HTTP {(int)resp.StatusCode}: {snippet}");
        }

        using var doc = JsonDocument.Parse(respText);
        if (doc.RootElement.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var content))
            {
                return (content.GetString() ?? string.Empty).Trim();
            }
        }

        throw new InvalidOperationException("Неожиданный формат ответа от OpenAI-совместимого эндпоинта.");
    }

    private static string NormalizeCompletionsUrl(string rawUrl)
    {
        var trimmed = rawUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return $"{trimmed}/chat/completions";
        return $"{trimmed}/chat/completions";
    }

    private static string SanitizeLogForAi(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var s = AccessTokenRegex.Replace(raw, "$1$2<REDACTED>");
        s = UserPathRegex.Replace(s, @"C:\Users\<USER>");
        return s;
    }

    private sealed record ParsedModSuggestion(string Name, string Query, string Reason);

    private static (string Summary, List<ParsedModSuggestion> Mods) ParseSuggestionsJson(string raw)
    {
        var candidate = raw.Trim();
        var fence = JsonFenceRegex.Match(candidate);
        if (fence.Success)
            candidate = fence.Groups[1].Value.Trim();

        var firstBrace = candidate.IndexOf('{');
        var lastBrace = candidate.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
            candidate = candidate[firstBrace..(lastBrace + 1)];

        try
        {
            using var doc = JsonDocument.Parse(candidate);
            var root = doc.RootElement;
            var summary = root.TryGetProperty("summary", out var sp) ? sp.GetString() ?? string.Empty : string.Empty;
            var list = new List<ParsedModSuggestion>();

            if (root.TryGetProperty("mods", out var modsEl) && modsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in modsEl.EnumerateArray())
                {
                    var name = el.TryGetProperty("name", out var np) ? np.GetString()?.Trim() : null;
                    var query = el.TryGetProperty("query", out var qp) ? qp.GetString()?.Trim() : name;
                    var reason = el.TryGetProperty("reason", out var rp) ? rp.GetString()?.Trim() ?? string.Empty : string.Empty;
                    if (!string.IsNullOrWhiteSpace(name))
                        list.Add(new ParsedModSuggestion(name, string.IsNullOrWhiteSpace(query) ? name : query, reason));
                }
            }

            return (summary, list);
        }
        catch
        {
            return (string.Empty, []);
        }
    }

    private static ModSearchHit? PickBestHit(IReadOnlyList<ModSearchHit> hits, string name, string query)
    {
        if (hits.Count == 0)
            return null;

        var exact = hits.FirstOrDefault(h =>
            string.Equals(h.Slug, query, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(h.Title, name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(h.Title, query, StringComparison.OrdinalIgnoreCase));

        return exact ?? hits[0];
    }
}
