namespace Wyden.Core.Models;

public sealed class InstanceGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public bool IsCollapsed { get; set; }
}
