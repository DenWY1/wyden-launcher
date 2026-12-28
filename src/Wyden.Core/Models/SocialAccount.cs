namespace Wyden.Core.Models;

public sealed class SocialAccount
{
    public string SocialId { get; set; } = string.Empty;
    public string FriendCode { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? AvatarUrl { get; set; }
}

public enum PresenceActivityKind
{
    Offline = 0,
    InLauncher = 1,
    PlayingInstance = 2,
    PlayingServer = 3
}

public sealed record PresenceState(
    PresenceActivityKind Kind,
    string? InstanceName = null,
    string? MinecraftVersion = null,
    string? ServerHost = null);
