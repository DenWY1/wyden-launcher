namespace Wyden.Core.Models;

public enum AccountType
{
    Offline = 0,
    Microsoft = 1,
    ElyBy = 2,
    CustomYggdrasil = 3
}

public enum SkinModelVariant
{
    Classic = 0,
    Slim = 1
}

public sealed class Account
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Username { get; set; } = string.Empty;
    public string Uuid { get; set; } = string.Empty;
    public AccountType AccountType { get; set; } = AccountType.Offline;
    public string? AuthServerUrl { get; set; }
    public SkinModelVariant SkinVariant { get; set; } = SkinModelVariant.Classic;
    public string? ActiveSkinId { get; set; }
    public string? ActiveCapeId { get; set; }
    public string? EncryptedTokensBase64 { get; set; }
    public DateTimeOffset? TokenExpiresAt { get; set; }
    public bool IsActive { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAt { get; set; }
}
