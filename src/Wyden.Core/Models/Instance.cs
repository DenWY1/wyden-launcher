namespace Wyden.Core.Models;

public enum ModLoaderType
{
    Vanilla = 0,
    Fabric = 1,
    Forge = 2,
    NeoForge = 3,
    Quilt = 4
}

public sealed class InstanceSettingsOverride
{
    public int? AllocatedRamMb { get; set; }
    public string? JavaExecutablePath { get; set; }
    public string? AdditionalJvmArgs { get; set; }
    public int? WindowWidth { get; set; }
    public int? WindowHeight { get; set; }
    public string? PreLaunchCommand { get; set; }
    public string? PostExitCommand { get; set; }
}

public sealed class Instance
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string? FolderName { get; set; }
    public string? GroupId { get; set; }

    public string EffectiveFolderKey => !string.IsNullOrWhiteSpace(FolderName) ? FolderName : Name;
    public string MinecraftVersion { get; set; } = "1.21.4";
    public ModLoaderType LoaderType { get; set; } = ModLoaderType.Vanilla;
    public string? LoaderVersion { get; set; }
    public string? IconPath { get; set; }
    public bool IsPinned { get; set; }
    public int SortOrder { get; set; }
    public bool SyncSettingsEnabled { get; set; } = true;
    public InstanceSettingsOverride Overrides { get; set; } = new();
    public long TotalPlaySeconds { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastPlayedAt { get; set; }
}
