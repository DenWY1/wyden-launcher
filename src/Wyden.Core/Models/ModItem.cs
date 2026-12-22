namespace Wyden.Core.Models;

public enum ModPlatform
{
    Local = 0,
    Modrinth = 1,
    CurseForge = 2
}

public enum ModContentType
{
    Mod = 0,
    Modpack = 1,
    ResourcePack = 2,
    ShaderPack = 3,
    DataPack = 4,
    Plugin = 5
}

public enum ModDependencyType
{
    Required = 0,
    Optional = 1,
    Incompatible = 2,
    Embedded = 3
}

public sealed class ModDependencyRef
{
    public string ProjectId { get; set; } = string.Empty;
    public string? VersionId { get; set; }
    public ModDependencyType DependencyType { get; set; }
}

public sealed class ModItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string InstanceId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public string DisplayName { get; set; } = string.Empty;
    public string? VersionNumber { get; set; }
    public ModContentType ContentType { get; set; } = ModContentType.Mod;
    public ModPlatform Platform { get; set; } = ModPlatform.Local;
    public string? ProjectId { get; set; }
    public string? VersionId { get; set; }
    public string? IconUrl { get; set; }
    public string? Sha1 { get; set; }
    public string? Sha512 { get; set; }
    public uint? Murmur2 { get; set; }
    public List<ModDependencyRef> Dependencies { get; set; } = [];
    public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.UtcNow;
}
