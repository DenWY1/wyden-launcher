using System.Text.Json;
using Wyden.Core.Interfaces;
using Microsoft.Data.Sqlite;

namespace Wyden.Infrastructure.Storage;

public sealed class PathService : IPathService
{
    private sealed record BootstrapConfig(string RootDirectory);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _bootstrapFilePath;

    public PathService()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var defaultRoot = Path.Combine(roaming, "Wyden");

        Directory.CreateDirectory(defaultRoot);
        _bootstrapFilePath = Path.Combine(defaultRoot, "bootstrap.json");

        RootDirectory = LoadConfiguredRoot(defaultRoot);
        EnsureDirectoriesExist();
    }

    public string RootDirectory { get; private set; }
    public string DatabaseFilePath => Path.Combine(RootDirectory, "wyden.db");
    public string SettingsFilePath => Path.Combine(RootDirectory, "settings.json");
    public string SyncProfileFilePath => Path.Combine(RootDirectory, "sync-profile.json");
    public string InstancesDirectory => Path.Combine(RootDirectory, "instances");
    public string AssetsDirectory => Path.Combine(RootDirectory, "assets");
    public string LibrariesDirectory => Path.Combine(RootDirectory, "libraries");
    public string VersionsDirectory => Path.Combine(RootDirectory, "versions");
    public string JavaDirectory => Path.Combine(RootDirectory, "java");
    public string SkinsDirectory => Path.Combine(RootDirectory, "skins");
    public string CapesCacheDirectory => Path.Combine(RootDirectory, "capes");
    public string BackupsDirectory => Path.Combine(RootDirectory, "backups");
    public string CacheDirectory => Path.Combine(RootDirectory, "cache");
    public string AssetPoolDirectory => Path.Combine(RootDirectory, "pool");
    public string ContentIconsCacheDirectory => Path.Combine(CacheDirectory, "content-icons");
    public string LogsDirectory => Path.Combine(RootDirectory, "logs");

    public string GetInstanceDirectory(string instanceFolderKey) =>
        Path.Combine(InstancesDirectory, SanitizeFolderName(instanceFolderKey));

    public string GetInstanceGameDirectory(string instanceFolderKey) =>
        GetInstanceDirectory(instanceFolderKey);

    public string GetInstanceModsDirectory(string instanceFolderKey) =>
        Path.Combine(GetInstanceGameDirectory(instanceFolderKey), "mods");

    public string GetInstanceManifestPath(string instanceFolderKey) =>
        Path.Combine(GetInstanceDirectory(instanceFolderKey), "instance.json");

    public string ResolveUniqueInstanceFolderName(string instanceName, string? currentFolderName = null)
    {
        var baseName = SanitizeFolderName(instanceName);
        if (!string.IsNullOrWhiteSpace(currentFolderName) &&
            string.Equals(SanitizeFolderName(currentFolderName), baseName, StringComparison.OrdinalIgnoreCase))
        {
            return baseName;
        }

        var candidate = baseName;
        var suffix = 2;
        while (Directory.Exists(Path.Combine(InstancesDirectory, candidate)))
        {
            candidate = $"{baseName} ({suffix})";
            suffix++;
        }

        return candidate;
    }

    public string RenameInstanceFolder(string oldFolderName, string newInstanceName)
    {
        var oldSafe = SanitizeFolderName(oldFolderName);
        var oldPath = Path.Combine(InstancesDirectory, oldSafe);
        var newSafe = SanitizeFolderName(newInstanceName);

        if (string.Equals(oldSafe, newSafe, StringComparison.Ordinal))
            return oldSafe;

        // Case-only rename on Windows needs an intermediate move
        if (string.Equals(oldSafe, newSafe, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(oldPath))
            {
                var tempPath = Path.Combine(InstancesDirectory, $".rename-{Guid.NewGuid():N}");
                try
                {
                    Directory.Move(oldPath, tempPath);
                    Directory.Move(tempPath, Path.Combine(InstancesDirectory, newSafe));
                }
                catch
                {
                    return oldSafe;
                }
            }

            return newSafe;
        }

        var targetName = ResolveUniqueInstanceFolderName(newInstanceName);
        var newPath = Path.Combine(InstancesDirectory, targetName);

        if (Directory.Exists(oldPath) && !Directory.Exists(newPath))
        {
            try
            {
                Directory.Move(oldPath, newPath);
                return targetName;
            }
            catch
            {
                // Keep old folder if locked by running Minecraft process
                return oldSafe;
            }
        }

        return targetName;
    }

    public string MigrateLegacyInstanceFolderIfNeeded(string instanceId, string instanceName, string? currentFolderName)
    {
        var targetName = !string.IsNullOrWhiteSpace(currentFolderName)
            ? SanitizeFolderName(currentFolderName)
            : ResolveUniqueInstanceFolderName(instanceName);

        var targetPath = Path.Combine(InstancesDirectory, targetName);
        var legacyRoot = Path.Combine(InstancesDirectory, SanitizeFolderName(instanceId));
        var legacyMc = Path.Combine(legacyRoot, ".minecraft");

        // Case 1: Migrate old GUID/.minecraft layout into instances/<InstanceName>/
        if (!string.Equals(legacyRoot, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(legacyMc) && !Directory.Exists(targetPath))
            {
                try
                {
                    Directory.Move(legacyMc, targetPath);
                    if (Directory.Exists(legacyRoot) && !Directory.EnumerateFileSystemEntries(legacyRoot).Any())
                        Directory.Delete(legacyRoot, false);
                }
                catch
                {
                    // Ignore if files are currently in use
                }
            }
            else if (Directory.Exists(legacyRoot) && !Directory.Exists(targetPath))
            {
                try
                {
                    Directory.Move(legacyRoot, targetPath);
                }
                catch
                {
                    // Ignore if files are currently in use
                }
            }
        }

        // Case 2: Flatten nested <InstanceName>/.minecraft if present
        var nestedMc = Path.Combine(targetPath, ".minecraft");
        if (Directory.Exists(nestedMc))
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(nestedMc))
                {
                    var name = Path.GetFileName(entry);
                    var dest = Path.Combine(targetPath, name);
                    if (Directory.Exists(entry) && !Directory.Exists(dest))
                        Directory.Move(entry, dest);
                    else if (File.Exists(entry) && !File.Exists(dest))
                        File.Move(entry, dest);
                }

                if (!Directory.EnumerateFileSystemEntries(nestedMc).Any())
                    Directory.Delete(nestedMc, false);
            }
            catch
            {
                // Ignore if locked
            }
        }

        return targetName;
    }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(InstancesDirectory);
        Directory.CreateDirectory(AssetsDirectory);
        Directory.CreateDirectory(LibrariesDirectory);
        Directory.CreateDirectory(VersionsDirectory);
        Directory.CreateDirectory(JavaDirectory);
        Directory.CreateDirectory(SkinsDirectory);
        Directory.CreateDirectory(CapesCacheDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(AssetPoolDirectory);
        Directory.CreateDirectory(ContentIconsCacheDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    public async Task RelocateRootAsync(string newRootDirectory, bool moveExistingData, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newRootDirectory))
            throw new ArgumentException("Путь к папке данных не может быть пустым.", nameof(newRootDirectory));

        var normalizedNew = Path.GetFullPath(newRootDirectory.Trim());
        var normalizedOld = Path.GetFullPath(RootDirectory);

        if (string.Equals(normalizedNew, normalizedOld, StringComparison.OrdinalIgnoreCase))
            return;

        if (normalizedNew.StartsWith(normalizedOld + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Нельзя перенести данные во вложенную подпапку текущего каталога.");

        SqliteConnection.ClearAllPools();
        Directory.CreateDirectory(normalizedNew);

        if (moveExistingData && Directory.Exists(normalizedOld))
        {
            await Task.Run(() => CopyDirectoryContents(normalizedOld, normalizedNew, ct), ct).ConfigureAwait(false);
        }

        RootDirectory = normalizedNew;
        EnsureDirectoriesExist();

        var bootstrapJson = JsonSerializer.Serialize(new BootstrapConfig(normalizedNew), JsonOptions);
        await File.WriteAllTextAsync(_bootstrapFilePath, bootstrapJson, ct).ConfigureAwait(false);
    }

    private string LoadConfiguredRoot(string fallbackRoot)
    {
        try
        {
            if (File.Exists(_bootstrapFilePath))
            {
                var json = File.ReadAllText(_bootstrapFilePath);
                var config = JsonSerializer.Deserialize<BootstrapConfig>(json, JsonOptions);
                if (!string.IsNullOrWhiteSpace(config?.RootDirectory))
                    return Path.GetFullPath(config.RootDirectory);
            }
        }
        catch
        {
            // Fall back to default AppData path if bootstrap file is unreadable.
        }

        return fallbackRoot;
    }

    private static void CopyDirectoryContents(string sourceDir, string targetDir, CancellationToken ct)
    {
        foreach (var filePath in Directory.EnumerateFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(filePath);
            if (string.Equals(fileName, "bootstrap.json", StringComparison.OrdinalIgnoreCase))
                continue;

            var destPath = Path.Combine(targetDir, fileName);
            File.Copy(filePath, destPath, overwrite: true);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var subName = Path.GetFileName(subDir);
            var destSub = Path.Combine(targetDir, subName);
            Directory.CreateDirectory(destSub);
            CopyDirectoryContents(subDir, destSub, ct);
        }
    }

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static string SanitizeFolderName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "Instance";

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = string.Concat(value.Trim().Select(c => invalid.Contains(c) || c < 32 ? '_' : c));
        cleaned = cleaned.TrimEnd('.', ' ').TrimStart(' ');

        if (string.IsNullOrWhiteSpace(cleaned))
            return "Instance";

        if (cleaned.Length > 80)
            cleaned = cleaned[..80].TrimEnd('.', ' ');

        if (WindowsReservedNames.Contains(cleaned))
            cleaned = $"{cleaned}_instance";

        return cleaned;
    }
}
