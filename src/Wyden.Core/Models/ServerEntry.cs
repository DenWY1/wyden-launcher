namespace Wyden.Core.Models;

public sealed class ServerEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public int Port { get; set; } = 25565;
    public string? LinkedInstanceId { get; set; }
    public int SortOrder { get; set; }
    public string? LastMotd { get; set; }
    public string? LastIconBase64 { get; set; }
}

public sealed class ServerPingResult
{
    public bool IsOnline { get; set; }
    public int OnlinePlayers { get; set; }
    public int MaxPlayers { get; set; }
    public int LatencyMs { get; set; }
    public string? VersionName { get; set; }
    public string? MotdPlain { get; set; }
    public string? FaviconBase64 { get; set; }
    public string? ErrorMessage { get; set; }
}
