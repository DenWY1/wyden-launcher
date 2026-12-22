using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public sealed record PooledAssetInfo(
    string PoolPath,
    string Sha512,
    string Sha1,
    uint Murmur2,
    long SizeBytes);

/// <summary>
/// Связывание файлов из общего пула в папку сборки через NTFS hardlink (без прав администратора)
/// с автоматическим fallback на копирование при разных томах/ФС. Symlink не используется.
/// </summary>
public interface IFileLinkService
{
    bool LinkOrCopy(string sourcePoolPath, string destinationPath);
}

/// <summary>
/// Общий content-addressed пул файлов (pool/&lt;sha512[..2]&gt;/&lt;sha512&gt;).
/// </summary>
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

/// <summary>
/// Чтение и атомарная запись версионируемого манифеста instances/&lt;Folder&gt;/instance.json.
/// </summary>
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

/// <summary>
/// Контракт сервиса статусов активности (Discord Rich Presence).
/// </summary>
public interface IPresenceService
{
    Task UpdatePresenceAsync(PresenceState state, CancellationToken ct = default);
    PresenceConnectionStatus GetDiagnosticStatus();
    Task<PresenceConnectionStatus> ReconnectAndVerifyAsync(CancellationToken ct = default);
}
