using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public sealed record DeviceCodePrompt(
    string UserCode,
    string VerificationUri,
    int ExpiresInSeconds,
    int PollIntervalSeconds,
    bool IsCustomAzureMode = false);

public sealed record YggdrasilCredentials(
    string AuthServerUrl,
    string UsernameOrEmail,
    string Password,
    string? TotpCode = null,
    bool IsElyByPreset = true);

public sealed record LaunchAuthSession(
    string Username,
    string Uuid,
    string AccessToken,
    string Xuid,
    string UserType,
    string? AuthlibInjectorJarPath = null,
    string? AuthlibApiUrl = null,
    string? AuthlibPrefetchedBase64 = null);

public sealed record MinecraftOnlineSkin(
    string Id,
    string Url,
    SkinModelVariant Variant,
    bool IsActive,
    string? LocalCachedPath = null);

public sealed record MinecraftOnlineCape(
    string Id,
    string Alias,
    string Url,
    bool IsActive,
    string? LocalCachedPath = null);

public sealed record MinecraftOnlineProfile(
    string Uuid,
    string Username,
    IReadOnlyList<MinecraftOnlineSkin> Skins,
    IReadOnlyList<MinecraftOnlineCape> Capes);

public interface IAuthProvider
{
    AccountType SupportedType { get; }
    Task<Account> AuthenticateAsync(Func<DeviceCodePrompt, Task>? onDeviceCode = null, CancellationToken ct = default);
    Task<Account> RefreshAsync(Account account, CancellationToken ct = default);
}

public interface IMicrosoftAuthService : IAuthProvider
{
    Task<Account> AuthenticateWithDeviceCodeAsync(
        Func<DeviceCodePrompt, Task> onDeviceCode,
        Action<string>? onStatus = null,
        CancellationToken ct = default);

    Task<string> GetValidMinecraftAccessTokenAsync(Account account, CancellationToken ct = default);
}

public interface IYggdrasilAuthService
{
    const string ElyByApiUrl = "https://authserver.ely.by/api/authlib-injector";

    Task<Account> AuthenticateAsync(YggdrasilCredentials credentials, CancellationToken ct = default);
    Task<Account> RefreshAccountAsync(Account account, CancellationToken ct = default);
    Task<string> GetValidAccessTokenAsync(Account account, CancellationToken ct = default);
    Task<(string JarPath, string ApiUrl, string? PrefetchedBase64)> EnsureAuthlibInjectorAsync(
        string apiUrl,
        Action<string>? onLog = null,
        CancellationToken ct = default);
}

public interface IAuthSessionService
{
    Task<LaunchAuthSession> PrepareLaunchSessionAsync(
        Account account,
        Action<string>? onLog = null,
        CancellationToken ct = default);
}

public interface IMinecraftProfileService
{
    Task<MinecraftOnlineProfile?> FetchProfileAsync(Account account, CancellationToken ct = default);
    Task UploadSkinAsync(Account account, string pngFilePath, SkinModelVariant variant, CancellationToken ct = default);
    Task SetActiveCapeAsync(Account account, string capeId, CancellationToken ct = default);
    Task HideCapeAsync(Account account, CancellationToken ct = default);
    Task<string?> DownloadTextureCachedAsync(string url, string subFolder, string cacheKey, CancellationToken ct = default);
}
