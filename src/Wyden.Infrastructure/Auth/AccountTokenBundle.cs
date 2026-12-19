using System.Text.Json;
using Wyden.Core.Interfaces;

namespace Wyden.Infrastructure.Auth;

/// <summary>
/// Контейнер чувствительных токенов аккаунта (сериализуется в JSON и шифруется Windows DPAPI).
/// </summary>
internal sealed class AccountTokenBundle
{
    public string? MsaAccessToken { get; set; }
    public string? MsaRefreshToken { get; set; }
    public DateTimeOffset? MsaExpiresAt { get; set; }

    public string? McAccessToken { get; set; }
    public DateTimeOffset? McExpiresAt { get; set; }
    public string? Xuid { get; set; }

    public bool UsedCustomAzure { get; set; }
    public string? CustomClientId { get; set; }

    public string? YggdrasilAccessToken { get; set; }
    public string? YggdrasilClientToken { get; set; }

    public static string SerializeEncrypted(AccountTokenBundle bundle, ISecretProtector protector)
    {
        var json = JsonSerializer.Serialize(bundle);
        return protector.Protect(json);
    }

    public static AccountTokenBundle? DeserializeEncrypted(string? encryptedBase64, ISecretProtector protector)
    {
        var json = protector.Unprotect(encryptedBase64);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<AccountTokenBundle>(json);
        }
        catch
        {
            return null;
        }
    }
}
