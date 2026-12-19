namespace Wyden.Core.Interfaces;

public interface IPathService
{
    string RootDirectory { get; }
    string DatabaseFilePath { get; }
    string SettingsFilePath { get; }
    string SyncProfileFilePath { get; }
    string InstancesDirectory { get; }
    string AssetsDirectory { get; }
    string LibrariesDirectory { get; }
    string VersionsDirectory { get; }
    string JavaDirectory { get; }
    string SkinsDirectory { get; }
    string CapesCacheDirectory { get; }
    string BackupsDirectory { get; }
    string CacheDirectory { get; }
    string AssetPoolDirectory { get; }
    string ContentIconsCacheDirectory { get; }
    string LogsDirectory { get; }

    string GetInstanceDirectory(string instanceFolderKey);
    string GetInstanceGameDirectory(string instanceFolderKey);
    string GetInstanceModsDirectory(string instanceFolderKey);
    string GetInstanceManifestPath(string instanceFolderKey);
    string ResolveUniqueInstanceFolderName(string instanceName, string? currentFolderName = null);
    string RenameInstanceFolder(string oldFolderName, string newInstanceName);
    string MigrateLegacyInstanceFolderIfNeeded(string instanceId, string instanceName, string? currentFolderName);
    void EnsureDirectoriesExist();
    Task RelocateRootAsync(string newRootDirectory, bool moveExistingData, CancellationToken ct = default);
}
