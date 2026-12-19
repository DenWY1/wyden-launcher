using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Auth;

public sealed class AuthSessionService : IAuthSessionService
{
    private readonly IMicrosoftAuthService _microsoftAuth;
    private readonly IYggdrasilAuthService _yggdrasilAuth;
    private readonly IPathService _pathService;
    private readonly ISecretProtector _secretProtector;

    public AuthSessionService(
        IMicrosoftAuthService microsoftAuth,
        IYggdrasilAuthService yggdrasilAuth,
        IPathService pathService,
        ISecretProtector secretProtector)
    {
        _microsoftAuth = microsoftAuth;
        _yggdrasilAuth = yggdrasilAuth;
        _pathService = pathService;
        _secretProtector = secretProtector;
    }

    public async Task<LaunchAuthSession> PrepareLaunchSessionAsync(
        Account account,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        switch (account.AccountType)
        {
            case AccountType.Microsoft:
            {
                onLog?.Invoke($"Проверка токена Microsoft для «{account.Username}»...");
                var bundle = AccountTokenBundle.DeserializeEncrypted(account.EncryptedTokensBase64, _secretProtector);
                var xuid = !string.IsNullOrWhiteSpace(bundle?.Xuid) ? bundle!.Xuid! : "0";

                try
                {
                    var mcToken = await _microsoftAuth.GetValidMinecraftAccessTokenAsync(account, ct).ConfigureAwait(false);
                    var updatedBundle = AccountTokenBundle.DeserializeEncrypted(account.EncryptedTokensBase64, _secretProtector);
                    if (!string.IsNullOrWhiteSpace(updatedBundle?.Xuid))
                        xuid = updatedBundle!.Xuid!;

                    return new LaunchAuthSession(
                        Username: account.Username,
                        Uuid: account.Uuid.Replace("-", string.Empty),
                        AccessToken: mcToken,
                        Xuid: xuid,
                        UserType: "msa");
                }
                catch (Exception ex) when (IsNetworkOutage(ex, ct))
                {
                    // Allow launching already-downloaded instances offline (singleplayer) when Microsoft auth servers are unreachable
                    onLog?.Invoke("Нет подключения к серверам Microsoft — запуск в автономном режиме (одиночная игра).");
                    return new LaunchAuthSession(
                        Username: account.Username,
                        Uuid: account.Uuid.Replace("-", string.Empty),
                        AccessToken: !string.IsNullOrWhiteSpace(bundle?.McAccessToken) ? bundle!.McAccessToken! : "0",
                        Xuid: xuid,
                        UserType: "msa");
                }
            }

            case AccountType.ElyBy:
            case AccountType.CustomYggdrasil:
            {
                var apiUrl = account.AuthServerUrl ?? IYggdrasilAuthService.ElyByApiUrl;
                var providerName = account.AccountType == AccountType.ElyBy ? "Ely.by" : "Yggdrasil";
                onLog?.Invoke($"Проверка сессии {providerName} и authlib-injector...");

                try
                {
                    var token = await _yggdrasilAuth.GetValidAccessTokenAsync(account, ct).ConfigureAwait(false);
                    var (jarPath, normalizedUrl, prefetched) = await _yggdrasilAuth
                        .EnsureAuthlibInjectorAsync(apiUrl, onLog, ct)
                        .ConfigureAwait(false);

                    return new LaunchAuthSession(
                        Username: account.Username,
                        Uuid: account.Uuid.Replace("-", string.Empty),
                        AccessToken: token,
                        Xuid: "0",
                        UserType: "mojang",
                        AuthlibInjectorJarPath: jarPath,
                        AuthlibApiUrl: normalizedUrl,
                        AuthlibPrefetchedBase64: prefetched);
                }
                catch (Exception ex) when (IsNetworkOutage(ex, ct))
                {
                    var bundle = AccountTokenBundle.DeserializeEncrypted(account.EncryptedTokensBase64, _secretProtector);
                    var cachedJar = Path.Combine(_pathService.CacheDirectory, "authlib", "authlib-injector.jar");
                    var hasJar = File.Exists(cachedJar) && new FileInfo(cachedJar).Length >= 50_000;
                    onLog?.Invoke($"Сервер {providerName} недоступен — запуск в автономном режиме (одиночная игра).");

                    return new LaunchAuthSession(
                        Username: account.Username,
                        Uuid: account.Uuid.Replace("-", string.Empty),
                        AccessToken: !string.IsNullOrWhiteSpace(bundle?.YggdrasilAccessToken) ? bundle!.YggdrasilAccessToken! : "0",
                        Xuid: "0",
                        UserType: "mojang",
                        AuthlibInjectorJarPath: hasJar ? cachedJar : null,
                        AuthlibApiUrl: hasJar ? YggdrasilAuthService.NormalizeApiRootUrl(apiUrl) : null);
                }
            }

            default:
                return new LaunchAuthSession(
                    Username: account.Username,
                    Uuid: account.Uuid.Replace("-", string.Empty),
                    AccessToken: "0",
                    Xuid: "0",
                    UserType: "legacy");
        }
    }

    private static bool IsNetworkOutage(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException ||
        (ex is TaskCanceledException && !ct.IsCancellationRequested);
}
