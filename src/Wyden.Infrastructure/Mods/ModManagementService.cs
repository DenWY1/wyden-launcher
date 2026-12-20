using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Storage;

namespace Wyden.Infrastructure.Mods;

public sealed class ModManagementService : IModManagementService
{
    private readonly IPathService _pathService;
    private readonly IModRepository _modRepository;
    private readonly IAssetPoolService _assetPool;
    private readonly IFileLinkService _fileLink;
    private readonly IInstanceManifestService _manifestService;

    public ModManagementService(
        IPathService pathService,
        IModRepository modRepository,
        IAssetPoolService assetPool,
        IFileLinkService fileLink,
        IInstanceManifestService manifestService)
    {
        _pathService = pathService;
        _modRepository = modRepository;
        _assetPool = assetPool;
        _fileLink = fileLink;
        _manifestService = manifestService;
    }

    public async Task<IReadOnlyList<InstalledModEntry>> ScanInstanceModsAsync(Instance instance, CancellationToken ct = default)
    {
        var modsDir = _pathService.GetInstanceModsDirectory(instance.EffectiveFolderKey);
        if (!Directory.Exists(modsDir))
            return [];

        var dbMods = await _modRepository.GetByInstanceAsync(instance.Id, ct).ConfigureAwait(false);
        var dbLookup = dbMods
            .GroupBy(m => NormalizeBaseFileName(m.FileName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        return await Task.Run(() =>
        {
            var results = new List<InstalledModEntry>();
            var files = Directory.EnumerateFiles(modsDir)
                .Where(f => f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var fullPath in files)
            {
                ct.ThrowIfCancellationRequested();
                var fi = new FileInfo(fullPath);
                var isEnabled = !fi.Name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                var baseKey = NormalizeBaseFileName(fi.Name);

                dbLookup.TryGetValue(baseKey, out var dbItem);
                var parsed = ModJarInspector.Inspect(fullPath);

                var fallbackName = StripModExtension(fi.Name);
                var displayName = !string.IsNullOrWhiteSpace(parsed.DisplayName)
                    ? parsed.DisplayName
                    : !string.IsNullOrWhiteSpace(dbItem?.DisplayName)
                        ? dbItem.DisplayName
                        : fallbackName;

                var version = !string.IsNullOrWhiteSpace(parsed.Version)
                    ? parsed.Version
                    : dbItem?.VersionNumber;

                results.Add(new InstalledModEntry(
                    Id: dbItem?.Id ?? baseKey,
                    InstanceId: instance.Id,
                    FullPath: fi.FullName,
                    FileName: fi.Name,
                    IsEnabled: isEnabled,
                    SizeBytes: fi.Length,
                    ModifiedAt: fi.LastWriteTimeUtc,
                    DisplayName: displayName,
                    ModId: parsed.ModId,
                    VersionNumber: version,
                    Description: parsed.Description,
                    Platform: dbItem?.Platform ?? ModPlatform.Local,
                    ProjectId: dbItem?.ProjectId,
                    VersionId: dbItem?.VersionId,
                    IconUrl: dbItem?.IconUrl,
                    ProvidedIds: parsed.ProvidedIds,
                    RequiredModIds: parsed.RequiredModIds,
                    PlatformDependencies: dbItem?.Dependencies ?? []));
            }

            return (IReadOnlyList<InstalledModEntry>)results
                .OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct).ConfigureAwait(false);
    }

    public async Task<InstalledModEntry> SetModEnabledAsync(Instance instance, InstalledModEntry mod, bool enabled, CancellationToken ct = default)
    {
        if (mod.IsEnabled == enabled || !File.Exists(mod.FullPath))
            return mod;

        var targetPath = enabled
            ? (mod.FullPath.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                ? mod.FullPath[..^9]
                : mod.FullPath)
            : (mod.FullPath.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                ? mod.FullPath
                : mod.FullPath + ".disabled");

        if (string.Equals(mod.FullPath, targetPath, StringComparison.OrdinalIgnoreCase))
            return mod;

        File.Move(mod.FullPath, targetPath, overwrite: true);
        var newFileName = Path.GetFileName(targetPath);

        await _modRepository.UpdateFileAndEnabledAsync(instance.Id, mod.FileName, newFileName, enabled, ct).ConfigureAwait(false);
        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);

        return mod with
        {
            FullPath = targetPath,
            FileName = newFileName,
            IsEnabled = enabled
        };
    }

    public IReadOnlyList<ModReverseDependencyWarning> FindReverseDependencies(
        IReadOnlyList<InstalledModEntry> allMods,
        IReadOnlyList<InstalledModEntry> modsToDelete)
    {
        if (modsToDelete.Count == 0)
            return [];

        var deletePaths = new HashSet<string>(modsToDelete.Select(m => m.FullPath), StringComparer.OrdinalIgnoreCase);

        // Build lookup from provided ModId / Platform ProjectId -> Target mod being deleted
        var targetByModId = new Dictionary<string, InstalledModEntry>(StringComparer.OrdinalIgnoreCase);
        var targetByProjectId = new Dictionary<string, InstalledModEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var target in modsToDelete)
        {
            if (!string.IsNullOrWhiteSpace(target.ModId))
                targetByModId[target.ModId] = target;

            foreach (var pid in target.ProvidedIds)
                targetByModId[pid] = target;

            if (!string.IsNullOrWhiteSpace(target.ProjectId))
                targetByProjectId[target.ProjectId] = target;
        }

        // Also know which ModIds are still provided by OTHER remaining mods (e.g. two mods providing same API)
        var remainingProvidedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remainingMods = allMods.Where(m => !deletePaths.Contains(m.FullPath)).ToList();
        foreach (var rem in remainingMods)
        {
            if (!string.IsNullOrWhiteSpace(rem.ModId)) remainingProvidedIds.Add(rem.ModId);
            foreach (var pid in rem.ProvidedIds) remainingProvidedIds.Add(pid);
        }

        var warnings = new List<ModReverseDependencyWarning>();
        var dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var remaining in remainingMods)
        {
            // 1. Check JAR-parsed mod IDs (fabric.mod.json / mods.toml / neoforge.mods.toml / mcmod.info)
            foreach (var reqId in remaining.RequiredModIds)
            {
                if (remainingProvidedIds.Contains(reqId))
                    continue;

                if (targetByModId.TryGetValue(reqId, out var target))
                {
                    var key = $"{target.FullPath}|{remaining.FullPath}";
                    if (dedup.Add(key))
                    {
                        warnings.Add(new ModReverseDependencyWarning(
                            target.DisplayName,
                            remaining.DisplayName,
                            remaining.FileName,
                            reqId));
                    }
                }
            }

            // 2. Check SQLite platform dependency metadata (Modrinth / CurseForge project IDs)
            foreach (var dep in remaining.PlatformDependencies)
            {
                if (dep.DependencyType != ModDependencyType.Required || string.IsNullOrWhiteSpace(dep.ProjectId))
                    continue;

                if (targetByProjectId.TryGetValue(dep.ProjectId, out var target))
                {
                    var key = $"{target.FullPath}|{remaining.FullPath}";
                    if (dedup.Add(key))
                    {
                        warnings.Add(new ModReverseDependencyWarning(
                            target.DisplayName,
                            remaining.DisplayName,
                            remaining.FileName,
                            dep.ProjectId));
                    }
                }
            }
        }

        return warnings;
    }

    public async Task<int> DeleteModsAsync(
        Instance instance,
        IReadOnlyList<InstalledModEntry> modsToDelete,
        bool moveToRecycleBin,
        CancellationToken ct = default)
    {
        var deletedCount = 0;

        foreach (var mod in modsToDelete)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(mod.FullPath))
            {
                await _modRepository.DeleteByFileNameAsync(instance.Id, mod.FileName, ct).ConfigureAwait(false);
                continue;
            }

            var removed = false;
            if (moveToRecycleBin)
            {
                removed = await Task.Run(() => WindowsRecycleBin.TryMoveToRecycleBin(mod.FullPath), ct).ConfigureAwait(false);
            }

            if (!removed && !moveToRecycleBin)
            {
                File.Delete(mod.FullPath);
                removed = !File.Exists(mod.FullPath);
            }
            else if (!removed && moveToRecycleBin)
            {
                // If Shell Recycle Bin failed (e.g. network drive without recycle bin), throw clear error rather than silently destroying file
                throw new IOException($"Не удалось переместить «{mod.FileName}» в корзину Windows. Попробуйте удалить файл навсегда или проверьте, не занят ли он запущенной игрой.");
            }

            if (removed)
            {
                await _modRepository.DeleteByFileNameAsync(instance.Id, mod.FileName, ct).ConfigureAwait(false);
                deletedCount++;
            }
        }

        if (deletedCount > 0)
            await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);

        return deletedCount;
    }

    public async Task<IReadOnlyList<string>> ImportModFilesAsync(
        Instance instance,
        IEnumerable<string> sourceFilePaths,
        CancellationToken ct = default)
    {
        var modsDir = _pathService.GetInstanceModsDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(modsDir);

        var imported = new List<string>();
        foreach (var src in sourceFilePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(src) || !File.Exists(src))
                continue;

            var name = Path.GetFileName(src);
            if (!name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var destPath = Path.Combine(modsDir, name);
            var pooled = await _assetPool.ImportLocalFileToPoolAsync(src, ct).ConfigureAwait(false);
            if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
                _fileLink.LinkOrCopy(pooled.PoolPath, destPath);

            var parsed = await Task.Run(() => ModJarInspector.Inspect(destPath), ct).ConfigureAwait(false);
            var isEnabled = !name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);

            await _modRepository.UpsertAsync(new ModItem
            {
                InstanceId = instance.Id,
                FileName = name,
                IsEnabled = isEnabled,
                DisplayName = !string.IsNullOrWhiteSpace(parsed.DisplayName) ? parsed.DisplayName : StripModExtension(name),
                VersionNumber = parsed.Version,
                ContentType = ModContentType.Mod,
                Platform = ModPlatform.Local,
                Sha1 = pooled.Sha1,
                Sha512 = pooled.Sha512,
                Murmur2 = pooled.Murmur2,
                InstalledAt = DateTimeOffset.UtcNow
            }, ct).ConfigureAwait(false);

            imported.Add(name);
        }

        if (imported.Count > 0)
            await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);

        return imported;
    }

    public async Task DeletePathAsync(string fullPath, bool moveToRecycleBin, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var isFile = File.Exists(fullPath);
        var isDir = Directory.Exists(fullPath);
        if (!isFile && !isDir)
            return;

        if (moveToRecycleBin)
        {
            var res = await Task.Run(() => WindowsRecycleBin.MoveToRecycleBin(fullPath), ct).ConfigureAwait(false);
            if (!res.Success)
            {
                var isSharing = res.ErrorCode == 0x20 ||
                                (res.Details?.Contains("0x20", StringComparison.OrdinalIgnoreCase) ?? false);
                throw new IOException(isSharing
                    ? $"Папка «{Path.GetFileName(fullPath)}» занята другим процессом (например, окном Проводника или фоновым процессом мода). Закройте его или снимите галочку корзины."
                    : $"Не удалось переместить «{Path.GetFileName(fullPath)}» в корзину Windows (код 0x{res.ErrorCode:X}). Попробуйте снять галочку корзины.");
            }
            return;
        }

        if (isFile)
            File.Delete(fullPath);
        else if (isDir)
            Directory.Delete(fullPath, recursive: true);
    }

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
