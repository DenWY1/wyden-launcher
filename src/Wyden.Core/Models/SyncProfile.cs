namespace Wyden.Core.Models;

[Flags]
public enum SyncCategories
{
    None = 0,
    ControlsAndAudio = 1 << 0,
    GraphicsAndUi = 1 << 1,
    ServerList = 1 << 2,
    GraphicsMods = 1 << 3
}

public sealed class SyncProfile
{
    public string Id { get; set; } = "default";
    public string Name { get; set; } = "Основной профиль";
    public bool EnableByDefaultForNewInstances { get; set; } = true;
    public SyncCategories EnabledCategories { get; set; } =
        SyncCategories.ControlsAndAudio |
        SyncCategories.GraphicsAndUi |
        SyncCategories.GraphicsMods;
    public Dictionary<string, string> MasterOptions { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> VersionDataVersions { get; set; } = new(StringComparer.Ordinal);
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
