using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Storage;

namespace Wyden.Infrastructure.Catalog;

/// <summary>
/// Единый сервис каталога (Modrinth API v2 + CurseForge Core API):
/// - Объединённый поиск и выбор версий
/// - Автоустановка обязательных зависимостей + сбор опциональных
/// - Content-addressed пул (SHA-512) + NTFS hardlink (fallback copy)
/// - Установка модпаков (.mrpack / CurseForge .zip) с защитой Zip Slip и без блокировки редактирования
/// - Идентификация локальных модов/паков/шейдеров по SHA-512 и MurmurHash2, подтягивание иконок и обновление в один клик
/// </summary>
public sealed class ContentCatalogService : IContentCatalogService
{
    private readonly ModrinthCatalogProvider _modrinth;
    private readonly CurseForgeCatalogProvider _curseForge;
    private readonly IAssetPoolService _assetPool;
    private readonly IFileLinkService _fileLink;
    private readonly IPathService _pathService;
    private readonly IHttpClientFactoryService _httpFactory;
    private readonly IModRepository _modRepository;
    private readonly IInstanceRepository _instanceRepository;
    private readonly IInstanceManifestService _manifestService;

    private readonly ConcurrentDictionary<string, Task<string?>> _iconDownloadTasks = new(StringComparer.OrdinalIgnoreCase);

    public ContentCatalogService(
        ModrinthCatalogProvider modrinth,
        CurseForgeCatalogProvider curseForge,
        IAssetPoolService assetPool,
        IFileLinkService fileLink,
        IPathService pathService,
        IHttpClientFactoryService httpFactory,
        IModRepository modRepository,
        IInstanceRepository instanceRepository,
        IInstanceManifestService manifestService)
    {
        _modrinth = modrinth;
        _curseForge = curseForge;
        _assetPool = assetPool;
        _fileLink = fileLink;
        _pathService = pathService;
        _httpFactory = httpFactory;
        _modRepository = modRepository;
        _instanceRepository = instanceRepository;
        _manifestService = manifestService;
    }

    public bool IsCurseForgeConfigured => _curseForge.IsConfigured;

    public Task<CurseForgeKeyDiagnosticResult> VerifyCurseForgeKeyAsync(string? rawKey, CancellationToken ct = default) =>
        _curseForge.VerifyKeyAsync(rawKey, ct);

    public async Task<ModSearchResult> SearchAsync(
        ModPlatform? platformFilter,
        ModSearchQuery query,
        CancellationToken ct = default)
    {
        if (platformFilter == ModPlatform.Modrinth)
            return await _modrinth.SearchAsync(query, ct).ConfigureAwait(false);

        if (platformFilter == ModPlatform.CurseForge)
            return await _curseForge.SearchAsync(query, ct).ConfigureAwait(false);

        // Unified "All" mode: query Modrinth always, and CurseForge in parallel when API key is configured
        if (!_curseForge.IsConfigured)
            return await _modrinth.SearchAsync(query, ct).ConfigureAwait(false);

        var mrLimit = (query.Limit + 1) / 2;
        var cfLimit = Math.Max(1, query.Limit - mrLimit);
        var mrOffset = (query.Offset + 1) / 2;
        var cfOffset = query.Offset / 2;

        var mrTask = SafeSearchAsync(_modrinth, query with { Limit = mrLimit, Offset = mrOffset }, ct);
        var cfTask = SafeSearchAsync(_curseForge, query with { Limit = cfLimit, Offset = cfOffset }, ct);
        await Task.WhenAll(mrTask, cfTask).ConfigureAwait(false);

        var mr = await mrTask.ConfigureAwait(false);
        var cf = await cfTask.ConfigureAwait(false);

        // If CurseForge failed (e.g. 403), backfill full page size from Modrinth so pages stay complete
        if (cf.Hits.Count == 0 && !string.IsNullOrWhiteSpace(cf.WarningMessage) && mr.Hits.Count < query.Limit)
        {
            var fullMr = await SafeSearchAsync(_modrinth, query, ct).ConfigureAwait(false);
            return new ModSearchResult(fullMr.Hits, fullMr.TotalHits, cf.WarningMessage);
        }

        var combined = new List<ModSearchHit>(mr.Hits.Count + cf.Hits.Count);
        if (string.Equals(query.SortBy, "downloads", StringComparison.OrdinalIgnoreCase))
        {
            combined.AddRange(mr.Hits);
            combined.AddRange(cf.Hits);
            combined.Sort((a, b) => b.Downloads.CompareTo(a.Downloads));
        }
        else
        {
            // Interleave relevance results evenly between Modrinth & CurseForge
            var max = Math.Max(mr.Hits.Count, cf.Hits.Count);
            for (var i = 0; i < max; i++)
            {
                if (i < mr.Hits.Count) combined.Add(mr.Hits[i]);
                if (i < cf.Hits.Count) combined.Add(cf.Hits[i]);
            }
        }

        return new ModSearchResult(combined, mr.TotalHits + cf.TotalHits, mr.WarningMessage ?? cf.WarningMessage);
    }

    public Task<IReadOnlyList<ModVersionFile>> GetVersionsAsync(
        ModPlatform platform,
        string projectId,
        string? minecraftVersion,
        ModLoaderType? loaderType,
        ModContentType contentType = ModContentType.Mod,
        CancellationToken ct = default)
    {
        IModPlatformClient provider = platform == ModPlatform.CurseForge ? _curseForge : _modrinth;
        return provider.GetVersionsAsync(projectId, minecraftVersion, loaderType, contentType, ct);
    }

    public async Task<ContentInstallResult> InstallContentAsync(
        Instance targetInstance,
        ModSearchHit project,
        ModVersionFile? specificVersion = null,
        IProgress<string>? statusProgress = null,
        string? targetSubDirectory = null,
        CancellationToken ct = default)
    {
        statusProgress?.Report($"Поиск совместимой версии «{project.Title}»...");

        var version = specificVersion;
        if (version is null)
        {
            var versions = await GetVersionsAsync(
                project.Platform,
                project.ProjectId,
                targetInstance.MinecraftVersion,
                targetInstance.LoaderType,
                project.ContentType,
                ct).ConfigureAwait(false);

            version = versions.FirstOrDefault();
            if (version is null)
            {
                throw new InvalidOperationException(
                    $"Для «{project.Title}» не найдена совместимая версия под Minecraft {targetInstance.MinecraftVersion} ({targetInstance.LoaderType}).");
            }
        }

        var blocked = new List<BlockedCurseForgeDownload>();
        var installedDeps = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $"{project.Platform}:{project.ProjectId}" };

        var existingMods = await _modRepository.GetByInstanceAsync(targetInstance.Id, ct).ConfigureAwait(false);
        var installedProjectIds = new HashSet<string>(
            existingMods.Where(m => !string.IsNullOrWhiteSpace(m.ProjectId)).Select(m => $"{m.Platform}:{m.ProjectId}"),
            StringComparer.OrdinalIgnoreCase);

        // 1. Check main file distribution availability (CurseForge allowModDistribution == false / downloadUrl == null fallback)
        if (!project.AllowDistribution || !version.AllowDistribution || string.IsNullOrWhiteSpace(version.DownloadUrl))
        {
            blocked.Add(new BlockedCurseForgeDownload(
                project.ProjectId,
                project.Title,
                version.FileName,
                version.ManualDownloadPageUrl ?? project.ProjectUrl ?? $"https://www.curseforge.com/projects/{project.ProjectId}",
                project.ContentType,
                project.IconUrl,
                version.VersionId,
                version.VersionNumber,
                version.Dependencies));

            return new ContentInstallResult(
                Succeeded: false,
                InstalledFileName: version.FileName,
                InstalledDependencyNames: [],
                OptionalDependencies: [],
                BlockedDownloads: blocked,
                Message: $"Автор «{project.Title}» запретил прямую загрузку через API CurseForge.");
        }

        // 2. Download main file into pool & hardlink into instance folder
        statusProgress?.Report($"Загрузка «{project.Title}» ({version.VersionNumber})...");
        try
        {
            await DownloadAndLinkContentFileAsync(targetInstance, project, version, targetSubDirectory, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (project.Platform == ModPlatform.CurseForge && ex.StatusCode == HttpStatusCode.Forbidden)
        {
            blocked.Add(new BlockedCurseForgeDownload(
                project.ProjectId,
                project.Title,
                version.FileName,
                version.ManualDownloadPageUrl ?? project.ProjectUrl ?? $"https://www.curseforge.com/projects/{project.ProjectId}",
                project.ContentType,
                project.IconUrl,
                version.VersionId,
                version.VersionNumber,
                version.Dependencies));

            return new ContentInstallResult(
                Succeeded: false,
                InstalledFileName: version.FileName,
                InstalledDependencyNames: [],
                OptionalDependencies: [],
                BlockedDownloads: blocked,
                Message: $"CurseForge CDN вернул HTTP 403 для «{project.Title}». Скачайте файл вручную в браузере и импортируйте его.");
        }
        installedProjectIds.Add($"{project.Platform}:{project.ProjectId}");

        // 3. Auto-install required dependencies (for Mods)
        if (project.ContentType == ModContentType.Mod)
        {
            await InstallRequiredDependenciesRecursiveAsync(
                targetInstance,
                project.Platform,
                version.Dependencies,
                visited,
                installedProjectIds,
                installedDeps,
                blocked,
                statusProgress,
                ct).ConfigureAwait(false);
        }

        // 4. Resolve optional dependencies to suggest to the user
        var optionalHits = new List<ModSearchHit>();
        var optIds = version.Dependencies
            .Where(d => d.DependencyType == ModDependencyType.Optional && !string.IsNullOrWhiteSpace(d.ProjectId))
            .Select(d => d.ProjectId)
            .Where(pid => !installedProjectIds.Contains($"{project.Platform}:{pid}"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        if (optIds.Count > 0)
        {
            IModPlatformClient provider = project.Platform == ModPlatform.CurseForge ? _curseForge : _modrinth;
            var resolvedOpts = await provider.GetProjectsBatchAsync(optIds, ct).ConfigureAwait(false);
            optionalHits.AddRange(resolvedOpts.Values);
        }

        // 5. Update instance.json manifest
        await _manifestService.SaveAsync(targetInstance, null, ct).ConfigureAwait(false);

        return new ContentInstallResult(
            Succeeded: true,
            InstalledFileName: version.FileName,
            InstalledDependencyNames: installedDeps,
            OptionalDependencies: optionalHits,
            BlockedDownloads: blocked,
            Message: installedDeps.Count > 0
                ? $"Установлено: {project.Title} (+ зависимости: {string.Join(", ", installedDeps)})"
                : $"Установлено: {project.Title}");
    }

    public async Task<ContentInstallResult> CompleteManualCurseForgeImportAsync(
        Instance targetInstance,
        BlockedCurseForgeDownload blockedItem,
        string localDownloadedFilePath,
        string? targetSubDirectory = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(localDownloadedFilePath))
            throw new FileNotFoundException("Выбранный скачанный файл не найден.", localDownloadedFilePath);

        var pooled = await _assetPool.ImportLocalFileToPoolAsync(localDownloadedFilePath, ct).ConfigureAwait(false);
        var subDir = GetContentSubDirectory(targetInstance, blockedItem.ContentType, targetSubDirectory);
        Directory.CreateDirectory(subDir);

        var finalFileName = Path.GetFileName(localDownloadedFilePath);
        var destPath = Path.Combine(subDir, finalFileName);
        _fileLink.LinkOrCopy(pooled.PoolPath, destPath);

        await _modRepository.UpsertAsync(new ModItem
        {
            InstanceId = targetInstance.Id,
            FileName = finalFileName,
            IsEnabled = true,
            DisplayName = blockedItem.ProjectTitle,
            VersionNumber = blockedItem.VersionNumber,
            ContentType = blockedItem.ContentType,
            Platform = ModPlatform.CurseForge,
            ProjectId = blockedItem.ProjectId,
            VersionId = blockedItem.VersionId,
            IconUrl = blockedItem.IconUrl,
            Sha1 = pooled.Sha1,
            Sha512 = pooled.Sha512,
            Murmur2 = pooled.Murmur2,
            Dependencies = blockedItem.Dependencies.ToList(),
            InstalledAt = DateTimeOffset.UtcNow
        }, ct).ConfigureAwait(false);

        await _manifestService.SaveAsync(targetInstance, null, ct).ConfigureAwait(false);

        return new ContentInstallResult(
            Succeeded: true,
            InstalledFileName: finalFileName,
            InstalledDependencyNames: [],
            OptionalDependencies: [],
            BlockedDownloads: [],
            Message: $"Импортировано вручную: {blockedItem.ProjectTitle}");
    }

    public async Task<ModpackInstallResult> InstallModpackAsync(
        ModSearchHit modpackProject,
        ModVersionFile? specificVersion = null,
        string? customInstanceName = null,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        statusProgress?.Report($"Поиск версии модпака «{modpackProject.Title}»...");
        var version = specificVersion;
        if (version is null)
        {
            var versions = await GetVersionsAsync(
                modpackProject.Platform,
                modpackProject.ProjectId,
                null,
                null,
                ModContentType.Modpack,
                ct).ConfigureAwait(false);
            version = versions.FirstOrDefault()
                ?? throw new InvalidOperationException($"Не найдено доступных версий модпака «{modpackProject.Title}».");
        }

        if (!version.AllowDistribution || string.IsNullOrWhiteSpace(version.DownloadUrl))
            throw new InvalidOperationException($"Модпак «{modpackProject.Title}» запрещён для прямой загрузки через CurseForge API.");

        statusProgress?.Report($"Скачивание архива модпака «{modpackProject.Title}»...");
        var headers = modpackProject.Platform == ModPlatform.CurseForge ? _curseForge.GetDownloadHeaders() : null;
        var pooledPack = await _assetPool.EnsureDownloadedToPoolAsync(
            version.DownloadUrl,
            version.Sha512,
            version.Sha1,
            version.FileName,
            headers,
            null,
            ct).ConfigureAwait(false);

        if (modpackProject.Platform == ModPlatform.Modrinth ||
            version.FileName.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
        {
            return await InstallMrpackFromFileAsync(pooledPack.PoolPath, modpackProject, customInstanceName, statusProgress, ct).ConfigureAwait(false);
        }

        return await InstallCurseForgePackFromFileAsync(pooledPack.PoolPath, modpackProject, customInstanceName, statusProgress, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ModUpdateCandidate>> CheckUpdatesAndEnrichIconsAsync(
        Instance instance,
        CancellationToken ct = default)
    {
        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        var existingDb = await _modRepository.GetByInstanceAsync(instance.Id, ct).ConfigureAwait(false);
        var dbByBaseName = existingDb
            .GroupBy(m => NormalizeBaseFileName(m.FileName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // Scan mods, resourcepacks, shaderpacks, and datapacks (instance-level + per-world)
        var scannedFiles = new List<(string FullPath, string FileName, ModContentType Type, bool IsEnabled, ModItem? DbItem)>();
        ScanContentDir(Path.Combine(gameDir, "mods"), ModContentType.Mod, [".jar", ".jar.disabled"], dbByBaseName, scannedFiles);
        ScanContentDir(Path.Combine(gameDir, "resourcepacks"), ModContentType.ResourcePack, [".zip"], dbByBaseName, scannedFiles);
        ScanContentDir(Path.Combine(gameDir, "shaderpacks"), ModContentType.ShaderPack, [".zip"], dbByBaseName, scannedFiles);
        ScanContentDir(Path.Combine(gameDir, "datapacks"), ModContentType.DataPack, [".zip", ".zip.disabled"], dbByBaseName, scannedFiles);

        var savesDir = Path.Combine(gameDir, "saves");
        if (Directory.Exists(savesDir))
        {
            foreach (var worldDir in Directory.EnumerateDirectories(savesDir))
            {
                ScanContentDir(Path.Combine(worldDir, "datapacks"), ModContentType.DataPack, [".zip", ".zip.disabled"], dbByBaseName, scannedFiles);
            }
        }

        if (scannedFiles.Count == 0)
            return [];

        // Compute SHA-512 & MurmurHash2 in background for files missing hashes
        var fileHashes = await Task.Run(() =>
        {
            var dict = new Dictionary<string, (string Sha512, string Sha1, uint Murmur2)>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in scannedFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(f.DbItem?.Sha512) && f.DbItem.Murmur2 is > 0 && !string.IsNullOrWhiteSpace(f.DbItem.Sha1))
                {
                    dict[f.FullPath] = (f.DbItem.Sha512!, f.DbItem.Sha1!, f.DbItem.Murmur2.Value);
                }
                else
                {
                    var h = HashingHelper.ComputeAllFileHashes(f.FullPath);
                    dict[f.FullPath] = (h.Sha512, h.Sha1, h.Murmur2);
                }
            }
            return dict;
        }, ct).ConfigureAwait(false);

        // 1. Batch lookup on Modrinth by SHA-512 (identifies ALL local mods/resourcepacks/shaders!)
        var allSha512 = fileHashes.Values.Select(v => v.Sha512).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var mrIdentified = await _modrinth.LookupVersionsBySha512Async(allSha512, ct).ConfigureAwait(false);

        // Fetch Modrinth project metadata (real icons + display names!)
        var mrProjectIds = mrIdentified.Values.Select(v => v.ProjectId)
            .Concat(existingDb.Where(m => m.Platform == ModPlatform.Modrinth && !string.IsNullOrWhiteSpace(m.ProjectId)).Select(m => m.ProjectId!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var mrProjects = await _modrinth.GetProjectsBatchAsync(mrProjectIds, ct).ConfigureAwait(false);

        // Check Modrinth updates for mods (matching MC version + loader)
        var modSha512s = scannedFiles
            .Where(f => f.Type == ModContentType.Mod)
            .Select(f => fileHashes[f.FullPath].Sha512)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var mrUpdates = await _modrinth.CheckUpdatesBySha512Async(modSha512s, instance.MinecraftVersion, instance.LoaderType, ct).ConfigureAwait(false);

        // 2. Batch lookup on CurseForge by MurmurHash2 (for files not matched on Modrinth, when API key configured)
        IReadOnlyDictionary<uint, (ModVersionFile InstalledFile, IReadOnlyList<ModVersionFile> LatestFiles)> cfIdentified =
            new Dictionary<uint, (ModVersionFile, IReadOnlyList<ModVersionFile>)>();
        IReadOnlyDictionary<string, ModSearchHit> cfProjects = new Dictionary<string, ModSearchHit>();

        if (_curseForge.IsConfigured)
        {
            var unmatchedMurmurs = scannedFiles
                .Where(f => !mrIdentified.ContainsKey(fileHashes[f.FullPath].Sha512))
                .Select(f => fileHashes[f.FullPath].Murmur2)
                .Distinct()
                .ToList();

            if (unmatchedMurmurs.Count > 0)
            {
                cfIdentified = await _curseForge.LookupByMurmur2Async(unmatchedMurmurs, ct).ConfigureAwait(false);
                var cfProjIds = cfIdentified.Values.Select(v => v.InstalledFile.ProjectId).Distinct().ToList();
                cfProjects = await _curseForge.GetProjectsBatchAsync(cfProjIds, ct).ConfigureAwait(false);
            }
        }

        // 3. Persist enriched metadata & icons into SQLite, collect update candidates
        var updates = new List<ModUpdateCandidate>();

        foreach (var file in scannedFiles)
        {
            var (sha512, sha1, murmur2) = fileHashes[file.FullPath];
            var dbItem = file.DbItem ?? new ModItem
            {
                InstanceId = instance.Id,
                FileName = file.FileName,
                IsEnabled = file.IsEnabled,
                DisplayName = StripExtension(file.FileName),
                ContentType = file.Type,
                InstalledAt = DateTimeOffset.UtcNow
            };

            dbItem.FileName = file.FileName;
            dbItem.IsEnabled = file.IsEnabled;
            dbItem.ContentType = file.Type;
            dbItem.Sha1 = sha1;
            dbItem.Sha512 = sha512;
            dbItem.Murmur2 = murmur2;

            if (mrIdentified.TryGetValue(sha512, out var mrVer))
            {
                dbItem.Platform = ModPlatform.Modrinth;
                dbItem.ProjectId = mrVer.ProjectId;
                dbItem.VersionId = mrVer.VersionId;
                dbItem.VersionNumber = mrVer.VersionNumber;
                if (mrVer.Dependencies.Count > 0)
                    dbItem.Dependencies = mrVer.Dependencies.ToList();

                if (mrProjects.TryGetValue(mrVer.ProjectId, out var proj))
                {
                    dbItem.DisplayName = proj.Title;
                    dbItem.IconUrl = proj.IconUrl;
                }

                if (file.Type == ModContentType.Mod &&
                    mrUpdates.TryGetValue(sha512, out var newerMr) &&
                    !string.Equals(newerMr.VersionId, mrVer.VersionId, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(newerMr.Sha512, sha512, StringComparison.OrdinalIgnoreCase))
                {
                    updates.Add(new ModUpdateCandidate(
                        ModPlatform.Modrinth,
                        file.FileName,
                        file.FullPath,
                        mrVer.ProjectId,
                        dbItem.DisplayName,
                        mrVer.VersionNumber,
                        newerMr,
                        dbItem.IconUrl));
                }
            }
            else if (cfIdentified.TryGetValue(murmur2, out var cfMatch))
            {
                dbItem.Platform = ModPlatform.CurseForge;
                dbItem.ProjectId = cfMatch.InstalledFile.ProjectId;
                dbItem.VersionId = cfMatch.InstalledFile.VersionId;
                dbItem.VersionNumber = cfMatch.InstalledFile.VersionNumber;
                if (cfMatch.InstalledFile.Dependencies.Count > 0)
                    dbItem.Dependencies = cfMatch.InstalledFile.Dependencies.ToList();

                if (cfProjects.TryGetValue(cfMatch.InstalledFile.ProjectId, out var cfProj))
                {
                    dbItem.DisplayName = cfProj.Title;
                    dbItem.IconUrl = cfProj.IconUrl;
                }

                if (file.Type == ModContentType.Mod)
                {
                    var newerCf = cfMatch.LatestFiles
                        .Where(lf =>
                            lf.GameVersions.Contains(instance.MinecraftVersion, StringComparer.OrdinalIgnoreCase) &&
                            (instance.LoaderType == ModLoaderType.Vanilla || lf.Loaders.Count == 0 || lf.Loaders.Contains(instance.LoaderType)))
                        .OrderByDescending(lf => lf.PublishedAt)
                        .FirstOrDefault();

                    if (newerCf is not null &&
                        !string.Equals(newerCf.VersionId, cfMatch.InstalledFile.VersionId, StringComparison.OrdinalIgnoreCase) &&
                        newerCf.PublishedAt > cfMatch.InstalledFile.PublishedAt)
                    {
                        updates.Add(new ModUpdateCandidate(
                            ModPlatform.CurseForge,
                            file.FileName,
                            file.FullPath,
                            cfMatch.InstalledFile.ProjectId,
                            dbItem.DisplayName,
                            cfMatch.InstalledFile.VersionNumber,
                            newerCf,
                            dbItem.IconUrl));
                    }
                }
            }

            await _modRepository.UpsertAsync(dbItem, ct).ConfigureAwait(false);
        }

        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
        return updates;
    }

    public async Task<int> ApplyUpdatesAsync(
        Instance instance,
        IReadOnlyList<ModUpdateCandidate> updates,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        var updatedCount = 0;
        var modsDir = _pathService.GetInstanceModsDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(modsDir);

        for (var i = 0; i < updates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var u = updates[i];
            if (!u.LatestVersion.AllowDistribution || string.IsNullOrWhiteSpace(u.LatestVersion.DownloadUrl))
                continue;

            statusProgress?.Report($"Обновление {i + 1}/{updates.Count}: {u.DisplayName} → {u.LatestVersion.VersionNumber}...");

            var headers = u.Platform == ModPlatform.CurseForge ? _curseForge.GetDownloadHeaders() : null;
            var pooled = await _assetPool.EnsureDownloadedToPoolAsync(
                u.LatestVersion.DownloadUrl,
                u.LatestVersion.Sha512,
                u.LatestVersion.Sha1,
                u.LatestVersion.FileName,
                headers,
                null,
                ct).ConfigureAwait(false);

            var wasDisabled = u.InstalledFileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            var newFileName = wasDisabled ? u.LatestVersion.FileName + ".disabled" : u.LatestVersion.FileName;
            var newDestPath = Path.Combine(modsDir, newFileName);

            _fileLink.LinkOrCopy(pooled.PoolPath, newDestPath);

            // Remove old file if filename changed
            if (!string.Equals(Path.GetFullPath(u.InstalledFullPath), Path.GetFullPath(newDestPath), StringComparison.OrdinalIgnoreCase) &&
                File.Exists(u.InstalledFullPath))
            {
                try { File.Delete(u.InstalledFullPath); } catch { /* ignore */ }
            }

            await _modRepository.DeleteByFileNameAsync(instance.Id, u.InstalledFileName, ct).ConfigureAwait(false);
            await _modRepository.UpsertAsync(new ModItem
            {
                InstanceId = instance.Id,
                FileName = newFileName,
                IsEnabled = !wasDisabled,
                DisplayName = u.DisplayName,
                VersionNumber = u.LatestVersion.VersionNumber,
                ContentType = ModContentType.Mod,
                Platform = u.Platform,
                ProjectId = u.ProjectId,
                VersionId = u.LatestVersion.VersionId,
                IconUrl = u.IconUrl,
                Sha1 = pooled.Sha1,
                Sha512 = pooled.Sha512,
                Murmur2 = pooled.Murmur2,
                Dependencies = u.LatestVersion.Dependencies.ToList(),
                InstalledAt = DateTimeOffset.UtcNow
            }, ct).ConfigureAwait(false);

            updatedCount++;
        }

        if (updatedCount > 0)
            await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);

        return updatedCount;
    }

    public Task<string?> GetCachedContentIconPathAsync(string? iconUrl, string cacheKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(iconUrl))
            return Task.FromResult<string?>(null);

        Directory.CreateDirectory(_pathService.ContentIconsCacheDirectory);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{cacheKey}|{iconUrl}"))).ToLowerInvariant()[..20];
        var cachedPath = Path.Combine(_pathService.ContentIconsCacheDirectory, $"{hash}.png");

        if (File.Exists(cachedPath) && new FileInfo(cachedPath).Length > 0)
            return Task.FromResult<string?>(cachedPath);

        return _iconDownloadTasks.GetOrAdd(cachedPath, _ => DownloadIconInternalAsync(iconUrl, cachedPath, ct));
    }

    private async Task<string?> DownloadIconInternalAsync(string iconUrl, string cachedPath, CancellationToken ct)
    {
        try
        {
            using var client = _httpFactory.CreateClient("Wyden-ContentIcons");
            client.Timeout = TimeSpan.FromSeconds(12);
            var bytes = await client.GetByteArrayAsync(iconUrl, ct).ConfigureAwait(false);
            if (bytes.Length == 0)
                return null;

            var tmp = cachedPath + $".{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            File.Move(tmp, cachedPath, overwrite: true);
            return cachedPath;
        }
        catch
        {
            return null;
        }
        finally
        {
            _iconDownloadTasks.TryRemove(cachedPath, out _);
        }
    }

    private async Task InstallRequiredDependenciesRecursiveAsync(
        Instance targetInstance,
        ModPlatform platform,
        IReadOnlyList<ModDependencyRef> dependencies,
        HashSet<string> visited,
        HashSet<string> installedProjectIds,
        List<string> installedDepNames,
        List<BlockedCurseForgeDownload> blocked,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        var requiredDeps = dependencies.Where(d => d.DependencyType == ModDependencyType.Required).ToList();
        if (requiredDeps.Count == 0) return;

        IModPlatformClient provider = platform == ModPlatform.CurseForge ? _curseForge : _modrinth;

        foreach (var dep in requiredDeps)
        {
            ct.ThrowIfCancellationRequested();
            var depProjId = dep.ProjectId;
            ModVersionFile? pinnedVersion = null;

            // Some Modrinth dependencies specify version_id without project_id
            if (string.IsNullOrWhiteSpace(depProjId) && !string.IsNullOrWhiteSpace(dep.VersionId) && platform == ModPlatform.Modrinth)
            {
                pinnedVersion = await _modrinth.GetVersionByIdAsync(dep.VersionId, ct).ConfigureAwait(false);
                depProjId = pinnedVersion?.ProjectId ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(depProjId))
                continue;

            var key = $"{platform}:{depProjId}";
            if (!visited.Add(key) || installedProjectIds.Contains(key))
                continue;

            var depProject = await provider.GetProjectAsync(depProjId, ct).ConfigureAwait(false);
            if (depProject is null)
                continue;

            var depVersion = pinnedVersion;
            if (depVersion is null)
            {
                var vers = await provider.GetVersionsAsync(
                    depProjId,
                    targetInstance.MinecraftVersion,
                    targetInstance.LoaderType,
                    ModContentType.Mod,
                    ct).ConfigureAwait(false);
                depVersion = vers.FirstOrDefault();
            }

            if (depVersion is null)
                continue;

            if (!depProject.AllowDistribution || !depVersion.AllowDistribution || string.IsNullOrWhiteSpace(depVersion.DownloadUrl))
            {
                blocked.Add(new BlockedCurseForgeDownload(
                    depProject.ProjectId,
                    depProject.Title,
                    depVersion.FileName,
                    depVersion.ManualDownloadPageUrl ?? depProject.ProjectUrl ?? $"https://www.curseforge.com/projects/{depProject.ProjectId}",
                    ModContentType.Mod,
                    depProject.IconUrl,
                    depVersion.VersionId,
                    depVersion.VersionNumber,
                    depVersion.Dependencies));
                continue;
            }

            statusProgress?.Report($"Установка зависимости «{depProject.Title}»...");
            try
            {
                await DownloadAndLinkContentFileAsync(targetInstance, depProject, depVersion, null, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (platform == ModPlatform.CurseForge && ex.StatusCode == HttpStatusCode.Forbidden)
            {
                blocked.Add(new BlockedCurseForgeDownload(
                    depProject.ProjectId,
                    depProject.Title,
                    depVersion.FileName,
                    depVersion.ManualDownloadPageUrl ?? depProject.ProjectUrl ?? $"https://www.curseforge.com/projects/{depProject.ProjectId}",
                    ModContentType.Mod,
                    depProject.IconUrl,
                    depVersion.VersionId,
                    depVersion.VersionNumber,
                    depVersion.Dependencies));
                continue;
            }
            installedProjectIds.Add(key);
            installedDepNames.Add(depProject.Title);

            await InstallRequiredDependenciesRecursiveAsync(
                targetInstance,
                platform,
                depVersion.Dependencies,
                visited,
                installedProjectIds,
                installedDepNames,
                blocked,
                statusProgress,
                ct).ConfigureAwait(false);
        }
    }

    private async Task DownloadAndLinkContentFileAsync(
        Instance targetInstance,
        ModSearchHit project,
        ModVersionFile version,
        string? targetSubDirectory,
        CancellationToken ct)
    {
        var headers = project.Platform == ModPlatform.CurseForge ? _curseForge.GetDownloadHeaders() : null;
        var pooled = await _assetPool.EnsureDownloadedToPoolAsync(
            version.DownloadUrl!,
            version.Sha512,
            version.Sha1,
            version.FileName,
            headers,
            null,
            ct).ConfigureAwait(false);

        var targetDir = GetContentSubDirectory(targetInstance, project.ContentType, targetSubDirectory);
        Directory.CreateDirectory(targetDir);
        var destPath = Path.Combine(targetDir, version.FileName);
        _fileLink.LinkOrCopy(pooled.PoolPath, destPath);

        await _modRepository.UpsertAsync(new ModItem
        {
            InstanceId = targetInstance.Id,
            FileName = version.FileName,
            IsEnabled = true,
            DisplayName = project.Title,
            VersionNumber = version.VersionNumber,
            ContentType = project.ContentType,
            Platform = project.Platform,
            ProjectId = project.ProjectId,
            VersionId = version.VersionId,
            IconUrl = project.IconUrl,
            Sha1 = pooled.Sha1,
            Sha512 = pooled.Sha512,
            Murmur2 = pooled.Murmur2,
            Dependencies = version.Dependencies.ToList(),
            InstalledAt = DateTimeOffset.UtcNow
        }, ct).ConfigureAwait(false);
    }

    private async Task<ModpackInstallResult> InstallMrpackFromFileAsync(
        string mrpackPath,
        ModSearchHit packProject,
        string? customName,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(mrpackPath);
        var indexEntry = zip.GetEntry("modrinth.index.json")
            ?? throw new InvalidDataException("В архиве .mrpack отсутствует modrinth.index.json.");

        string indexJson;
        using (var reader = new StreamReader(indexEntry.Open(), Encoding.UTF8))
            indexJson = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(indexJson);
        var root = doc.RootElement;

        var packName = !string.IsNullOrWhiteSpace(customName)
            ? customName.Trim()
            : (root.TryGetProperty("name", out var np) && !string.IsNullOrWhiteSpace(np.GetString()) ? np.GetString()! : packProject.Title);

        var mcVersion = "1.21.4";
        var loaderType = ModLoaderType.Vanilla;
        string? loaderVersion = null;

        if (root.TryGetProperty("dependencies", out var depsEl) && depsEl.ValueKind == JsonValueKind.Object)
        {
            if (depsEl.TryGetProperty("minecraft", out var mv) && !string.IsNullOrWhiteSpace(mv.GetString()))
                mcVersion = mv.GetString()!;

            if (depsEl.TryGetProperty("fabric-loader", out var fl) && !string.IsNullOrWhiteSpace(fl.GetString()))
            {
                loaderType = ModLoaderType.Fabric;
                loaderVersion = fl.GetString();
            }
            else if (depsEl.TryGetProperty("neoforge", out var nf) && !string.IsNullOrWhiteSpace(nf.GetString()))
            {
                loaderType = ModLoaderType.NeoForge;
                loaderVersion = nf.GetString();
            }
            else if (depsEl.TryGetProperty("forge", out var fg) && !string.IsNullOrWhiteSpace(fg.GetString()))
            {
                loaderType = ModLoaderType.Forge;
                loaderVersion = fg.GetString();
            }
        }

        var folderName = _pathService.ResolveUniqueInstanceFolderName(packName);
        var iconPath = await GetCachedContentIconPathAsync(packProject.IconUrl, $"pack-{packProject.ProjectId}", ct).ConfigureAwait(false);
        var instance = new Instance
        {
            Name = packName,
            FolderName = folderName,
            MinecraftVersion = mcVersion,
            LoaderType = loaderType,
            LoaderVersion = loaderVersion,
            IconPath = iconPath,
            CreatedAt = DateTimeOffset.UtcNow
        };

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(Path.Combine(gameDir, "mods"));
        Directory.CreateDirectory(Path.Combine(gameDir, "config"));
        Directory.CreateDirectory(Path.Combine(gameDir, "saves"));
        Directory.CreateDirectory(Path.Combine(gameDir, "resourcepacks"));
        Directory.CreateDirectory(Path.Combine(gameDir, "shaderpacks"));
        Directory.CreateDirectory(Path.Combine(gameDir, "logs"));

        await _instanceRepository.UpsertInstanceAsync(instance, ct).ConfigureAwait(false);

        // Parse & download all client files via shared pool + hardlinks (respecting Zip Slip!)
        var packFiles = new List<(string RelPath, string Url, string? Sha512, string? Sha1)>();
        if (root.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in filesEl.EnumerateArray())
            {
                if (f.TryGetProperty("env", out var envEl) &&
                    envEl.TryGetProperty("client", out var clEl) &&
                    string.Equals(clEl.GetString(), "unsupported", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relPath = f.TryGetProperty("path", out var pp) ? pp.GetString() : null;
                if (string.IsNullOrWhiteSpace(relPath)) continue;

                string? url = null;
                if (f.TryGetProperty("downloads", out var dlArr) && dlArr.ValueKind == JsonValueKind.Array && dlArr.GetArrayLength() > 0)
                    url = dlArr[0].GetString();
                if (string.IsNullOrWhiteSpace(url)) continue;

                string? sha512 = null, sha1 = null;
                if (f.TryGetProperty("hashes", out var hEl))
                {
                    sha512 = hEl.TryGetProperty("sha512", out var s5) ? s5.GetString() : null;
                    sha1 = hEl.TryGetProperty("sha1", out var s1) ? s1.GetString() : null;
                }

                packFiles.Add((relPath, url, sha512, sha1));
            }
        }

        var completed = 0;
        await Parallel.ForEachAsync(
            packFiles,
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (pf, token) =>
            {
                var destPath = ZipSlipGuard.GetSafeExtractPath(gameDir, pf.RelPath);
                var pooled = await _assetPool.EnsureDownloadedToPoolAsync(
                    pf.Url,
                    pf.Sha512,
                    pf.Sha1,
                    Path.GetFileName(pf.RelPath),
                    null,
                    null,
                    token).ConfigureAwait(false);

                _fileLink.LinkOrCopy(pooled.PoolPath, destPath);
                var done = Interlocked.Increment(ref completed);
                statusProgress?.Report($"Модпак «{packName}»: файлы {done}/{packFiles.Count}...");
            }).ConfigureAwait(false);

        // Extract overrides/ and client-overrides/ safely (Zip Slip protected)
        statusProgress?.Report($"Распаковка конфигов модпака «{packName}»...");
        ExtractOverridesSafe(zip, "overrides/", gameDir);
        ExtractOverridesSafe(zip, "client-overrides/", gameDir);

        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
        return new ModpackInstallResult(instance, completed, []);
    }

    private async Task<ModpackInstallResult> InstallCurseForgePackFromFileAsync(
        string zipPath,
        ModSearchHit packProject,
        string? customName,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var manifestEntry = zip.GetEntry("manifest.json")
            ?? throw new InvalidDataException("В архиве модпака CurseForge отсутствует manifest.json.");

        string manifestJson;
        using (var reader = new StreamReader(manifestEntry.Open(), Encoding.UTF8))
            manifestJson = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(manifestJson);
        var root = doc.RootElement;

        var packName = !string.IsNullOrWhiteSpace(customName)
            ? customName.Trim()
            : (root.TryGetProperty("name", out var np) && !string.IsNullOrWhiteSpace(np.GetString()) ? np.GetString()! : packProject.Title);

        var mcVersion = "1.21.4";
        var loaderType = ModLoaderType.Vanilla;
        string? loaderVersion = null;

        if (root.TryGetProperty("minecraft", out var mcEl))
        {
            if (mcEl.TryGetProperty("version", out var mv) && !string.IsNullOrWhiteSpace(mv.GetString()))
                mcVersion = mv.GetString()!;

            if (mcEl.TryGetProperty("modLoaders", out var mlArr) && mlArr.ValueKind == JsonValueKind.Array && mlArr.GetArrayLength() > 0)
            {
                var primaryLoaderId = mlArr[0].TryGetProperty("id", out var lid) ? lid.GetString() ?? string.Empty : string.Empty;
                if (primaryLoaderId.StartsWith("fabric-", StringComparison.OrdinalIgnoreCase))
                {
                    loaderType = ModLoaderType.Fabric;
                    loaderVersion = primaryLoaderId["fabric-".Length..];
                }
                else if (primaryLoaderId.StartsWith("neoforge-", StringComparison.OrdinalIgnoreCase))
                {
                    loaderType = ModLoaderType.NeoForge;
                    loaderVersion = primaryLoaderId["neoforge-".Length..];
                }
                else if (primaryLoaderId.StartsWith("forge-", StringComparison.OrdinalIgnoreCase))
                {
                    loaderType = ModLoaderType.Forge;
                    loaderVersion = primaryLoaderId["forge-".Length..];
                }
            }
        }

        var overridesPrefix = (root.TryGetProperty("overrides", out var ovp) ? ovp.GetString() : "overrides") ?? "overrides";
        overridesPrefix = overridesPrefix.Trim('/') + "/";

        var folderName = _pathService.ResolveUniqueInstanceFolderName(packName);
        var iconPath = await GetCachedContentIconPathAsync(packProject.IconUrl, $"pack-{packProject.ProjectId}", ct).ConfigureAwait(false);
        var instance = new Instance
        {
            Name = packName,
            FolderName = folderName,
            MinecraftVersion = mcVersion,
            LoaderType = loaderType,
            LoaderVersion = loaderVersion,
            IconPath = iconPath,
            CreatedAt = DateTimeOffset.UtcNow
        };

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(Path.Combine(gameDir, "mods"));
        Directory.CreateDirectory(Path.Combine(gameDir, "config"));
        Directory.CreateDirectory(Path.Combine(gameDir, "saves"));
        Directory.CreateDirectory(Path.Combine(gameDir, "resourcepacks"));
        Directory.CreateDirectory(Path.Combine(gameDir, "shaderpacks"));
        Directory.CreateDirectory(Path.Combine(gameDir, "logs"));

        await _instanceRepository.UpsertInstanceAsync(instance, ct).ConfigureAwait(false);

        var filePairs = new List<(int ProjectId, int FileId)>();
        if (root.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in filesEl.EnumerateArray())
            {
                if (f.TryGetProperty("projectID", out var p) && f.TryGetProperty("fileID", out var fi))
                    filePairs.Add((p.GetInt32(), fi.GetInt32()));
            }
        }

        var blocked = new ConcurrentBag<BlockedCurseForgeDownload>();
        var completed = 0;
        var headers = _curseForge.GetDownloadHeaders();

        await Parallel.ForEachAsync(
            filePairs,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (pair, token) =>
            {
                var fileInfo = await _curseForge.GetFileByIdAsync(pair.ProjectId, pair.FileId, token).ConfigureAwait(false);
                if (fileInfo is null) return;

                if (!fileInfo.AllowDistribution || string.IsNullOrWhiteSpace(fileInfo.DownloadUrl))
                {
                    blocked.Add(new BlockedCurseForgeDownload(
                        pair.ProjectId.ToString(),
                        fileInfo.DisplayName,
                        fileInfo.FileName,
                        fileInfo.ManualDownloadPageUrl ?? $"https://www.curseforge.com/projects/{pair.ProjectId}/files/{pair.FileId}",
                        ModContentType.Mod,
                        null,
                        fileInfo.VersionId,
                        fileInfo.VersionNumber,
                        fileInfo.Dependencies));
                    return;
                }

                try
                {
                    var pooled = await _assetPool.EnsureDownloadedToPoolAsync(
                        fileInfo.DownloadUrl,
                        fileInfo.Sha512,
                        fileInfo.Sha1,
                        fileInfo.FileName,
                        headers,
                        null,
                        token).ConfigureAwait(false);

                    var dest = Path.Combine(gameDir, "mods", fileInfo.FileName);
                    _fileLink.LinkOrCopy(pooled.PoolPath, dest);
                    var done = Interlocked.Increment(ref completed);
                    statusProgress?.Report($"Модпак «{packName}»: моды {done}/{filePairs.Count}...");
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
                {
                    blocked.Add(new BlockedCurseForgeDownload(
                        pair.ProjectId.ToString(),
                        fileInfo.DisplayName,
                        fileInfo.FileName,
                        fileInfo.ManualDownloadPageUrl ?? $"https://www.curseforge.com/projects/{pair.ProjectId}/files/{pair.FileId}",
                        ModContentType.Mod,
                        null,
                        fileInfo.VersionId,
                        fileInfo.VersionNumber,
                        fileInfo.Dependencies));
                }
            }).ConfigureAwait(false);

        ExtractOverridesSafe(zip, overridesPrefix, gameDir);
        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
        return new ModpackInstallResult(instance, completed, blocked.ToList());
    }

    private static void ExtractOverridesSafe(ZipArchive zip, string prefix, string gameDir)
    {
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var normalized = entry.FullName.Replace('\\', '/');
            if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

            var relPath = normalized[prefix.Length..];
            if (string.IsNullOrWhiteSpace(relPath)) continue;

            var destPath = ZipSlipGuard.GetSafeExtractPath(gameDir, relPath);
            var parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);

            entry.ExtractToFile(destPath, overwrite: true);
        }
    }

    private static async Task<ModSearchResult> SafeSearchAsync(IModPlatformClient client, ModSearchQuery query, CancellationToken ct)
    {
        try
        {
            return await client.SearchAsync(query, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new ModSearchResult([], 0, $"{client.Platform}: {ex.Message}");
        }
    }

    private string GetContentSubDirectory(Instance instance, ModContentType contentType, string? targetSubDirectory = null)
    {
        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        if (!string.IsNullOrWhiteSpace(targetSubDirectory))
            return ZipSlipGuard.GetSafeExtractPath(gameDir, targetSubDirectory);

        return contentType switch
        {
            ModContentType.ResourcePack => Path.Combine(gameDir, "resourcepacks"),
            ModContentType.ShaderPack => Path.Combine(gameDir, "shaderpacks"),
            ModContentType.DataPack => Path.Combine(gameDir, "datapacks"),
            _ => Path.Combine(gameDir, "mods")
        };
    }

    private static void ScanContentDir(
        string dir,
        ModContentType type,
        string[] extensions,
        Dictionary<string, ModItem> dbByBaseName,
        List<(string FullPath, string FileName, ModContentType Type, bool IsEnabled, ModItem? DbItem)> output)
    {
        if (!Directory.Exists(dir)) return;

        foreach (var f in Directory.EnumerateFiles(dir))
        {
            if (!extensions.Any(ext => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                continue;

            var name = Path.GetFileName(f);
            var enabled = !name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            dbByBaseName.TryGetValue(NormalizeBaseFileName(name), out var dbItem);
            output.Add((f, name, type, enabled, dbItem));
        }
    }

    private static string NormalizeBaseFileName(string fileName) =>
        fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? fileName[..^9] : fileName;

    private static string StripExtension(string fileName)
    {
        var baseName = NormalizeBaseFileName(fileName);
        return Path.GetFileNameWithoutExtension(baseName);
    }
}
