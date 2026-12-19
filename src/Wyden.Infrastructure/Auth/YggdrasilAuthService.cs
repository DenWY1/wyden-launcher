using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Auth;

/// <summary>
/// Авторизация Ely.by и сторонних Yggdrasil-серверов + автозагрузка и кэширование authlib-injector.jar.
/// </summary>
public sealed class YggdrasilAuthService : IYggdrasilAuthService
{
    private const string AuthlibLatestUrl = "https://authlib-injector.yushi.moe/artifact/latest.json";

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly IPathService _pathService;
    private readonly IDownloadManager _downloadManager;
    private readonly ISecretProtector _secretProtector;
    private readonly IAccountRepository _accountRepository;

    public YggdrasilAuthService(
        IHttpClientFactoryService httpFactory,
        IPathService pathService,
        IDownloadManager downloadManager,
        ISecretProtector secretProtector,
        IAccountRepository accountRepository)
    {
        _httpFactory = httpFactory;
        _pathService = pathService;
        _downloadManager = downloadManager;
        _secretProtector = secretProtector;
        _accountRepository = accountRepository;
    }

    public async Task<Account> AuthenticateAsync(YggdrasilCredentials credentials, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(credentials.UsernameOrEmail))
            throw new InvalidOperationException("Введите логин или email.");
        if (string.IsNullOrWhiteSpace(credentials.Password))
            throw new InvalidOperationException("Введите пароль.");

        var apiRoot = NormalizeApiRootUrl(credentials.IsElyByPreset
            ? IYggdrasilAuthService.ElyByApiUrl
            : credentials.AuthServerUrl);

        var effectivePassword = !string.IsNullOrWhiteSpace(credentials.TotpCode)
            ? $"{credentials.Password}:{credentials.TotpCode.Trim()}"
            : credentials.Password;

        var clientToken = Guid.NewGuid().ToString("N");
        var payload = JsonSerializer.Serialize(new
        {
            agent = new { name = "Minecraft", version = 1 },
            username = credentials.UsernameOrEmail.Trim(),
            password = effectivePassword,
            clientToken,
            requestUser = true
        });

        using var client = _httpFactory.CreateClient("Wyden-YggdrasilAuth");
        client.Timeout = TimeSpan.FromSeconds(25);

        var authUrl = $"{apiRoot}/authserver/authenticate";
        using var req = new HttpRequestMessage(HttpMethod.Post, authUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            var errMsg = ParseYggdrasilError(body);
            if (errMsg.Contains("two factor", StringComparison.OrdinalIgnoreCase) ||
                errMsg.Contains("totp", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("На аккаунте включена двухфакторная аутентификация (2FA). Введите 6-значный код в поле «Код 2FA» и повторите вход.");
            }

            if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.Unauthorized)
                throw new InvalidOperationException($"Неверный логин или пароль ({errMsg}).");

            throw new InvalidOperationException($"Ошибка входа Yggdrasil (HTTP {(int)resp.StatusCode}): {errMsg}");
        }

        string accessToken, returnedClientToken, profileId, profileName;
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            accessToken = root.GetProperty("accessToken").GetString()
                ?? throw new InvalidDataException("Сервер не вернул accessToken.");
            returnedClientToken = root.TryGetProperty("clientToken", out var ctProp) && !string.IsNullOrWhiteSpace(ctProp.GetString())
                ? ctProp.GetString()!
                : clientToken;

            if (root.TryGetProperty("selectedProfile", out var selProf) && selProf.ValueKind == JsonValueKind.Object)
            {
                profileId = selProf.GetProperty("id").GetString() ?? throw new InvalidDataException("Отсутствует selectedProfile.id.");
                profileName = selProf.GetProperty("name").GetString() ?? credentials.UsernameOrEmail.Trim();
            }
            else if (root.TryGetProperty("availableProfiles", out var avail) && avail.ValueKind == JsonValueKind.Array && avail.GetArrayLength() > 0)
            {
                var first = avail[0];
                profileId = first.GetProperty("id").GetString() ?? throw new InvalidDataException("Отсутствует id профиля.");
                profileName = first.GetProperty("name").GetString() ?? credentials.UsernameOrEmail.Trim();
            }
            else
            {
                throw new InvalidOperationException("На этом аккаунте Yggdrasil нет созданного игрового профиля.");
            }
        }

        var now = DateTimeOffset.UtcNow;
        var formattedUuid = MicrosoftAuthService.FormatUuid(profileId);
        var accountType = credentials.IsElyByPreset || apiRoot.Contains("ely.by", StringComparison.OrdinalIgnoreCase)
            ? AccountType.ElyBy
            : AccountType.CustomYggdrasil;

        var bundle = new AccountTokenBundle
        {
            YggdrasilAccessToken = accessToken,
            YggdrasilClientToken = returnedClientToken
        };

        var existingAccounts = await _accountRepository.GetAllAsync(ct).ConfigureAwait(false);
        var existing = existingAccounts.FirstOrDefault(a =>
            a.AccountType == accountType &&
            string.Equals(a.Uuid, formattedUuid, StringComparison.OrdinalIgnoreCase));

        var account = existing ?? new Account { CreatedAt = now };
        account.Username = profileName;
        account.Uuid = formattedUuid;
        account.AccountType = accountType;
        account.AuthServerUrl = apiRoot;
        account.EncryptedTokensBase64 = AccountTokenBundle.SerializeEncrypted(bundle, _secretProtector);
        account.IsActive = true;
        account.LastUsedAt = now;

        await _accountRepository.UpsertAsync(account, ct).ConfigureAwait(false);
        await _accountRepository.SetActiveAsync(account.Id, ct).ConfigureAwait(false);
        return account;
    }

    public async Task<Account> RefreshAccountAsync(Account account, CancellationToken ct = default)
    {
        var bundle = AccountTokenBundle.DeserializeEncrypted(account.EncryptedTokensBase64, _secretProtector)
            ?? throw new InvalidOperationException("Токены Yggdrasil отсутствуют. Войдите в аккаунт повторно.");

        if (string.IsNullOrWhiteSpace(bundle.YggdrasilAccessToken))
            throw new InvalidOperationException("Отсутствует токен доступа Yggdrasil. Выполните повторный вход.");

        var apiRoot = NormalizeApiRootUrl(account.AuthServerUrl ?? IYggdrasilAuthService.ElyByApiUrl);

        using var client = _httpFactory.CreateClient("Wyden-YggdrasilAuth");
        client.Timeout = TimeSpan.FromSeconds(20);

        // 1. Validate first (avoids unnecessary token rotation)
        var validatePayload = JsonSerializer.Serialize(new
        {
            accessToken = bundle.YggdrasilAccessToken,
            clientToken = bundle.YggdrasilClientToken
        });
        using (var valReq = new HttpRequestMessage(HttpMethod.Post, $"{apiRoot}/authserver/validate")
        {
            Content = new StringContent(validatePayload, Encoding.UTF8, "application/json")
        })
        {
            using var valResp = await client.SendAsync(valReq, ct).ConfigureAwait(false);
            if (valResp.IsSuccessStatusCode)
                return account;
        }

        // 2. Refresh expired token
        var refreshPayload = JsonSerializer.Serialize(new
        {
            accessToken = bundle.YggdrasilAccessToken,
            clientToken = bundle.YggdrasilClientToken,
            requestUser = false
        });
        using var refReq = new HttpRequestMessage(HttpMethod.Post, $"{apiRoot}/authserver/refresh")
        {
            Content = new StringContent(refreshPayload, Encoding.UTF8, "application/json")
        };
        using var refResp = await client.SendAsync(refReq, ct).ConfigureAwait(false);
        var refBody = await refResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!refResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Сессия {account.Username} истекла — войдите в аккаунт повторно ({ParseYggdrasilError(refBody)}).");

        using (var doc = JsonDocument.Parse(refBody))
        {
            var root = doc.RootElement;
            bundle.YggdrasilAccessToken = root.GetProperty("accessToken").GetString() ?? bundle.YggdrasilAccessToken;
            if (root.TryGetProperty("clientToken", out var ctp) && !string.IsNullOrWhiteSpace(ctp.GetString()))
                bundle.YggdrasilClientToken = ctp.GetString();
            if (root.TryGetProperty("selectedProfile", out var sp) &&
                sp.TryGetProperty("name", out var np) &&
                !string.IsNullOrWhiteSpace(np.GetString()))
            {
                account.Username = np.GetString()!;
            }
        }

        account.EncryptedTokensBase64 = AccountTokenBundle.SerializeEncrypted(bundle, _secretProtector);
        account.LastUsedAt = DateTimeOffset.UtcNow;
        await _accountRepository.UpsertAsync(account, ct).ConfigureAwait(false);
        return account;
    }

    public async Task<string> GetValidAccessTokenAsync(Account account, CancellationToken ct = default)
    {
        var refreshed = await RefreshAccountAsync(account, ct).ConfigureAwait(false);
        var bundle = AccountTokenBundle.DeserializeEncrypted(refreshed.EncryptedTokensBase64, _secretProtector);
        return bundle?.YggdrasilAccessToken
            ?? throw new InvalidOperationException("Не удалось получить токен Yggdrasil.");
    }

    public async Task<(string JarPath, string ApiUrl, string? PrefetchedBase64)> EnsureAuthlibInjectorAsync(
        string apiUrl,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        var normalizedApiUrl = NormalizeApiRootUrl(apiUrl);
        var authlibDir = Path.Combine(_pathService.CacheDirectory, "authlib");
        Directory.CreateDirectory(authlibDir);
        var localJarPath = Path.Combine(authlibDir, "authlib-injector.jar");

        if (!File.Exists(localJarPath) || new FileInfo(localJarPath).Length < 50_000)
        {
            onLog?.Invoke("Загрузка authlib-injector.jar...");
            using var client = _httpFactory.CreateClient("Wyden-AuthlibInjector");
            client.Timeout = TimeSpan.FromSeconds(20);

            var latestJson = await client.GetStringAsync(AuthlibLatestUrl, ct).ConfigureAwait(false);
            string downloadUrl;
            string? sha256 = null;
            string version = "latest";
            using (var doc = JsonDocument.Parse(latestJson))
            {
                var root = doc.RootElement;
                downloadUrl = root.GetProperty("download_url").GetString()
                    ?? throw new InvalidDataException("Отсутствует download_url для authlib-injector.");
                if (root.TryGetProperty("version", out var vp)) version = vp.GetString() ?? "latest";
                if (root.TryGetProperty("checksums", out var cs) && cs.TryGetProperty("sha256", out var s256))
                    sha256 = s256.GetString();
            }

            await _downloadManager.DownloadFileAsync(new DownloadTaskItem
            {
                Title = $"authlib-injector {version}",
                Url = downloadUrl,
                DestinationPath = localJarPath,
                ExpectedSha256 = sha256
            }, null, ct).ConfigureAwait(false);

            onLog?.Invoke($"authlib-injector {version} сохранён в кэш.");
        }

        // Prefetch ALI metadata JSON so Minecraft skips extra HTTP startup latency
        string? prefetchedBase64 = null;
        try
        {
            using var client = _httpFactory.CreateClient("Wyden-AuthlibMeta");
            client.Timeout = TimeSpan.FromSeconds(10);
            var metaJson = await client.GetStringAsync(normalizedApiUrl, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(metaJson))
                prefetchedBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(metaJson));
        }
        catch
        {
            // Non-critical: authlib-injector will fetch metadata itself if prefetch failed
        }

        return (localJarPath, normalizedApiUrl, prefetchedBase64);
    }

    public static string NormalizeApiRootUrl(string rawUrl)
    {
        var url = string.IsNullOrWhiteSpace(rawUrl)
            ? IYggdrasilAuthService.ElyByApiUrl
            : rawUrl.Trim();

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }

        url = url.TrimEnd('/');

        // Map legacy/short Ely.by URLs directly to the official ALI adapter root
        if (url.Equals("https://authserver.ely.by", StringComparison.OrdinalIgnoreCase) ||
            url.Equals("https://authserver.ely.by/auth", StringComparison.OrdinalIgnoreCase) ||
            url.Equals("https://ely.by", StringComparison.OrdinalIgnoreCase))
        {
            return IYggdrasilAuthService.ElyByApiUrl;
        }

        return url;
    }

    private static string ParseYggdrasilError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "пустой ответ сервера";

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("errorMessage", out var em) && !string.IsNullOrWhiteSpace(em.GetString()))
                return em.GetString()!;
            if (doc.RootElement.TryGetProperty("error", out var e) && !string.IsNullOrWhiteSpace(e.GetString()))
                return e.GetString()!;
        }
        catch
        {
            // Return truncated text
        }

        return body.Length > 180 ? body[..180] + "..." : body;
    }
}
