using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public sealed record ParsedModMetadata(
    string? ModId,
    string? DisplayName,
    string? Version,
    string? Description,
    IReadOnlyList<string> ProvidedIds,
    IReadOnlyList<string> RequiredModIds);

public sealed record InstalledModEntry(
    string Id,
    string InstanceId,
    string FullPath,
    string FileName,
    bool IsEnabled,
    long SizeBytes,
    DateTimeOffset ModifiedAt,
    string DisplayName,
    string? ModId,
    string? VersionNumber,
    string? Description,
    ModPlatform Platform,
    string? ProjectId,
    string? VersionId,
    string? IconUrl,
    IReadOnlyList<string> ProvidedIds,
    IReadOnlyList<string> RequiredModIds,
    IReadOnlyList<ModDependencyRef> PlatformDependencies);

public sealed record ModReverseDependencyWarning(
    string TargetModName,
    string DependentModName,
    string DependentFileName,
    string Reason);

public interface IModRepository
{
    Task<IReadOnlyList<ModItem>> GetByInstanceAsync(string instanceId, CancellationToken ct = default);
    Task UpsertAsync(ModItem mod, CancellationToken ct = default);
    Task UpdateFileAndEnabledAsync(string instanceId, string oldFileName, string newFileName, bool isEnabled, CancellationToken ct = default);
    Task DeleteByFileNameAsync(string instanceId, string fileName, CancellationToken ct = default);
}

public interface IModManagementService
{
    Task<IReadOnlyList<InstalledModEntry>> ScanInstanceModsAsync(Instance instance, CancellationToken ct = default);

    Task<InstalledModEntry> SetModEnabledAsync(Instance instance, InstalledModEntry mod, bool enabled, CancellationToken ct = default);

    IReadOnlyList<ModReverseDependencyWarning> FindReverseDependencies(
        IReadOnlyList<InstalledModEntry> allMods,
        IReadOnlyList<InstalledModEntry> modsToDelete);

    Task<int> DeleteModsAsync(
        Instance instance,
        IReadOnlyList<InstalledModEntry> modsToDelete,
        bool moveToRecycleBin,
        CancellationToken ct = default);

    Task<IReadOnlyList<string>> ImportModFilesAsync(
        Instance instance,
        IEnumerable<string> sourceFilePaths,
        CancellationToken ct = default);

    Task DeletePathAsync(string fullPath, bool moveToRecycleBin, CancellationToken ct = default);
}
