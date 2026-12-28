using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Auth;

public sealed class MinecraftProfileService : IMinecraftProfileService
{
    private const string McProfileUrl = "https://api.minecraftservices.com/minecraft/profile";
    private const string McSkinsUrl = "https://api.minecraftservices.com/minecraft/profile/skins";
    private const string McActiveCapeUrl = "https://api.minecraftservices.com/minecraft/profile/capes/active";

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly IMicrosoftAuthService _microsoftAuth;
    private readonly IPathService _pathService;
    private readonly IAccountRepository _accountRepository;

    public MinecraftProfileService(
        IHttpClientFactoryService httpFactory,
        IMicrosoftAuthService microsoftAuth,
        IPathService pathService,
        IAccountRepository accountRepository)
    {
        _httpFactory = httpFactory;
        _microsoftAuth = microsoftAuth;
        _pathService = pathService;
        _accountRepository = accountRepository;
    }

    public async Task<MinecraftOnlineProfile?> FetchProfileAsync(Account account, CancellationToken ct = default)
    {
        if (account.AccountType == AccountType.Microsoft)
            return await FetchMicrosoftProfileAsync(account, ct).ConfigureAwait(false);

        if (account.AccountType is AccountType.ElyBy or AccountType.CustomYggdrasil)
            return await FetchYggdrasilProfileAsync(account, ct).ConfigureAwait(false);

        return null;
    }

    public async Task UploadSkinAsync(Account account, string pngFilePath, SkinModelVariant variant, CancellationToken ct = default)
    {
        if (account.AccountType != AccountType.Microsoft)
            throw new InvalidOperationException("Прямая загрузка скина через Minecraft Services поддерживается только для лицензионных аккаунтов Microsoft.");

        if (!File.Exists(pngFilePath))
            throw new FileNotFoundException("PNG-файл скина не найден.", pngFilePath);

        var token = await _microsoftAuth.GetValidMinecraftAccessTokenAsync(account, ct).ConfigureAwait(false);
        var pngBytes = await File.ReadAllBytesAsync(pngFilePath, ct).ConfigureAwait(false);

        using var client = _httpFactory.CreateClient("Wyden-MinecraftProfile");
        client.Timeout = TimeSpan.FromSeconds(30);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(variant == SkinModelVariant.Slim ? "slim" : "classic"), "variant");

        var fileContent = new ByteArrayContent(pngBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(fileContent, "file", Path.GetFileName(pngFilePath));

        using var req = new HttpRequestMessage(HttpMethod.Post, McSkinsUrl) { Content = form };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Не удалось загрузить скин в профиль Microsoft (HTTP {(int)resp.StatusCode}): {body}");
        }
    }

    public async Task SetActiveCapeAsync(Account account, string capeId, CancellationToken ct = default)
    {
        if (account.AccountType != AccountType.Microsoft)
            throw new InvalidOperationException("Управление плащами через Minecraft Services доступно только для аккаунтов Microsoft.");

        var token = await _microsoftAuth.GetValidMinecraftAccessTokenAsync(account, ct).ConfigureAwait(false);

        using var client = _httpFactory.CreateClient("Wyden-MinecraftProfile");
        client.Timeout = TimeSpan.FromSeconds(20);

        var payload = JsonSerializer.Serialize(new { capeId });
        using var req = new HttpRequestMessage(HttpMethod.Put, McActiveCapeUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Не удалось надеть плащ Microsoft (HTTP {(int)resp.StatusCode}): {body}");
        }

        account.ActiveCapeId = capeId;
        await _accountRepository.UpsertAsync(account, ct).ConfigureAwait(false);
    }

    public async Task HideCapeAsync(Account account, CancellationToken ct = default)
    {
        if (account.AccountType != AccountType.Microsoft)
            return;

        var token = await _microsoftAuth.GetValidMinecraftAccessTokenAsync(account, ct).ConfigureAwait(false);

        using var client = _httpFactory.CreateClient("Wyden-MinecraftProfile");
        client.Timeout = TimeSpan.FromSeconds(20);

        using var req = new HttpRequestMessage(HttpMethod.Delete, McActiveCapeUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NoContent)
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Не удалось скрыть плащ Microsoft (HTTP {(int)resp.StatusCode}): {body}");
        }

        account.ActiveCapeId = null;
        await _accountRepository.UpsertAsync(account, ct).ConfigureAwait(false);
    }

    public async Task<string?> DownloadTextureCachedAsync(string url, string subFolder, string cacheKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var dir = Path.Combine(_pathService.CacheDirectory, subFolder);
        Directory.CreateDirectory(dir);

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{cacheKey}|{url}"))).ToLowerInvariant()[..20];
        var filePath = Path.Combine(dir, $"{hash}.png");
        if (File.Exists(filePath) && new FileInfo(filePath).Length > 0)
            return filePath;

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using var client = _httpFactory.CreateClient("Wyden-Textures");
                client.Timeout = TimeSpan.FromSeconds(15);

                var bytes = await client.GetByteArrayAsync(url, ct).ConfigureAwait(false);
                if (bytes.Length == 0)
                    return null;

                await File.WriteAllBytesAsync(tmpPath, bytes, ct).ConfigureAwait(false);
                File.Move(tmpPath, filePath, overwrite: true);
                return filePath;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                if (attempt < 2)
                {
                    try { await Task.Delay(350, ct).ConfigureAwait(false); } catch { break; }
                }
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { /* ignore */ }
                }
            }
        }

        return null;
    }

    private async Task<MinecraftOnlineProfile?> FetchMicrosoftProfileAsync(Account account, CancellationToken ct)
    {
        var token = await _microsoftAuth.GetValidMinecraftAccessTokenAsync(account, ct).ConfigureAwait(false);

        using var client = _httpFactory.CreateClient("Wyden-MinecraftProfile");
        client.Timeout = TimeSpan.FromSeconds(20);

        using var req = new HttpRequestMessage(HttpMethod.Get, McProfileUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var uuid = root.TryGetProperty("id", out var idP) ? idP.GetString() ?? account.Uuid : account.Uuid;
        var username = root.TryGetProperty("name", out var nameP) ? nameP.GetString() ?? account.Username : account.Username;

        var rawSkins = new List<(string Id, string Url, SkinModelVariant Variant, bool IsActive)>();
        if (root.TryGetProperty("skins", out var skinsEl) && skinsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in skinsEl.EnumerateArray())
            {
                var sid = s.TryGetProperty("id", out var sp) ? sp.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                var url = s.TryGetProperty("url", out var up) ? up.GetString() ?? string.Empty : string.Empty;
                var state = s.TryGetProperty("state", out var st) ? st.GetString() : null;
                var variantStr = s.TryGetProperty("variant", out var vp) ? vp.GetString() : "CLASSIC";
                var variant = string.Equals(variantStr, "SLIM", StringComparison.OrdinalIgnoreCase)
                    ? SkinModelVariant.Slim
                    : SkinModelVariant.Classic;

                rawSkins.Add((sid, url, variant, string.Equals(state, "ACTIVE", StringComparison.OrdinalIgnoreCase)));
            }
        }

        var rawCapes = new List<(string Id, string Alias, string Url, bool IsActive)>();
        if (root.TryGetProperty("capes", out var capesEl) && capesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in capesEl.EnumerateArray())
            {
                var cid = c.TryGetProperty("id", out var cp) ? cp.GetString() ?? string.Empty : string.Empty;
                var alias = c.TryGetProperty("alias", out var ap) ? ap.GetString() ?? "Cape" : "Cape";
                var url = c.TryGetProperty("url", out var up) ? up.GetString() ?? string.Empty : string.Empty;
                var state = c.TryGetProperty("state", out var st) ? st.GetString() : null;
                if (string.IsNullOrWhiteSpace(cid)) continue;

                rawCapes.Add((cid, alias, url, string.Equals(state, "ACTIVE", StringComparison.OrdinalIgnoreCase)));
            }
        }

        // Download all skin & cape textures concurrently (capped to 6) instead of sequentially
        using var gate = new SemaphoreSlim(6);
        var skinTasks = rawSkins.Select(async s =>
        {
            string? cached = null;
            if (!string.IsNullOrWhiteSpace(s.Url))
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try { cached = await DownloadTextureCachedAsync(s.Url, "online-skins", s.Id, ct).ConfigureAwait(false); }
                finally { gate.Release(); }
            }
            return new MinecraftOnlineSkin(s.Id, s.Url, s.Variant, s.IsActive, cached);
        }).ToArray();

        var capeTasks = rawCapes.Select(async c =>
        {
            string? cached = null;
            if (!string.IsNullOrWhiteSpace(c.Url))
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try { cached = await DownloadTextureCachedAsync(c.Url, "online-capes", c.Id, ct).ConfigureAwait(false); }
                finally { gate.Release(); }
            }
            return new MinecraftOnlineCape(c.Id, c.Alias, c.Url, c.IsActive, cached);
        }).ToArray();

        await Task.WhenAll(skinTasks.Cast<Task>().Concat(capeTasks)).ConfigureAwait(false);

        var skins = skinTasks.Select(t => t.Result).ToList();
        var capes = capeTasks.Select(t => t.Result).ToList();

        return new MinecraftOnlineProfile(MicrosoftAuthService.FormatUuid(uuid), username, skins, capes);
    }

    private async Task<MinecraftOnlineProfile?> FetchYggdrasilProfileAsync(Account account, CancellationToken ct)
    {
        var apiRoot = (account.AuthServerUrl ?? IYggdrasilAuthService.ElyByApiUrl).TrimEnd('/');
        var uuidNoDash = account.Uuid.Replace("-", string.Empty);

        try
        {
            using var client = _httpFactory.CreateClient("Wyden-YggdrasilProfile");
            client.Timeout = TimeSpan.FromSeconds(15);

            var url = $"{apiRoot}/sessionserver/session/minecraft/profile/{uuidNoDash}";
            using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Array)
                return null;

            string? texturesB64 = null;
            foreach (var p in props.EnumerateArray())
            {
                if (p.TryGetProperty("name", out var np) && string.Equals(np.GetString(), "textures", StringComparison.OrdinalIgnoreCase))
                {
                    texturesB64 = p.TryGetProperty("value", out var vp) ? vp.GetString() : null;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(texturesB64))
                return null;

            var decodedJson = Encoding.UTF8.GetString(Convert.FromBase64String(texturesB64));
            using var texDoc = JsonDocument.Parse(decodedJson);
            if (!texDoc.RootElement.TryGetProperty("textures", out var texRoot))
                return null;

            string? skinUrl = null;
            var skinVariant = SkinModelVariant.Classic;
            if (texRoot.TryGetProperty("SKIN", out var skinEl) &&
                skinEl.TryGetProperty("url", out var skinUrlProp) &&
                !string.IsNullOrWhiteSpace(skinUrlProp.GetString()))
            {
                skinUrl = skinUrlProp.GetString()!;
                if (skinEl.TryGetProperty("metadata", out var metaEl) &&
                    metaEl.TryGetProperty("model", out var modelEl) &&
                    string.Equals(modelEl.GetString(), "slim", StringComparison.OrdinalIgnoreCase))
                {
                    skinVariant = SkinModelVariant.Slim;
                }
            }

            string? capeUrl = null;
            if (texRoot.TryGetProperty("CAPE", out var capeEl) &&
                capeEl.TryGetProperty("url", out var capeUrlProp) &&
                !string.IsNullOrWhiteSpace(capeUrlProp.GetString()))
            {
                capeUrl = capeUrlProp.GetString()!;
            }

            var skinTask = skinUrl is not null
                ? DownloadTextureCachedAsync(skinUrl, "online-skins", uuidNoDash, ct)
                : Task.FromResult<string?>(null);
            var capeTask = capeUrl is not null
                ? DownloadTextureCachedAsync(capeUrl, "online-capes", $"ygg-{uuidNoDash}", ct)
                : Task.FromResult<string?>(null);

            await Task.WhenAll(skinTask, capeTask).ConfigureAwait(false);

            var skins = new List<MinecraftOnlineSkin>();
            if (skinUrl is not null)
                skins.Add(new MinecraftOnlineSkin($"ygg-{uuidNoDash}", skinUrl, skinVariant, true, skinTask.Result));

            var capes = new List<MinecraftOnlineCape>();
            if (capeUrl is not null)
                capes.Add(new MinecraftOnlineCape($"ygg-cape-{uuidNoDash}", "Ely.by Cape", capeUrl, true, capeTask.Result));

            return new MinecraftOnlineProfile(account.Uuid, account.Username, skins, capes);
        }
        catch
        {
            return null;
        }
    }
}
