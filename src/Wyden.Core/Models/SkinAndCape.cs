namespace Wyden.Core.Models;

public sealed class SkinItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public SkinModelVariant Variant { get; set; } = SkinModelVariant.Classic;
    public string? SourceUrl { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class CapeItem
{
    public string Id { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string TextureUrl { get; set; } = string.Empty;
    public string? LocalCachePath { get; set; }
    public bool IsActive { get; set; }
}
