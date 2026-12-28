using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public sealed record PooledAssetInfo(
    string PoolPath,
    string Sha512,
    string Sha1,
    uint Murmur2,
    long SizeBytes);

public interface IFileLinkService
{
    bool LinkOrCopy(string sourcePoolPath, string destinationPath);
}

public interface IAssetPoolService
{
    Task<PooledAssetInfo> EnsureDownloadedToPoolAsync(
        string downloadUrl,
        string? expectedSha512,
        string? expectedSha1,
        string displayTitle,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default);

    Task<PooledAssetInfo> ImportLocalFileToPoolAsync(string localFilePath, CancellationToken ct = default);

    string? TryGetPoolFilePath(string sha512);
}

public interface IInstanceManifestService
{
    Task<InstanceManifest?> LoadAsync(Instance instance, CancellationToken ct = default);
    Task SaveAsync(Instance instance, IReadOnlyList<ModItem>? installedContent = null, CancellationToken ct = default);
}

public enum PresenceDiagnosticState
{
    Disabled = 0,
    MissingApplicationId = 1,
    DiscordNotRunning = 2,
    Connected = 3,
    Error = 4
}

public sealed record PresenceConnectionStatus(
    PresenceDiagnosticState State,
    string? Detail = null);

public interface IPresenceService
{
    Task UpdatePresenceAsync(PresenceState state, CancellationToken ct = default);
    PresenceConnectionStatus GetDiagnosticStatus();
    Task<PresenceConnectionStatus> ReconnectAndVerifyAsync(CancellationToken ct = default);
}
