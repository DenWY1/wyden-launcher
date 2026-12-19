using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Auth;

/// <summary>
/// Гибридная авторизация Microsoft (без WebView и без обязательного Azure):
/// - По умолчанию: Live Device Code Flow (client_id=00000000441cc96b, scope=service::user.auth.xboxlive.com::MBI_SSL, RpsTicket БЕЗ d=).
/// - Резервный режим: Custom Azure App при заполненном CustomMicrosoftClientId (Entra ID, RpsTicket С префиксом d=).
/// Все токены хранятся зашифрованными через Windows DPAPI.
/// </summary>
public sealed class MicrosoftAuthService : IMicrosoftAuthService
{
    private const string DefaultLiveClientId = "00000000441cc96b";
    private const string LiveScope = "service::user.auth.xboxlive.com::MBI_SSL";
    private const string LiveConnectUrl = "https://login.live.com/oauth20_connect.srf";
    private const string LiveTokenUrl = "https://login.live.com/oauth20_token.srf";

    private const string EntraScope = "XboxLive.signin offline_access";
    private const string EntraDeviceCodeUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";
    private const string EntraTokenUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";

    private const string XboxAuthUrl = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsAuthUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string McLoginWithXboxUrl = "https://api.minecraftservices.com/authentication/login_with_xbox";
    private const string McProfileUrl = "https://api.minecraftservices.com/minecraft/profile";

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly ISettingsStore _settingsStore;
    private readonly ISecretProtector _secretProtector;
    private readonly IAccountRepository _accountRepository;

    public MicrosoftAuthService(
        IHttpClientFactoryService httpFactory,
        ISettingsStore settingsStore,
        ISecretProtector secretProtector,
        IAccountRepository accountRepository)
    {
        _httpFactory = httpFactory;
        _settingsStore = settingsStore;
        _secretProtector = secretProtector;
        _accountRepository = accountRepository;
    }

    public AccountType SupportedType => AccountType.Microsoft;

    public Task<Account> AuthenticateAsync(Func<DeviceCodePrompt, Task>? onDeviceCode = null, CancellationToken ct = default) =>
        AuthenticateWithDeviceCodeAsync(onDeviceCode ?? (_ => Task.CompletedTask), null, ct);

    public async Task<Account> AuthenticateWithDeviceCodeAsync(
        Func<DeviceCodePrompt, Task> onDeviceCode,
        Action<string>? onStatus = null,
        CancellationToken ct = default)
    {
        var customClientId = _settingsStore.Current.CustomMicrosoftClientId?.Trim();
        var useCustomAzure = !string.IsNullOrWhiteSpace(customClientId);
        var clientId = useCustomAzure ? customClientId! : DefaultLiveClientId;

        using var client = _httpFactory.CreateClient("Wyden-MicrosoftAuth");
        client.Timeout = TimeSpan.FromSeconds(30);

        onStatus?.Invoke(useCustomAzure
            ? "Запрос кода устройства (Custom Azure Entra ID)..."
            : "Запрос кода устройства Microsoft Live...");

        // 1. Request Device Code
        var connectUrl = useCustomAzure ? EntraDeviceCodeUrl : LiveConnectUrl;
        var connectForm = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["scope"] = useCustomAzure ? EntraScope : LiveScope
        };
        if (!useCustomAzure)
            connectForm["response_type"] = "device_code";

        using var connectResp = await client.PostAsync(connectUrl, new FormUrlEncodedContent(connectForm), ct).ConfigureAwait(false);
        var connectBody = await connectResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!connectResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Microsoft отклонил запрос кода устройства (HTTP {(int)connectResp.StatusCode}): {ExtractErrorDescription(connectBody)}");

        string deviceCode, userCode, verificationUri;
        int expiresIn, interval;
        using (var doc = JsonDocument.Parse(connectBody))
        {
            var root = doc.RootElement;
            deviceCode = root.GetProperty("device_code").GetString() ?? throw new InvalidDataException("Отсутствует device_code.");
            userCode = root.GetProperty("user_code").GetString() ?? throw new InvalidDataException("Отсутствует user_code.");
            verificationUri = root.TryGetProperty("verification_uri", out var vu) && !string.IsNullOrWhiteSpace(vu.GetString())
                ? vu.GetString()!
                : "https://www.microsoft.com/link";
            expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 900;
            interval = root.TryGetProperty("interval", out var iv) ? Math.Max(3, iv.GetInt32()) : 5;
        }

        await onDeviceCode(new DeviceCodePrompt(userCode, verificationUri, expiresIn, interval, useCustomAzure)).ConfigureAwait(false);

        // 2. Poll for MSA access_token + refresh_token
        onStatus?.Invoke("Ожидание подтверждения входа в браузере...");
        var (msaAccess, msaRefresh, msaExpiresIn) = await PollDeviceCodeTokenAsync(
            client, useCustomAzure, clientId, deviceCode, interval, expiresIn, ct).ConfigureAwait(false);

        // 3. Exchange MSA -> Xbox Live -> XSTS -> Minecraft Services -> Profile
        var (mcToken, mcExpiresIn, xuid, profileUuid, profileName, variant, activeCapeId) =
            await ExchangeMsaForMinecraftAsync(client, msaAccess, useCustomAzure, onStatus, ct).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        var bundle = new AccountTokenBundle
        {
            MsaAccessToken = msaAccess,
            MsaRefreshToken = msaRefresh,
            MsaExpiresAt = now.AddSeconds(Math.Max(60, msaExpiresIn)),
            McAccessToken = mcToken,
            McExpiresAt = now.AddSeconds(Math.Max(60, mcExpiresIn)),
            Xuid = xuid,
            UsedCustomAzure = useCustomAzure,
            CustomClientId = useCustomAzure ? clientId : null
        };

        var formattedUuid = FormatUuid(profileUuid);
        var existingAccounts = await _accountRepository.GetAllAsync(ct).ConfigureAwait(false);
        var existing = existingAccounts.FirstOrDefault(a =>
            a.AccountType == AccountType.Microsoft &&
            string.Equals(a.Uuid, formattedUuid, StringComparison.OrdinalIgnoreCase));

        var account = existing ?? new Account { CreatedAt = now };
        account.Username = profileName;
        account.Uuid = formattedUuid;
        account.AccountType = AccountType.Microsoft;
        account.SkinVariant = variant;
        account.ActiveCapeId = activeCapeId;
        account.EncryptedTokensBase64 = AccountTokenBundle.SerializeEncrypted(bundle, _secretProtector);
        account.TokenExpiresAt = bundle.McExpiresAt;
        account.IsActive = true;
        account.LastUsedAt = now;

        await _accountRepository.UpsertAsync(account, ct).ConfigureAwait(false);
        await _accountRepository.SetActiveAsync(account.Id, ct).ConfigureAwait(false);

        onStatus?.Invoke($"Вход выполнен: {profileName}");
        return account;
    }

    public async Task<Account> RefreshAsync(Account account, CancellationToken ct = default)
    {
        if (account.AccountType != AccountType.Microsoft)
            return account;

        var bundle = AccountTokenBundle.DeserializeEncrypted(account.EncryptedTokensBase64, _secretProtector)
            ?? throw new InvalidOperationException("Токены аккаунта Microsoft отсутствуют или повреждены. Войдите заново.");

        if (string.IsNullOrWhiteSpace(bundle.MsaRefreshToken))
            throw new InvalidOperationException("Отсутствует refresh_token Microsoft. Выполните повторный вход в аккаунт.");

        var useCustomAzure = bundle.UsedCustomAzure && !string.IsNullOrWhiteSpace(bundle.CustomClientId);
        var clientId = useCustomAzure ? bundle.CustomClientId! : DefaultLiveClientId;
        var tokenUrl = useCustomAzure ? EntraTokenUrl : LiveTokenUrl;

        using var client = _httpFactory.CreateClient("Wyden-MicrosoftAuth");
        client.Timeout = TimeSpan.FromSeconds(30);

        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = bundle.MsaRefreshToken,
            ["scope"] = useCustomAzure ? EntraScope : LiveScope
        };

        using var resp = await client.PostAsync(tokenUrl, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Не удалось обновить сессию Microsoft (войдите заново): {ExtractErrorDescription(body)}");

        string newMsaAccess, newMsaRefresh;
        int msaExpiresIn;
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            newMsaAccess = root.GetProperty("access_token").GetString() ?? throw new InvalidDataException("Отсутствует access_token при обновлении.");
            newMsaRefresh = root.TryGetProperty("refresh_token", out var rt) && !string.IsNullOrWhiteSpace(rt.GetString())
                ? rt.GetString()!
                : bundle.MsaRefreshToken;
            msaExpiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
        }

        var (mcToken, mcExpiresIn, xuid, profileUuid, profileName, variant, activeCapeId) =
            await ExchangeMsaForMinecraftAsync(client, newMsaAccess, useCustomAzure, null, ct).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        bundle.MsaAccessToken = newMsaAccess;
        bundle.MsaRefreshToken = newMsaRefresh;
        bundle.MsaExpiresAt = now.AddSeconds(Math.Max(60, msaExpiresIn));
        bundle.McAccessToken = mcToken;
        bundle.McExpiresAt = now.AddSeconds(Math.Max(60, mcExpiresIn));
        bundle.Xuid = xuid;

        account.Username = profileName;
        account.Uuid = FormatUuid(profileUuid);
        account.SkinVariant = variant;
        account.ActiveCapeId = activeCapeId;
        account.EncryptedTokensBase64 = AccountTokenBundle.SerializeEncrypted(bundle, _secretProtector);
        account.TokenExpiresAt = bundle.McExpiresAt;
        account.LastUsedAt = now;

        await _accountRepository.UpsertAsync(account, ct).ConfigureAwait(false);
        return account;
    }

    public async Task<string> GetValidMinecraftAccessTokenAsync(Account account, CancellationToken ct = default)
    {
        var bundle = AccountTokenBundle.DeserializeEncrypted(account.EncryptedTokensBase64, _secretProtector);
        if (bundle is not null &&
            !string.IsNullOrWhiteSpace(bundle.McAccessToken) &&
            bundle.McExpiresAt.HasValue &&
            bundle.McExpiresAt.Value > DateTimeOffset.UtcNow.AddMinutes(5))
        {
            return bundle.McAccessToken;
        }

        var refreshed = await RefreshAsync(account, ct).ConfigureAwait(false);
        var updatedBundle = AccountTokenBundle.DeserializeEncrypted(refreshed.EncryptedTokensBase64, _secretProtector);
        return updatedBundle?.McAccessToken
            ?? throw new InvalidOperationException("Не удалось получить действующий токен Minecraft Services.");
    }

    private static async Task<(string AccessToken, string RefreshToken, int ExpiresIn)> PollDeviceCodeTokenAsync(
        HttpClient client,
        bool useCustomAzure,
        string clientId,
        string deviceCode,
        int intervalSeconds,
        int expiresInSeconds,
        CancellationToken ct)
    {
        var tokenUrl = useCustomAzure ? EntraTokenUrl : LiveTokenUrl;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresInSeconds));
        var currentInterval = Math.Max(3, intervalSeconds);

        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(currentInterval), ct).ConfigureAwait(false);

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                ["client_id"] = clientId,
                ["device_code"] = deviceCode
            };

            using var resp = await client.PostAsync(tokenUrl, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (resp.IsSuccessStatusCode && root.TryGetProperty("access_token", out var atProp))
            {
                var access = atProp.GetString() ?? throw new InvalidDataException("Пустой access_token.");
                var refresh = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? string.Empty : string.Empty;
                var expires = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
                return (access, refresh, expires);
            }

            var err = root.TryGetProperty("error", out var errProp) ? errProp.GetString() : null;
            if (string.Equals(err, "authorization_pending", StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.Equals(err, "slow_down", StringComparison.OrdinalIgnoreCase))
            {
                currentInterval += 5;
                continue;
            }

            if (string.Equals(err, "expired_token", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Срок действия кода входа истёк. Запросите новый код и повторите попытку.");

            if (string.Equals(err, "access_denied", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(err, "authorization_declined", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Авторизация была отклонена пользователем.");
            }

            throw new InvalidOperationException($"Ошибка авторизации Microsoft: {ExtractErrorDescription(body)}");
        }

        throw new TimeoutException("Время ожидания подтверждения входа Microsoft истекло.");
    }

    private static async Task<(string McToken, int McExpiresIn, string Xuid, string Uuid, string Username, SkinModelVariant Variant, string? ActiveCapeId)>
        ExchangeMsaForMinecraftAsync(
            HttpClient client,
            string msaAccessToken,
            bool useCustomAzure,
            Action<string>? onStatus,
            CancellationToken ct)
    {
        // Step A: Xbox Live Authentication
        onStatus?.Invoke("Авторизация Xbox Live...");
        var rpsTicket = useCustomAzure ? $"d={msaAccessToken}" : msaAccessToken;
        var (xblToken, uhs) = await AuthenticateXboxLiveAsync(client, rpsTicket, useCustomAzure, msaAccessToken, ct).ConfigureAwait(false);

        // Step B: XSTS Authorization (RelyingParty: rp://api.minecraftservices.com/)
        onStatus?.Invoke("Получение токена XSTS...");
        var (xstsToken, xstsUhs, xuid) = await AuthorizeXstsAsync(client, xblToken, ct).ConfigureAwait(false);
        var finalUhs = !string.IsNullOrWhiteSpace(xstsUhs) ? xstsUhs : uhs;

        // Step C: Minecraft Services login_with_xbox
        onStatus?.Invoke("Вход в Minecraft Services...");
        var mcPayload = JsonSerializer.Serialize(new { identityToken = $"XBL3.0 x={finalUhs};{xstsToken}" });
        using var mcReq = new HttpRequestMessage(HttpMethod.Post, McLoginWithXboxUrl)
        {
            Content = new StringContent(mcPayload, Encoding.UTF8, "application/json")
        };
        mcReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var mcResp = await client.SendAsync(mcReq, ct).ConfigureAwait(false);
        var mcBody = await mcResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!mcResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ошибка входа в Minecraft Services (HTTP {(int)mcResp.StatusCode}): {ExtractErrorDescription(mcBody)}");

        string mcAccessToken;
        int mcExpiresIn;
        using (var mcDoc = JsonDocument.Parse(mcBody))
        {
            mcAccessToken = mcDoc.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidDataException("Minecraft Services не вернул access_token.");
            mcExpiresIn = mcDoc.RootElement.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 86400;
        }

        // Step D: Fetch Minecraft Profile (detects 404 = no Java Edition license!)
        onStatus?.Invoke("Загрузка профиля Minecraft (скин и плащи)...");
        using var profReq = new HttpRequestMessage(HttpMethod.Get, McProfileUrl);
        profReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mcAccessToken);
        profReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var profResp = await client.SendAsync(profReq, ct).ConfigureAwait(false);
        if (profResp.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                "На этом аккаунте Microsoft нет купленной лицензии Minecraft: Java Edition (или игра ещё не была активирована в профиле).");
        }

        var profBody = await profResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!profResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Не удалось получить профиль Minecraft (HTTP {(int)profResp.StatusCode}): {ExtractErrorDescription(profBody)}");

        using var profDoc = JsonDocument.Parse(profBody);
        var profRoot = profDoc.RootElement;
        var uuid = profRoot.GetProperty("id").GetString() ?? throw new InvalidDataException("В профиле отсутствует id.");
        var username = profRoot.GetProperty("name").GetString() ?? throw new InvalidDataException("В профиле отсутствует name.");

        var variant = SkinModelVariant.Classic;
        if (profRoot.TryGetProperty("skins", out var skinsEl) && skinsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in skinsEl.EnumerateArray())
            {
                if (s.TryGetProperty("state", out var st) && string.Equals(st.GetString(), "ACTIVE", StringComparison.OrdinalIgnoreCase))
                {
                    if (s.TryGetProperty("variant", out var v) && string.Equals(v.GetString(), "SLIM", StringComparison.OrdinalIgnoreCase))
                        variant = SkinModelVariant.Slim;
                    break;
                }
            }
        }

        string? activeCapeId = null;
        if (profRoot.TryGetProperty("capes", out var capesEl) && capesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in capesEl.EnumerateArray())
            {
                if (c.TryGetProperty("state", out var st) && string.Equals(st.GetString(), "ACTIVE", StringComparison.OrdinalIgnoreCase))
                {
                    activeCapeId = c.TryGetProperty("id", out var cid) ? cid.GetString() : null;
                    break;
                }
            }
        }

        return (mcAccessToken, mcExpiresIn, xuid, uuid, username, variant, activeCapeId);
    }

    private static async Task<(string Token, string Uhs)> AuthenticateXboxLiveAsync(
        HttpClient client,
        string initialRpsTicket,
        bool useCustomAzure,
        string rawMsaToken,
        CancellationToken ct)
    {
        var (ok, statusCode, body, token, uhs) = await SendXboxLiveAuthAsync(client, initialRpsTicket, ct).ConfigureAwait(false);

        // Sharp edge from spec: in Live MBI_SSL mode, raw token without d= is primary;
        // if endpoint rejects raw token, fallback to t=<token> (NEVER d=).
        if (!ok && !useCustomAzure && (statusCode == HttpStatusCode.BadRequest || statusCode == HttpStatusCode.Unauthorized))
        {
            (ok, statusCode, body, token, uhs) = await SendXboxLiveAuthAsync(client, $"t={rawMsaToken}", ct).ConfigureAwait(false);
        }

        if (!ok || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(uhs))
            throw new InvalidOperationException($"Ошибка авторизации Xbox Live (HTTP {(int)statusCode}): {ExtractErrorDescription(body)}");

        return (token, uhs);
    }

    private static async Task<(bool Ok, HttpStatusCode StatusCode, string Body, string? Token, string? Uhs)> SendXboxLiveAuthAsync(
        HttpClient client,
        string rpsTicket,
        CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = rpsTicket
            },
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT"
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, XboxAuthUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return (false, resp.StatusCode, body, null, null);

        using var doc = JsonDocument.Parse(body);
        var token = doc.RootElement.GetProperty("Token").GetString();
        var uhs = doc.RootElement
            .GetProperty("DisplayClaims")
            .GetProperty("xui")[0]
            .GetProperty("uhs")
            .GetString();

        return (true, resp.StatusCode, body, token, uhs);
    }

    private static async Task<(string Token, string Uhs, string Xuid)> AuthorizeXstsAsync(
        HttpClient client,
        string xblToken,
        CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { xblToken }
            },
            RelyingParty = "rp://api.minecraftservices.com/",
            TokenType = "JWT"
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, XstsAuthUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            var friendly = MapXstsErrorRussian(body);
            throw new InvalidOperationException(friendly ?? $"Ошибка XSTS (HTTP {(int)resp.StatusCode}): {ExtractErrorDescription(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var token = root.GetProperty("Token").GetString() ?? throw new InvalidDataException("XSTS не вернул Token.");
        var xui0 = root.GetProperty("DisplayClaims").GetProperty("xui")[0];
        var uhs = xui0.TryGetProperty("uhs", out var uhsProp) ? uhsProp.GetString() ?? string.Empty : string.Empty;
        var xuid = xui0.TryGetProperty("xid", out var xidProp) ? xidProp.GetString() ?? "0" : "0";

        return (token, uhs, xuid);
    }

    internal static string? MapXstsErrorRussian(string jsonBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            if (!doc.RootElement.TryGetProperty("XErr", out var xerrProp))
                return null;

            var code = xerrProp.ValueKind == JsonValueKind.Number
                ? xerrProp.GetInt64()
                : long.TryParse(xerrProp.GetString(), out var parsed) ? parsed : 0;

            return code switch
            {
                2148916233 => "На этом аккаунте Microsoft ещё нет профиля Xbox. Создайте профиль на xbox.com и повторите вход.",
                2148916235 => "Сервис Xbox Live недоступен в регионе этого аккаунта Microsoft.",
                2148916236 or 2148916237 => "Требуется подтверждение возраста в настройках аккаунта Microsoft.",
                2148916238 => "Это детский аккаунт Microsoft. Попросите взрослого добавить вас в семейную группу и разрешить вход в Xbox Live.",
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractErrorDescription(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return "пустой ответ сервера";

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (root.TryGetProperty("error_description", out var ed) && !string.IsNullOrWhiteSpace(ed.GetString()))
                return ed.GetString()!;
            if (root.TryGetProperty("errorMessage", out var em) && !string.IsNullOrWhiteSpace(em.GetString()))
                return em.GetString()!;
            if (root.TryGetProperty("Message", out var msg) && !string.IsNullOrWhiteSpace(msg.GetString()))
                return msg.GetString()!;
            if (root.TryGetProperty("error", out var err) && !string.IsNullOrWhiteSpace(err.GetString()))
                return err.GetString()!;
        }
        catch
        {
            // Return truncated raw text
        }

        return rawBody.Length > 200 ? rawBody[..200] + "..." : rawBody;
    }

    internal static string FormatUuid(string rawUuid)
    {
        var clean = rawUuid.Replace("-", string.Empty).Trim().ToLowerInvariant();
        if (clean.Length != 32)
            return rawUuid;

        return $"{clean[..8]}-{clean[8..12]}-{clean[12..16]}-{clean[16..20]}-{clean[20..32]}";
    }
}
