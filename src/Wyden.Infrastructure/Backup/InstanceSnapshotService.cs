using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Mods;
using Wyden.Infrastructure.Storage;

namespace Wyden.Infrastructure.Backup;

public sealed class InstanceSnapshotService : IInstanceSnapshotService
{
    private const string SnapshotsFolderName = ".wyden-snapshots";
    private const string BisectSessionFileName = ".wyden-bisect.json";
    private const int MaxAutoSnapshotsToKeep = 10;

    private static readonly Regex SafeIdRegex = new(@"^[A-Za-z0-9_-]{4,64}$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly IPathService _pathService;
    private readonly IModRepository _modRepository;
    private readonly IInstanceRepository _instanceRepository;
    private readonly IInstanceManifestService _manifestService;
    private readonly IAssetPoolService _assetPool;
    private readonly IFileLinkService _fileLink;

    public InstanceSnapshotService(
        IPathService pathService,
        IModRepository modRepository,
        IInstanceRepository instanceRepository,
        IInstanceManifestService manifestService,
        IAssetPoolService assetPool,
        IFileLinkService fileLink)
    {
        _pathService = pathService;
        _modRepository = modRepository;
        _instanceRepository = instanceRepository;
        _manifestService = manifestService;
        _assetPool = assetPool;
        _fileLink = fileLink;
    }

    public async Task<IReadOnlyList<InstanceSnapshot>> ListSnapshotsAsync(Instance instance, CancellationToken ct = default)
    {
        var snapshotsDir = GetSnapshotsDir(instance);
        if (!Directory.Exists(snapshotsDir))
            return [];

        return await Task.Run<IReadOnlyList<InstanceSnapshot>>(() =>
        {
            var list = new List<InstanceSnapshot>();
            foreach (var file in Directory.EnumerateFiles(snapshotsDir, "*.json"))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var text = File.ReadAllText(file, Encoding.UTF8);
                    var snap = JsonSerializer.Deserialize<InstanceSnapshot>(text, JsonOptions);
                    if (snap is not null && !string.IsNullOrWhiteSpace(snap.Id))
                        list.Add(snap);
                }
                catch
                {
                    // Skip unreadable or partially written files
                }
            }

            return list
                .OrderByDescending(s => s.CreatedAt)
                .ToList();
        }, ct).ConfigureAwait(false);
    }

    public async Task<InstanceSnapshot> CreateSnapshotAsync(
        Instance instance,
        string name,
        string? note = null,
        bool isAuto = false,
        bool includeConfigs = false,
        CancellationToken ct = default)
    {
        var snapshotsDir = GetSnapshotsDir(instance);
        Directory.CreateDirectory(snapshotsDir);

        var modsDir = _pathService.GetInstanceModsDirectory(instance.EffectiveFolderKey);
        var dbMods = await _modRepository.GetByInstanceAsync(instance.Id, ct).ConfigureAwait(false);
        var dbByBase = BuildDbLookup(dbMods);

        var entries = new List<InstanceSnapshotModEntry>();
        if (Directory.Exists(modsDir))
        {
            var modFiles = Directory.EnumerateFiles(modsDir)
                .Where(IsModFilePath)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var fullPath in modFiles)
            {
                ct.ThrowIfCancellationRequested();
                var actualName = Path.GetFileName(fullPath);
                var isEnabled = !actualName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                var baseName = NormalizeBaseFileName(actualName);

                var pooled = await _assetPool.ImportLocalFileToPoolAsync(fullPath, ct).ConfigureAwait(false);
                dbByBase.TryGetValue(baseName, out var dbItem);
                var parsed = await Task.Run(() => ModJarInspector.Inspect(fullPath), ct).ConfigureAwait(false);

                var displayName = !string.IsNullOrWhiteSpace(parsed.DisplayName)
                    ? parsed.DisplayName
                    : !string.IsNullOrWhiteSpace(dbItem?.DisplayName)
                        ? dbItem.DisplayName
                        : StripModExtension(baseName);

                var version = !string.IsNullOrWhiteSpace(parsed.Version)
                    ? parsed.Version
                    : dbItem?.VersionNumber;

                entries.Add(new InstanceSnapshotModEntry
                {
                    FileName = baseName,
                    IsEnabled = isEnabled,
                    DisplayName = displayName,
                    VersionNumber = version,
                    Platform = dbItem?.Platform ?? ModPlatform.Local,
                    ProjectId = dbItem?.ProjectId,
                    VersionId = dbItem?.VersionId,
                    IconUrl = dbItem?.IconUrl,
                    Sha512 = pooled.Sha512,
                    Sha1 = pooled.Sha1,
                    Murmur2 = pooled.Murmur2
                });
            }
        }

        var snapshotId = $"{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        var hasConfigArchive = false;

        if (includeConfigs)
        {
            var configDir = Path.Combine(_pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey), "config");
            if (Directory.Exists(configDir) && Directory.EnumerateFiles(configDir, "*", SearchOption.AllDirectories).Any())
            {
                var configZipPath = GetConfigArchivePath(snapshotsDir, snapshotId);
                await CreateConfigArchiveAsync(configDir, configZipPath, ct).ConfigureAwait(false);
                hasConfigArchive = File.Exists(configZipPath);
            }
        }

        var trimmedName = string.IsNullOrWhiteSpace(name)
            ? $"Snapshot {DateTime.Now:dd.MM.yyyy HH:mm}"
            : name.Trim();

        var snapshot = new InstanceSnapshot
        {
            Id = snapshotId,
            InstanceId = instance.Id,
            Name = trimmedName,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            IsAuto = isAuto,
            CreatedAt = DateTimeOffset.UtcNow,
            MinecraftVersion = instance.MinecraftVersion,
            LoaderType = instance.LoaderType,
            LoaderVersion = instance.LoaderVersion,
            HasConfigArchive = hasConfigArchive,
            Mods = entries
        };

        var jsonPath = GetSnapshotJsonPath(snapshotsDir, snapshotId);
        await WriteJsonAtomicAsync(jsonPath, snapshot, ct).ConfigureAwait(false);

        if (isAuto)
            await PruneOldAutoSnapshotsAsync(instance, snapshotsDir, ct).ConfigureAwait(false);

        return snapshot;
    }

    public async Task<InstanceSnapshotDiff> ComputeDiffAsync(
        Instance instance,
        InstanceSnapshot snapshot,
        CancellationToken ct = default)
    {
        var modsDir = _pathService.GetInstanceModsDirectory(instance.EffectiveFolderKey);
        var dbMods = await _modRepository.GetByInstanceAsync(instance.Id, ct).ConfigureAwait(false);
        var dbByBase = BuildDbLookup(dbMods);

        return await Task.Run(() =>
        {
            var currentMap = new Dictionary<string, (bool IsEnabled, string Sha512, string DisplayName)>(StringComparer.OrdinalIgnoreCase);

            if (Directory.Exists(modsDir))
            {
                foreach (var fullPath in Directory.EnumerateFiles(modsDir).Where(IsModFilePath))
                {
                    ct.ThrowIfCancellationRequested();
                    var actualName = Path.GetFileName(fullPath);
                    var isEnabled = !actualName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                    var baseName = NormalizeBaseFileName(actualName);
                    var sha512 = HashingHelper.ComputeSha512(fullPath);

                    dbByBase.TryGetValue(baseName, out var dbItem);
                    var parsed = ModJarInspector.Inspect(fullPath);
                    var display = !string.IsNullOrWhiteSpace(parsed.DisplayName)
                        ? parsed.DisplayName
                        : !string.IsNullOrWhiteSpace(dbItem?.DisplayName)
                            ? dbItem.DisplayName
                            : StripModExtension(baseName);

                    currentMap[baseName] = (isEnabled, sha512, display);
                }
            }

            var snapMap = snapshot.Mods
                .GroupBy(m => NormalizeBaseFileName(m.FileName), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var added = new List<string>();
            var removed = new List<string>();
            var changed = new List<string>();

            foreach (var (baseName, cur) in currentMap)
            {
                if (!snapMap.TryGetValue(baseName, out var snapEntry))
                {
                    added.Add(cur.DisplayName);
                    continue;
                }

                var stateDiff = cur.IsEnabled != snapEntry.IsEnabled;
                var hashDiff = !string.IsNullOrWhiteSpace(snapEntry.Sha512) &&
                               !string.Equals(cur.Sha512, snapEntry.Sha512, StringComparison.OrdinalIgnoreCase);

                if (stateDiff || hashDiff)
                    changed.Add(cur.DisplayName);
            }

            foreach (var (baseName, snapEntry) in snapMap)
            {
                if (!currentMap.ContainsKey(baseName))
                {
                    var label = !string.IsNullOrWhiteSpace(snapEntry.DisplayName)
                        ? snapEntry.DisplayName
                        : StripModExtension(baseName);
                    removed.Add(label);
                }
            }

            added.Sort(StringComparer.OrdinalIgnoreCase);
            removed.Sort(StringComparer.OrdinalIgnoreCase);
            changed.Sort(StringComparer.OrdinalIgnoreCase);

            var mcChanged = !string.Equals(instance.MinecraftVersion, snapshot.MinecraftVersion, StringComparison.OrdinalIgnoreCase);
            var loaderChanged = instance.LoaderType != snapshot.LoaderType ||
                                !string.Equals(instance.LoaderVersion ?? string.Empty, snapshot.LoaderVersion ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            return new InstanceSnapshotDiff(added, removed, changed, mcChanged, loaderChanged);
        }, ct).ConfigureAwait(false);
    }

    public async Task<SnapshotRestoreResult> RestoreSnapshotAsync(
        Instance instance,
        string snapshotId,
        CancellationToken ct = default)
    {
        ValidateSnapshotId(snapshotId);
        var snapshotsDir = GetSnapshotsDir(instance);
        var jsonPath = GetSnapshotJsonPath(snapshotsDir, snapshotId);

        if (!File.Exists(jsonPath))
            throw new FileNotFoundException($"Снапшот «{snapshotId}» не найден.", jsonPath);

        var jsonText = await File.ReadAllTextAsync(jsonPath, Encoding.UTF8, ct).ConfigureAwait(false);
        var snapshot = JsonSerializer.Deserialize<InstanceSnapshot>(jsonText, JsonOptions)
            ?? throw new InvalidDataException($"Файл снапшота «{snapshotId}» повреждён.");

        var modsDir = _pathService.GetInstanceModsDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(modsDir);

        var desiredByBase = new Dictionary<string, InstanceSnapshotModEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var modEntry in snapshot.Mods)
        {
            var safeName = SanitizeSnapshotModFileName(modEntry.FileName);
            var baseName = NormalizeBaseFileName(safeName);
            desiredByBase.TryAdd(baseName, modEntry);
        }

        var removedExtraCount = 0;
        var restoredCount = 0;
        var missingPoolFiles = new List<string>();
        var existingByBase = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        await Task.Run(() =>
        {
            var extraFiles = new List<string>();
            foreach (var fullPath in Directory.EnumerateFiles(modsDir).Where(IsModFilePath))
            {
                ct.ThrowIfCancellationRequested();
                var baseName = NormalizeBaseFileName(Path.GetFileName(fullPath));
                if (!desiredByBase.ContainsKey(baseName))
                {
                    extraFiles.Add(fullPath);
                }
                else
                {
                    if (!existingByBase.TryGetValue(baseName, out var paths))
                    {
                        paths = [];
                        existingByBase[baseName] = paths;
                    }
                    paths.Add(fullPath);
                }
            }

            // Pre-resolve every desired mod before deleting anything from disk so missing pool files never wipe mods.
            var restorePlan = new List<(string BaseName, InstanceSnapshotModEntry Entry, string TargetPath, string? MatchingExisting, string? PoolPath, List<string> ExistingPaths)>();
            foreach (var (baseName, entry) in desiredByBase)
            {
                ct.ThrowIfCancellationRequested();
                var targetFileName = entry.IsEnabled ? baseName : baseName + ".disabled";
                var targetPath = ZipSlipGuard.GetSafeExtractPath(modsDir, targetFileName);

                existingByBase.TryGetValue(baseName, out var existingPaths);
                existingPaths ??= [];

                string? matchingExistingPath = null;
                foreach (var p in existingPaths)
                {
                    if (!File.Exists(p)) continue;
                    if (!string.IsNullOrWhiteSpace(entry.Sha512))
                    {
                        var curHash = HashingHelper.ComputeSha512(p);
                        if (string.Equals(curHash, entry.Sha512, StringComparison.OrdinalIgnoreCase))
                        {
                            matchingExistingPath = p;
                            break;
                        }
                    }
                }

                var poolPath = matchingExistingPath is null
                    ? _assetPool.TryGetPoolFilePath(entry.Sha512)
                    : null;

                if (matchingExistingPath is null && poolPath is null)
                {
                    missingPoolFiles.Add(baseName);
                    continue;
                }

                restorePlan.Add((baseName, entry, targetPath, matchingExistingPath, poolPath, existingPaths));
            }

            if (desiredByBase.Count > 0 && restorePlan.Count == 0 && missingPoolFiles.Count == desiredByBase.Count)
            {
                throw new InvalidOperationException(
                    "Ни один из модов снапшота не найден в локальном кэше. Восстановление отменено, текущие моды не изменены.");
            }

            foreach (var extra in extraFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(extra))
                {
                    File.Delete(extra);
                    removedExtraCount++;
                }
            }

            foreach (var item in restorePlan)
            {
                ct.ThrowIfCancellationRequested();
                if (item.MatchingExisting is not null)
                {
                    foreach (var other in item.ExistingPaths)
                    {
                        if (!string.Equals(other, item.MatchingExisting, StringComparison.OrdinalIgnoreCase) && File.Exists(other))
                            File.Delete(other);
                    }

                    if (!string.Equals(item.MatchingExisting, item.TargetPath, StringComparison.OrdinalIgnoreCase))
                        File.Move(item.MatchingExisting, item.TargetPath, overwrite: true);

                    restoredCount++;
                    continue;
                }

                foreach (var old in item.ExistingPaths)
                {
                    if (File.Exists(old))
                        File.Delete(old);
                }

                _fileLink.LinkOrCopy(item.PoolPath!, item.TargetPath);
                restoredCount++;
            }
        }, ct).ConfigureAwait(false);

        // Synchronize SQLite installed_mods rows for ModContentType.Mod without duplicating IDs
        var existingDb = await _modRepository.GetByInstanceAsync(instance.Id, ct).ConfigureAwait(false);
        var existingDbByBase = new Dictionary<string, ModItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in existingDb)
        {
            if (row.ContentType != ModContentType.Mod)
                continue;

            var rowBase = NormalizeBaseFileName(row.FileName);
            if (!existingDbByBase.ContainsKey(rowBase) || row.Platform != ModPlatform.Local)
                existingDbByBase[rowBase] = row;
        }

        var missingSet = new HashSet<string>(missingPoolFiles, StringComparer.OrdinalIgnoreCase);
        foreach (var row in existingDb)
        {
            if (row.ContentType != ModContentType.Mod)
                continue;

            var rowBase = NormalizeBaseFileName(row.FileName);
            if (!desiredByBase.TryGetValue(rowBase, out var targetEntry) || missingSet.Contains(rowBase))
            {
                await _modRepository.DeleteByFileNameAsync(instance.Id, row.FileName, ct).ConfigureAwait(false);
                continue;
            }

            var targetName = targetEntry.IsEnabled ? rowBase : rowBase + ".disabled";
            if (!string.Equals(row.FileName, targetName, StringComparison.OrdinalIgnoreCase))
                await _modRepository.DeleteByFileNameAsync(instance.Id, row.FileName, ct).ConfigureAwait(false);
        }

        foreach (var (baseName, entry) in desiredByBase)
        {
            if (missingSet.Contains(baseName))
                continue;

            var actualFileName = entry.IsEnabled ? baseName : baseName + ".disabled";
            existingDbByBase.TryGetValue(baseName, out var prevRow);
            var reuseDeps = prevRow is not null &&
                            !string.IsNullOrWhiteSpace(entry.Sha512) &&
                            string.Equals(prevRow.Sha512, entry.Sha512, StringComparison.OrdinalIgnoreCase)
                ? prevRow.Dependencies.ToList()
                : [];

            await _modRepository.UpsertAsync(new ModItem
            {
                Id = prevRow?.Id ?? $"{instance.Id}:{baseName.ToLowerInvariant()}",
                InstanceId = instance.Id,
                FileName = actualFileName,
                IsEnabled = entry.IsEnabled,
                DisplayName = !string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.DisplayName : StripModExtension(baseName),
                VersionNumber = entry.VersionNumber,
                ContentType = ModContentType.Mod,
                Platform = entry.Platform,
                ProjectId = entry.ProjectId,
                VersionId = entry.VersionId,
                IconUrl = entry.IconUrl,
                Sha1 = entry.Sha1,
                Sha512 = entry.Sha512,
                Murmur2 = entry.Murmur2,
                Dependencies = reuseDeps,
                InstalledAt = prevRow?.InstalledAt ?? DateTimeOffset.UtcNow
            }, ct).ConfigureAwait(false);
        }

        // Optional config/ restore (Zip Slip protected + atomic swap)
        var restoredConfigs = false;
        var configZipPath = GetConfigArchivePath(snapshotsDir, snapshotId);
        if (snapshot.HasConfigArchive && File.Exists(configZipPath))
        {
            var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
            await RestoreConfigArchiveAsync(gameDir, configZipPath, ct).ConfigureAwait(false);
            restoredConfigs = true;
        }

        // Restore Minecraft & loader metadata
        instance.MinecraftVersion = snapshot.MinecraftVersion;
        instance.LoaderType = snapshot.LoaderType;
        instance.LoaderVersion = snapshot.LoaderVersion;

        await _instanceRepository.UpsertInstanceAsync(instance, ct).ConfigureAwait(false);
        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);

        return new SnapshotRestoreResult(restoredCount, removedExtraCount, restoredConfigs, missingPoolFiles);
    }

    public Task DeleteSnapshotAsync(Instance instance, string snapshotId, CancellationToken ct = default)
    {
        ValidateSnapshotId(snapshotId);
        ct.ThrowIfCancellationRequested();

        var snapshotsDir = GetSnapshotsDir(instance);
        var jsonPath = GetSnapshotJsonPath(snapshotsDir, snapshotId);
        var configZipPath = GetConfigArchivePath(snapshotsDir, snapshotId);

        if (File.Exists(jsonPath))
            File.Delete(jsonPath);

        if (File.Exists(configZipPath))
            File.Delete(configZipPath);

        return Task.CompletedTask;
    }

    private async Task PruneOldAutoSnapshotsAsync(Instance instance, string snapshotsDir, CancellationToken ct)
    {
        try
        {
            var protectedId = TryReadActiveBisectBaselineId(instance);
            var all = await ListSnapshotsAsync(instance, ct).ConfigureAwait(false);
            var excessAuto = all
                .Where(s => s.IsAuto && !string.Equals(s.Id, protectedId, StringComparison.OrdinalIgnoreCase))
                .Skip(MaxAutoSnapshotsToKeep)
                .ToList();

            foreach (var old in excessAuto)
                await DeleteSnapshotAsync(instance, old.Id, ct).ConfigureAwait(false);
        }
        catch
        {
            // Pruning is best-effort
        }
    }

    private string? TryReadActiveBisectBaselineId(Instance instance)
    {
        try
        {
            var bisectPath = Path.Combine(_pathService.GetInstanceDirectory(instance.EffectiveFolderKey), BisectSessionFileName);
            if (!File.Exists(bisectPath))
                return null;

            var session = JsonSerializer.Deserialize<ModBisectSession>(File.ReadAllText(bisectPath, Encoding.UTF8), JsonOptions);
            return session?.BaselineSnapshotId;
        }
        catch
        {
            return null;
        }
    }

    private static async Task CreateConfigArchiveAsync(string configDir, string destinationZipPath, CancellationToken ct)
    {
        var tempZip = $"{destinationZipPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await Task.Run(() =>
            {
                using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
                {
                    foreach (var file in Directory.EnumerateFiles(configDir, "*", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Path.GetFileName(file).EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var rel = Path.GetRelativePath(configDir, file).Replace('\\', '/');
                        zip.CreateEntryFromFile(file, rel, CompressionLevel.Optimal);
                    }
                }

                File.Move(tempZip, destinationZipPath, overwrite: true);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                try { File.Delete(tempZip); } catch { /* ignore */ }
            }
        }
    }

    private static async Task RestoreConfigArchiveAsync(string gameDir, string zipPath, CancellationToken ct)
    {
        var targetConfigDir = Path.Combine(gameDir, "config");
        var stagingDir = Path.Combine(gameDir, $".config-restore-{Guid.NewGuid():N}");

        await Task.Run(() =>
        {
            Directory.CreateDirectory(stagingDir);
            try
            {
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    foreach (var entry in zip.Entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (string.IsNullOrEmpty(entry.Name))
                            continue;

                        var safeDest = ZipSlipGuard.GetSafeExtractPath(stagingDir, entry.FullName);
                        var dir = Path.GetDirectoryName(safeDest);
                        if (!string.IsNullOrWhiteSpace(dir))
                            Directory.CreateDirectory(dir);
                        entry.ExtractToFile(safeDest, overwrite: true);
                    }
                }

                string? rollbackDir = null;
                if (Directory.Exists(targetConfigDir))
                {
                    rollbackDir = Path.Combine(gameDir, $".config-prev-{Guid.NewGuid():N}");
                    Directory.Move(targetConfigDir, rollbackDir);
                }

                try
                {
                    Directory.Move(stagingDir, targetConfigDir);
                }
                catch
                {
                    if (rollbackDir is not null && Directory.Exists(rollbackDir) && !Directory.Exists(targetConfigDir))
                        Directory.Move(rollbackDir, targetConfigDir);
                    throw;
                }

                if (rollbackDir is not null && Directory.Exists(rollbackDir))
                {
                    try { Directory.Delete(rollbackDir, recursive: true); } catch { /* ignore */ }
                }
            }
            catch
            {
                if (Directory.Exists(stagingDir))
                {
                    try { Directory.Delete(stagingDir, recursive: true); } catch { /* ignore */ }
                }
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonAtomicAsync<T>(string destinationPath, T payload, CancellationToken ct)
    {
        var tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
        File.Move(tempPath, destinationPath, overwrite: true);
    }

    private string GetSnapshotsDir(Instance instance) =>
        Path.Combine(_pathService.GetInstanceDirectory(instance.EffectiveFolderKey), SnapshotsFolderName);

    private static string GetSnapshotJsonPath(string snapshotsDir, string snapshotId) =>
        Path.Combine(snapshotsDir, $"{snapshotId}.json");

    private static string GetConfigArchivePath(string snapshotsDir, string snapshotId) =>
        Path.Combine(snapshotsDir, $"{snapshotId}.config.zip");

    private static void ValidateSnapshotId(string snapshotId)
    {
        if (string.IsNullOrWhiteSpace(snapshotId) || !SafeIdRegex.IsMatch(snapshotId))
            throw new ArgumentException("Некорректный идентификатор снапшота.", nameof(snapshotId));
    }

    private static Dictionary<string, ModItem> BuildDbLookup(IReadOnlyList<ModItem> dbMods)
    {
        var dict = new Dictionary<string, ModItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in dbMods)
        {
            if (item.ContentType != ModContentType.Mod)
                continue;

            var key = NormalizeBaseFileName(item.FileName);
            if (!dict.ContainsKey(key) || item.Platform != ModPlatform.Local)
                dict[key] = item;
        }
        return dict;
    }

    private static string SanitizeSnapshotModFileName(string? fileName)
    {
        var normalized = (fileName ?? string.Empty).Replace('\\', '/');
        var name = Path.GetFileName(normalized).Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || !IsModFilePath(name))
            throw new InvalidDataException($"Недопустимое имя файла мода в снапшоте: '{fileName}'.");
        return name;
    }

    private static bool IsModFilePath(string fullPath) =>
        fullPath.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
        fullPath.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeBaseFileName(string fileName) =>
        fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^9]
            : fileName;

    private static string StripModExtension(string fileName) =>
        fileName.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^13]
            : fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^4]
                : fileName;
}
