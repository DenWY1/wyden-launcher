using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Storage;

namespace Wyden.Infrastructure.Backup;

public sealed class BackupService : IBackupService
{
    private const string WorldMarkerEntryName = ".wyden-world.txt";

    private static readonly Regex BackupNameRegex = new(@"^(.+)_(\d{8}-\d{6})\.zip$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IPathService _pathService;
    private readonly IInstanceRepository _instanceRepository;
    private readonly IInstanceManifestService _manifestService;

    public BackupService(
        IPathService pathService,
        IInstanceRepository instanceRepository,
        IInstanceManifestService manifestService)
    {
        _pathService = pathService;
        _instanceRepository = instanceRepository;
        _manifestService = manifestService;
    }

    public async Task<IReadOnlyList<WorldBackupInfo>> ListWorldBackupsAsync(string instanceId, CancellationToken ct = default)
    {
        var instance = await _instanceRepository.GetInstanceByIdAsync(instanceId, ct).ConfigureAwait(false);
        if (instance is null) return [];

        return await Task.Run<IReadOnlyList<WorldBackupInfo>>(() =>
        {
            var results = new List<WorldBackupInfo>();
            var dirs = new[]
            {
                GetInstanceBackupDir(instance.EffectiveFolderKey),
                GetInstanceBackupDir(instance.Id)
            }.Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var dir in dirs)
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.zip"))
                {
                    ct.ThrowIfCancellationRequested();
                    var fi = new FileInfo(file);
                    var worldName = ExtractWorldNameFromBackup(file);
                    results.Add(new WorldBackupInfo(
                        fi.Name,
                        fi.FullName,
                        worldName,
                        fi.Length,
                        new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero)));
                }
            }

            return results.OrderByDescending(b => b.CreatedAt).ToList();
        }, ct).ConfigureAwait(false);
    }

    public async Task<WorldBackupInfo> CreateWorldBackupAsync(string instanceId, string worldFolderName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(worldFolderName) ||
            worldFolderName.Contains("..") ||
            worldFolderName.IndexOfAny(['/', '\\']) >= 0)
        {
            throw new ArgumentException("Некорректное имя папки мира.", nameof(worldFolderName));
        }

        var instance = await _instanceRepository.GetInstanceByIdAsync(instanceId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Сборка не найдена.");

        var savesDir = Path.Combine(_pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey), "saves");
        var worldDir = Path.Combine(savesDir, worldFolderName);
        if (!Directory.Exists(worldDir))
            throw new DirectoryNotFoundException($"Папка мира «{worldFolderName}» не найдена.");

        var backupDir = GetInstanceBackupDir(instance.EffectiveFolderKey);
        Directory.CreateDirectory(backupDir);

        var safeName = SanitizeFileName(worldFolderName);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var zipPath = Path.Combine(backupDir, $"{safeName}_{stamp}.zip");
        var tempZip = $"{zipPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await Task.Run(() =>
            {
                using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
                {
                    // Store exact original world folder name inside marker
                    var marker = zip.CreateEntry(WorldMarkerEntryName, CompressionLevel.Fastest);
                    using (var sw = new StreamWriter(marker.Open(), Encoding.UTF8))
                        sw.Write(worldFolderName);

                    foreach (var file in Directory.EnumerateFiles(worldDir, "*", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        var fileName = Path.GetFileName(file);
                        if (fileName.Equals("session.lock", StringComparison.OrdinalIgnoreCase)
                            || fileName.Equals("level.dat_new", StringComparison.OrdinalIgnoreCase)
                            || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var rel = Path.GetRelativePath(worldDir, file).Replace('\\', '/');
                        AddFileToZipShared(zip, file, rel, ct);
                    }
                }

                File.Move(tempZip, zipPath, overwrite: true);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                try { File.Delete(tempZip); } catch { /* ignore */ }
            }
        }

        var fi = new FileInfo(zipPath);
        return new WorldBackupInfo(fi.Name, fi.FullName, worldFolderName, fi.Length, DateTimeOffset.UtcNow);
    }

    private static void AddFileToZipShared(ZipArchive zip, string sourcePath, string entryName, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var src = new FileStream(
                    sourcePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 65536,
                    FileOptions.SequentialScan);

                var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                try
                {
                    var mtime = File.GetLastWriteTimeUtc(sourcePath);
                    if (mtime.Year is >= 1980 and <= 2107)
                        entry.LastWriteTime = new DateTimeOffset(mtime, TimeSpan.Zero);
                }
                catch { /* ignore invalid timestamp */ }

                using var dst = entry.Open();
                src.CopyTo(dst);
                return;
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(80 * (attempt + 1));
            }
        }
    }

    public async Task RestoreWorldBackupAsync(string instanceId, string backupFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(backupFilePath) || !File.Exists(backupFilePath))
            throw new FileNotFoundException("Файл бэкапа не найден.", backupFilePath);

        var instance = await _instanceRepository.GetInstanceByIdAsync(instanceId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Сборка не найдена.");

        var savesDir = Path.Combine(_pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey), "saves");
        Directory.CreateDirectory(savesDir);

        var worldName = ExtractWorldNameFromBackup(backupFilePath);
        if (string.IsNullOrWhiteSpace(worldName) || worldName.Contains("..") || worldName.IndexOfAny(['/', '\\']) >= 0)
            worldName = SanitizeFileName(Path.GetFileNameWithoutExtension(backupFilePath));

        var targetWorldDir = Path.Combine(savesDir, worldName);
        var stagingDir = Path.Combine(savesDir, $".restore-staging-{Guid.NewGuid():N}");

        await Task.Run(() =>
        {
            Directory.CreateDirectory(stagingDir);
            try
            {
                // Extract safely to staging directory first (Zip Slip protected)
                using (var zip = ZipFile.OpenRead(backupFilePath))
                {
                    foreach (var entry in zip.Entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (string.IsNullOrEmpty(entry.Name) ||
                            entry.FullName.Equals(WorldMarkerEntryName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var safeDest = ZipSlipGuard.GetSafeExtractPath(stagingDir, entry.FullName);
                        var dir = Path.GetDirectoryName(safeDest);
                        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                        entry.ExtractToFile(safeDest, overwrite: true);
                    }
                }

                // Atomic swap: move existing world aside before moving restored staging folder into place
                string? rollbackDir = null;
                if (Directory.Exists(targetWorldDir))
                {
                    rollbackDir = Path.Combine(savesDir, $".pre-restore-{Guid.NewGuid():N}");
                    Directory.Move(targetWorldDir, rollbackDir);
                }

                try
                {
                    Directory.Move(stagingDir, targetWorldDir);
                }
                catch
                {
                    if (rollbackDir is not null && Directory.Exists(rollbackDir) && !Directory.Exists(targetWorldDir))
                        Directory.Move(rollbackDir, targetWorldDir);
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

    public async Task ExportInstanceAsync(
        string instanceId,
        string destinationArchivePath,
        bool asMrpack,
        InstanceExportOptions? options = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(destinationArchivePath))
            throw new ArgumentException("Укажите путь для сохранения архива.", nameof(destinationArchivePath));

        var effectiveOptions = options ?? new InstanceExportOptions();
        if (!effectiveOptions.HasAnySelection)
            throw new InvalidOperationException("Выберите хотя бы один пункт для экспорта.");

        var instance = await _instanceRepository.GetInstanceByIdAsync(instanceId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Сборка не найдена.");

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
        var manifest = await _manifestService.LoadAsync(instance, ct).ConfigureAwait(false)
            ?? new InstanceManifest
            {
                Id = instance.Id,
                Name = instance.Name,
                McVersion = instance.MinecraftVersion,
                Loader = instance.LoaderType.ToString().ToLowerInvariant(),
                LoaderVersion = instance.LoaderVersion
            };

        var destParent = Path.GetDirectoryName(destinationArchivePath);
        if (!string.IsNullOrWhiteSpace(destParent))
            Directory.CreateDirectory(destParent);

        var tempZip = $"{destinationArchivePath}.{Guid.NewGuid():N}.tmp";

        await Task.Run(() =>
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                if (asMrpack)
                {
                    WriteMrpackIndexEntry(zip, instance);
                    AddInstanceFilesToZip(zip, gameDir, prefix: "overrides/", effectiveOptions, ct);
                }
                else
                {
                    var manifestEntry = zip.CreateEntry("instance.json", CompressionLevel.Optimal);
                    using (var sw = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false)))
                    {
                        sw.Write(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
                    }

                    AddInstanceFilesToZip(zip, gameDir, prefix: string.Empty, effectiveOptions, ct);
                }
            }

            File.Move(tempZip, destinationArchivePath, overwrite: true);
        }, ct).ConfigureAwait(false);
    }

    private static void WriteMrpackIndexEntry(ZipArchive zip, Instance instance)
    {
        var deps = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["minecraft"] = instance.MinecraftVersion
        };

        if (instance.LoaderType == ModLoaderType.Fabric && !string.IsNullOrWhiteSpace(instance.LoaderVersion))
            deps["fabric-loader"] = instance.LoaderVersion;
        else if (instance.LoaderType == ModLoaderType.Quilt && !string.IsNullOrWhiteSpace(instance.LoaderVersion))
            deps["quilt-loader"] = instance.LoaderVersion;
        else if (instance.LoaderType == ModLoaderType.NeoForge && !string.IsNullOrWhiteSpace(instance.LoaderVersion))
            deps["neoforge"] = instance.LoaderVersion;
        else if (instance.LoaderType == ModLoaderType.Forge && !string.IsNullOrWhiteSpace(instance.LoaderVersion))
            deps["forge"] = instance.LoaderVersion;

        var indexObj = new
        {
            formatVersion = 1,
            game = "minecraft",
            versionId = DateTime.UtcNow.ToString("yyyy.MM.dd"),
            name = instance.Name,
            summary = $"Экспортировано из Wyden ({instance.MinecraftVersion} · {instance.LoaderType})",
            files = Array.Empty<object>(),
            dependencies = deps
        };

        var entry = zip.CreateEntry("modrinth.index.json", CompressionLevel.Optimal);
        using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        sw.Write(JsonSerializer.Serialize(indexObj, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void AddInstanceFilesToZip(
        ZipArchive zip,
        string gameDir,
        string prefix,
        InstanceExportOptions options,
        CancellationToken ct)
    {
        if (!Directory.Exists(gameDir)) return;

        var rootFiles = new List<string>();
        if (options.IncludeOptions)
        {
            rootFiles.Add("options.txt");
            rootFiles.Add("optionsof.txt");
            rootFiles.Add("optionsshaders.txt");
        }
        if (options.IncludeServersDat)
            rootFiles.Add("servers.dat");

        foreach (var rootFile in rootFiles)
        {
            var full = Path.Combine(gameDir, rootFile);
            if (File.Exists(full))
                zip.CreateEntryFromFile(full, $"{prefix}{rootFile}", CompressionLevel.Optimal);
        }

        var subDirs = new List<string>();
        if (options.IncludeMods)
            subDirs.Add("mods");
        if (options.IncludeConfigs)
        {
            subDirs.Add("config");
            subDirs.Add("defaultconfigs");
            subDirs.Add("kubejs");
        }
        if (options.IncludeResourcePacks)
            subDirs.Add("resourcepacks");
        if (options.IncludeShaderPacks)
            subDirs.Add("shaderpacks");
        if (options.IncludeWorlds)
        {
            subDirs.Add("saves");
            subDirs.Add("datapacks");
        }
        if (options.IncludeScreenshots)
            subDirs.Add("screenshots");

        foreach (var subDir in subDirs)
        {
            var dirFull = Path.Combine(gameDir, subDir);
            if (!Directory.Exists(dirFull)) continue;

            foreach (var file in Directory.EnumerateFiles(dirFull, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                    continue;

                var rel = Path.GetRelativePath(gameDir, file).Replace('\\', '/');
                zip.CreateEntryFromFile(file, $"{prefix}{rel}", CompressionLevel.Optimal);
            }
        }
    }

    private string GetInstanceBackupDir(string folderKey) =>
        Path.Combine(_pathService.BackupsDirectory, folderKey);

    private static string ExtractWorldNameFromBackup(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var marker = zip.GetEntry(WorldMarkerEntryName);
            if (marker is not null)
            {
                using var sr = new StreamReader(marker.Open(), Encoding.UTF8);
                var text = sr.ReadToEnd().Trim();
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }
        }
        catch { /* ignore */ }

        var name = Path.GetFileName(zipPath);
        var match = BackupNameRegex.Match(name);
        return match.Success ? match.Groups[1].Value : Path.GetFileNameWithoutExtension(zipPath);
    }

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        return sb.Length > 0 ? sb.ToString() : "world";
    }
}
