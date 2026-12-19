namespace Wyden.Core.Interfaces;

public sealed record WorldBackupInfo(string FileName, string FullPath, string WorldName, long SizeBytes, DateTimeOffset CreatedAt);

public sealed record InstanceExportOptions(
    bool IncludeMods = true,
    bool IncludeConfigs = true,
    bool IncludeResourcePacks = true,
    bool IncludeShaderPacks = true,
    bool IncludeWorlds = false,
    bool IncludeOptions = true,
    bool IncludeServersDat = false,
    bool IncludeScreenshots = false)
{
    public static InstanceExportOptions All { get; } = new(
        IncludeMods: true,
        IncludeConfigs: true,
        IncludeResourcePacks: true,
        IncludeShaderPacks: true,
        IncludeWorlds: true,
        IncludeOptions: true,
        IncludeServersDat: true,
        IncludeScreenshots: true);

    public bool HasAnySelection =>
        IncludeMods || IncludeConfigs || IncludeResourcePacks || IncludeShaderPacks ||
        IncludeWorlds || IncludeOptions || IncludeServersDat || IncludeScreenshots;
}

public interface IBackupService
{
    Task<IReadOnlyList<WorldBackupInfo>> ListWorldBackupsAsync(string instanceId, CancellationToken ct = default);
    Task<WorldBackupInfo> CreateWorldBackupAsync(string instanceId, string worldFolderName, CancellationToken ct = default);
    Task RestoreWorldBackupAsync(string instanceId, string backupFilePath, CancellationToken ct = default);
    Task ExportInstanceAsync(
        string instanceId,
        string destinationArchivePath,
        bool asMrpack,
        InstanceExportOptions? options = null,
        CancellationToken ct = default);
}
