using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

/// <summary>
/// Локальный хостинг серверов Minecraft на ПК пользователя:
/// загрузка ядер (Paper, Purpur, Fabric, Vanilla, Forge, NeoForge), управление процессом JVM,
/// потоковая консоль, live-метрики, редактор server.properties, плагины/моды, игроки и ZIP-бэкапы.
/// </summary>
public interface ILocalServerHostService
{
    event EventHandler<LocalServerLogEventArgs>? LogReceived;
    event EventHandler<LocalServerStateChangedEventArgs>? StateChanged;

    Task<IReadOnlyList<LocalHostedServerConfig>> ListServersAsync(CancellationToken ct = default);

    Task<IReadOnlyList<string>> GetSupportedVersionsForCoreAsync(LocalServerCoreType core, CancellationToken ct = default);

    Task<LocalHostedServerConfig> CreateServerAsync(
        string name,
        LocalServerCoreType core,
        string minecraftVersion,
        int ramMb,
        int port,
        bool acceptEula,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default);

    Task SaveServerConfigAsync(LocalHostedServerConfig config, CancellationToken ct = default);

    Task DeleteServerAsync(string serverId, bool deleteFiles, CancellationToken ct = default);

    Task StartServerAsync(string serverId, IProgress<string>? statusProgress = null, CancellationToken ct = default);

    Task StopServerAsync(string serverId, bool forceKill = false, CancellationToken ct = default);

    Task RestartServerAsync(string serverId, CancellationToken ct = default);

    Task SendCommandAsync(string serverId, string command, CancellationToken ct = default);

    bool IsRunning(string serverId);

    LocalServerMetrics GetMetrics(string serverId);

    string GetServerDirectory(LocalHostedServerConfig config);

    Task<Dictionary<string, string>> ReadServerPropertiesAsync(LocalHostedServerConfig config, CancellationToken ct = default);

    Task WriteServerPropertiesAsync(
        LocalHostedServerConfig config,
        IReadOnlyDictionary<string, string> updates,
        CancellationToken ct = default);

    Task<IReadOnlyList<LocalServerFileEntry>> ListFilesAsync(
        LocalHostedServerConfig config,
        string? relativeSubDir = null,
        CancellationToken ct = default);

    Task<string> ReadTextFileAsync(
        LocalHostedServerConfig config,
        string relativePath,
        CancellationToken ct = default);

    Task WriteTextFileAsync(
        LocalHostedServerConfig config,
        string relativePath,
        string content,
        CancellationToken ct = default);

    Task CreateDirectoryAsync(
        LocalHostedServerConfig config,
        string relativeParentDir,
        string folderName,
        CancellationToken ct = default);

    Task CreateEmptyFileAsync(
        LocalHostedServerConfig config,
        string relativeParentDir,
        string fileName,
        CancellationToken ct = default);

    Task RenameEntryAsync(
        LocalHostedServerConfig config,
        string relativePath,
        string newName,
        CancellationToken ct = default);

    Task MoveEntryAsync(
        LocalHostedServerConfig config,
        string sourceRelativePath,
        string destinationRelativeDir,
        CancellationToken ct = default);

    Task DuplicateEntryAsync(
        LocalHostedServerConfig config,
        string relativePath,
        CancellationToken ct = default);

    Task DeleteEntriesAsync(
        LocalHostedServerConfig config,
        IEnumerable<string> relativePaths,
        CancellationToken ct = default);

    Task<string> ArchiveEntriesToZipAsync(
        LocalHostedServerConfig config,
        string relativeParentDir,
        IEnumerable<string> relativePaths,
        string? archiveName = null,
        CancellationToken ct = default);

    Task ExtractZipAsync(
        LocalHostedServerConfig config,
        string zipRelativePath,
        string? targetRelativeDir = null,
        CancellationToken ct = default);

    Task<int> UploadFilesAsync(
        LocalHostedServerConfig config,
        string relativeTargetDir,
        IEnumerable<string> sourceHostPaths,
        CancellationToken ct = default);

    Task<IReadOnlyList<LocalServerFileEntry>> ListPluginsOrModsAsync(
        LocalHostedServerConfig config,
        CancellationToken ct = default);

    Task<IReadOnlyList<string>> ImportPluginsOrModsAsync(
        LocalHostedServerConfig config,
        IEnumerable<string> jarPaths,
        CancellationToken ct = default);

    Task<IReadOnlyList<LocalServerBackupInfo>> ListBackupsAsync(
        LocalHostedServerConfig config,
        CancellationToken ct = default);

    Task<LocalServerBackupInfo> CreateWorldBackupAsync(
        LocalHostedServerConfig config,
        CancellationToken ct = default);

    Task RestoreWorldBackupAsync(
        LocalHostedServerConfig config,
        string backupZipPath,
        CancellationToken ct = default);

    Task<IReadOnlyList<LocalServerPlayerEntry>> ReadPlayersAsync(
        LocalHostedServerConfig config,
        CancellationToken ct = default);

    Task<ServerCoreSwitchPlan> AnalyzeCoreSwitchAsync(
        LocalHostedServerConfig config,
        LocalServerCoreType targetCore,
        string targetMcVersion,
        CancellationToken ct = default);

    Task ApplyConflictFixesAsync(
        LocalHostedServerConfig config,
        ServerCoreSwitchOptions options,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default);

    Task UpdateCoreVersionAsync(
        LocalHostedServerConfig config,
        LocalServerCoreType newCore,
        string newMcVersion,
        IProgress<string>? statusProgress = null,
        ServerCoreSwitchOptions? switchOptions = null,
        CancellationToken ct = default);

    Task StopAllServersAsync();
}
