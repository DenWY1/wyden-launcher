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
        CancellationToken ct = default,
        IReadOnlyList<string>? pluginLoaders = null)
    {
        IModPlatformClient provider = platform == ModPlatform.CurseForge ? _curseForge : _modrinth;
        return provider.GetVersionsAsync(projectId, minecraftVersion, loaderType, contentType, ct, pluginLoaders);
    }

    public async Task<ServerContentInstallResult> InstallServerContentAsync(
        ModSearchHit project,
        string targetDirectory,
        string minecraftVersion,
        ModLoaderType? loaderType,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? pluginLoaders = null)
    {
        statusProgress?.Report($"Поиск совместимой версии «{project.Title}»...");
        var versions = await GetVersionsAsync(
            project.Platform,
            project.ProjectId,
            minecraftVersion,
            loaderType,
            project.ContentType,
            ct,
            pluginLoaders).ConfigureAwait(false);

        var version = ModUpgradeConflictResolver.OrderCandidatesForUpgrade(versions).FirstOrDefault();
        if (version is null)
        {
            return new ServerContentInstallResult(
                Succeeded: false,
                InstalledFileName: string.Empty,
                InstalledDependencyNames: [],
                Message: $"Для «{project.Title}» не найдена совместимая версия под Minecraft {minecraftVersion}.");
        }

        if (!project.AllowDistribution || !version.AllowDistribution || string.IsNullOrWhiteSpace(version.DownloadUrl))
        {
            var mirror = await TryResolveModrinthMirrorBySha1Async(version, statusProgress, ct).ConfigureAwait(false);
            if (mirror is not null)
            {
                version = mirror;
            }
            else
            {
                var manualUrl = version.ManualDownloadPageUrl ?? project.ProjectUrl ?? $"https://www.curseforge.com/projects/{project.ProjectId}";
                return new ServerContentInstallResult(
                    Succeeded: false,
                    InstalledFileName: version.FileName,
                    InstalledDependencyNames: [],
                    ManualDownloadUrl: manualUrl,
                    Message: $"Автор «{project.Title}» запретил прямую загрузку через API. Скачайте файл вручную на странице проекта.");
            }
        }

        Directory.CreateDirectory(targetDirectory);
        statusProgress?.Report($"Загрузка «{project.Title}» ({version.VersionNumber})...");

        try
        {
            await DownloadAndLinkToDirectoryAsync(project.Platform, version, targetDirectory, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (project.Platform == ModPlatform.CurseForge && ex.StatusCode == HttpStatusCode.Forbidden)
        {
            var mirror = await TryResolveModrinthMirrorBySha1Async(version, statusProgress, ct).ConfigureAwait(false);
            if (mirror is not null)
            {
                await DownloadAndLinkToDirectoryAsync(ModPlatform.Modrinth, mirror, targetDirectory, ct).ConfigureAwait(false);
            }
            else
            {
                var manualUrl = version.ManualDownloadPageUrl ?? project.ProjectUrl ?? $"https://www.curseforge.com/projects/{project.ProjectId}";
                return new ServerContentInstallResult(
                    Succeeded: false,
                    InstalledFileName: version.FileName,
                    InstalledDependencyNames: [],
                    ManualDownloadUrl: manualUrl,
                    Message: $"CurseForge CDN вернул HTTP 403 для «{project.Title}». Скачайте файл вручную на странице проекта.");
            }
        }

        var installedDeps = new List<string>();
        if (project.ContentType is ModContentType.Mod or ModContentType.Plugin)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $"{project.Platform}:{project.ProjectId}" };
            await InstallServerDependenciesRecursiveAsync(
                project.Platform,
                project.ContentType,
                version.Dependencies,
                targetDirectory,
                minecraftVersion,
                loaderType,
                pluginLoaders,
                visited,
                installedDeps,
                depth: 0,
                statusProgress,
                ct).ConfigureAwait(false);
        }

        return new ServerContentInstallResult(
            Succeeded: true,
            InstalledFileName: version.FileName,
            InstalledDependencyNames: installedDeps);
    }

    private async Task InstallServerDependenciesRecursiveAsync(
        ModPlatform platform,
        ModContentType contentType,
        IReadOnlyList<ModDependencyRef> dependencies,
        string targetDirectory,
        string minecraftVersion,
        ModLoaderType? loaderType,
        IReadOnlyList<string>? pluginLoaders,
        HashSet<string> visited,
        List<string> installedDeps,
        int depth,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        if (depth >= 4)
            return;

        var requiredDeps = dependencies.Where(d => d.DependencyType == ModDependencyType.Required).ToList();
        if (requiredDeps.Count == 0)
            return;

        IModPlatformClient provider = platform == ModPlatform.CurseForge ? _curseForge : _modrinth;
        foreach (var dep in requiredDeps)
        {
            ct.ThrowIfCancellationRequested();
            var depProjId = dep.ProjectId;
            ModVersionFile? pinnedVersion = null;

            if (!string.IsNullOrWhiteSpace(dep.VersionId) && platform == ModPlatform.Modrinth)
            {
                var exact = await _modrinth.GetVersionByIdAsync(dep.VersionId, ct).ConfigureAwait(false);
                if (exact is not null)
                {
                    if (string.IsNullOrWhiteSpace(depProjId))
                        depProjId = exact.ProjectId;

                    if (exact.GameVersions.Contains(minecraftVersion, StringComparer.OrdinalIgnoreCase))
                        pinnedVersion = exact;
                }
            }

            if (string.IsNullOrWhiteSpace(depProjId))
                continue;

            var key = $"{platform}:{depProjId}";
            if (!visited.Add(key))
                continue;

            var depProject = await provider.GetProjectAsync(depProjId, ct).ConfigureAwait(false);
            if (depProject is null)
                continue;

            var depVersion = pinnedVersion;
            if (depVersion is null)
            {
                var vers = await provider.GetVersionsAsync(depProjId, minecraftVersion, loaderType, contentType, ct, pluginLoaders).ConfigureAwait(false);
                depVersion = ModUpgradeConflictResolver.OrderCandidatesForUpgrade(vers).FirstOrDefault();
            }

            if (depVersion is null)
                continue;

            if (!depProject.AllowDistribution || !depVersion.AllowDistribution || string.IsNullOrWhiteSpace(depVersion.DownloadUrl))
            {
                var mirror = await TryResolveModrinthMirrorBySha1Async(depVersion, statusProgress, ct).ConfigureAwait(false);
                if (mirror is null)
                    continue;
                depVersion = mirror;
            }

            var safeDepFileName = SanitizeContentFileName(depVersion.FileName);
            var existingPath = Path.Combine(targetDirectory, safeDepFileName);
            if (!File.Exists(existingPath))
            {
                statusProgress?.Report($"Установка зависимости «{depProject.Title}»...");
                try
                {
                    await DownloadAndLinkToDirectoryAsync(platform, depVersion, targetDirectory, ct).ConfigureAwait(false);
                    installedDeps.Add(depProject.Title);
                }
                catch (HttpRequestException ex) when (platform == ModPlatform.CurseForge && ex.StatusCode == HttpStatusCode.Forbidden)
                {
                    var mirror = await TryResolveModrinthMirrorBySha1Async(depVersion, statusProgress, ct).ConfigureAwait(false);
                    if (mirror is null)
                        continue;

                    try
                    {
                        await DownloadAndLinkToDirectoryAsync(ModPlatform.Modrinth, mirror, targetDirectory, ct).ConfigureAwait(false);
                        installedDeps.Add(depProject.Title);
                    }
                    catch
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }
            }

            await InstallServerDependenciesRecursiveAsync(
                platform,
                contentType,
                depVersion.Dependencies,
                targetDirectory,
                minecraftVersion,
                loaderType,
                pluginLoaders,
                visited,
                installedDeps,
                depth + 1,
                statusProgress,
                ct).ConfigureAwait(false);
        }
    }

    private async Task DownloadAndLinkToDirectoryAsync(
        ModPlatform platform,
        ModVersionFile version,
        string targetDirectory,
        CancellationToken ct)
    {
        var safeFileName = SanitizeContentFileName(version.FileName);
        var headers = platform == ModPlatform.CurseForge && IsCurseForgeDownloadHost(version.DownloadUrl)
            ? _curseForge.GetDownloadHeaders()
            : null;
        var pooled = await _assetPool.EnsureDownloadedToPoolAsync(
            version.DownloadUrl!,
            version.Sha512,
            version.Sha1,
            safeFileName,
            headers,
            null,
            ct).ConfigureAwait(false);

        Directory.CreateDirectory(targetDirectory);
        var destPath = Path.Combine(targetDirectory, safeFileName);
        _fileLink.LinkOrCopy(pooled.PoolPath, destPath);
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

            version = ModUpgradeConflictResolver.OrderCandidatesForUpgrade(versions).FirstOrDefault();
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

        // Check main file distribution availability (CurseForge allowModDistribution == false / downloadUrl == null fallback)
        if (!project.AllowDistribution || !version.AllowDistribution || string.IsNullOrWhiteSpace(version.DownloadUrl))
        {
            var mirror = await TryResolveModrinthMirrorBySha1Async(version, statusProgress, ct).ConfigureAwait(false);
            if (mirror is not null)
            {
                version = mirror;
            }
            else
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
        }

        // Download main file into pool & hardlink into instance folder
        statusProgress?.Report($"Загрузка «{project.Title}» ({version.VersionNumber})...");
        try
        {
            await DownloadAndLinkContentFileAsync(targetInstance, project, version, targetSubDirectory, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (project.Platform == ModPlatform.CurseForge && ex.StatusCode == HttpStatusCode.Forbidden)
        {
            var mirror = await TryResolveModrinthMirrorBySha1Async(version, statusProgress, ct).ConfigureAwait(false);
            if (mirror is not null)
            {
                await DownloadAndLinkContentFileAsync(targetInstance, project, mirror, targetSubDirectory, ct).ConfigureAwait(false);
            }
            else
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
        }
        installedProjectIds.Add($"{project.Platform}:{project.ProjectId}");

        // Auto-install required dependencies (for Mods)
        var compatNotes = new List<string>();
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

            // Automatically align mod versions if the newly installed mod conflicts with other mods in the instance
            if (targetInstance.LoaderType != ModLoaderType.Vanilla && specificVersion is null && installedProjectIds.Count > 1)
            {
                try
                {
                    var fix = await VerifyAndFixModCompatibilityCoreAsync(
                        targetInstance,
                        runRemoteIdentify: false,
                        autoDisableUnresolvable: false,
                        statusProgress,
                        ct).ConfigureAwait(false);
                    if (fix.Changes.Count > 0)
                        compatNotes.AddRange(fix.Changes);
                }
                catch
                {
                    // Non-fatal post-install alignment check
                }
            }
        }

        // Resolve optional dependencies to suggest to the user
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

        // Update instance.json manifest
        await _manifestService.SaveAsync(targetInstance, null, ct).ConfigureAwait(false);

        return new ContentInstallResult(
            Succeeded: true,
            InstalledFileName: version.FileName,
            InstalledDependencyNames: installedDeps,
            OptionalDependencies: optionalHits,
            BlockedDownloads: blocked,
            Message: compatNotes.Count > 0
                ? $"Установлено: {project.Title} (выровнено для совместимости: {compatNotes.Count})"
                : installedDeps.Count > 0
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
        {
            var mirror = await TryResolveModrinthMirrorBySha1Async(version, statusProgress, ct).ConfigureAwait(false);
            if (mirror is not null)
                version = mirror;
            else
                throw new InvalidOperationException($"Модпак «{modpackProject.Title}» запрещён для прямой загрузки через CurseForge API.");
        }

        statusProgress?.Report($"Скачивание архива модпака «{modpackProject.Title}»...");
        var safePackFileName = SanitizeContentFileName(version.FileName);
        var headers = modpackProject.Platform == ModPlatform.CurseForge && IsCurseForgeDownloadHost(version.DownloadUrl)
            ? _curseForge.GetDownloadHeaders()
            : null;
        PooledAssetInfo pooledPack;
        try
        {
            pooledPack = await _assetPool.EnsureDownloadedToPoolAsync(
                version.DownloadUrl!,
                version.Sha512,
                version.Sha1,
                safePackFileName,
                headers,
                null,
                ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (modpackProject.Platform == ModPlatform.CurseForge && ex.StatusCode == HttpStatusCode.Forbidden)
        {
            var mirror = await TryResolveModrinthMirrorBySha1Async(version, statusProgress, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"CurseForge CDN вернул HTTP 403 для модпака «{modpackProject.Title}».", ex);
            pooledPack = await _assetPool.EnsureDownloadedToPoolAsync(
                mirror.DownloadUrl!,
                mirror.Sha512,
                mirror.Sha1,
                SanitizeContentFileName(mirror.FileName),
                null,
                null,
                ct).ConfigureAwait(false);
        }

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

        // Batch lookup on Modrinth by SHA-512 (identifies ALL local mods/resourcepacks/shaders.)
        var allSha512 = fileHashes.Values.Select(v => v.Sha512).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var mrIdentified = await _modrinth.LookupVersionsBySha512Async(allSha512, ct).ConfigureAwait(false);

        // Fetch Modrinth project metadata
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

        // Batch lookup on CurseForge by MurmurHash2 (for files not matched on Modrinth, when API key configured)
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

        // Persist enriched metadata & icons into SQLite, collect update candidates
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
                            IsFileLoaderCompatible(instance.LoaderType, lf.Loaders))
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

        // Filter out single-mod updates that would break another installed Fabric mod's explicit Modrinth VersionId pin
        // when that dependent mod has no update of its own (e.g. Iris 1.11.4 on MC 26.2 pinning Sodium 0.9.2).
        if (instance.LoaderType != ModLoaderType.Vanilla && updates.Count > 0)
        {
            var updatingProjects = new HashSet<string>(
                updates.Where(u => u.ContentType == ModContentType.Mod).Select(u => $"{u.Platform}:{u.ProjectId}"),
                StringComparer.OrdinalIgnoreCase);

            var pinnedCurrentVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in scannedFiles)
            {
                if (file.Type != ModContentType.Mod || !file.IsEnabled)
                    continue;

                var (sha512, _, _) = fileHashes[file.FullPath];
                if (!mrIdentified.TryGetValue(sha512, out var mrVer))
                    continue;

                var selfKey = $"{ModPlatform.Modrinth}:{mrVer.ProjectId}";
                if (updatingProjects.Contains(selfKey))
                    continue;

                foreach (var dep in mrVer.Dependencies)
                {
                    if (dep.DependencyType == ModDependencyType.Required &&
                        !string.IsNullOrWhiteSpace(dep.ProjectId) &&
                        !string.IsNullOrWhiteSpace(dep.VersionId))
                    {
                        pinnedCurrentVersions[$"{ModPlatform.Modrinth}:{dep.ProjectId}"] = dep.VersionId;
                    }
                }
            }

            if (pinnedCurrentVersions.Count > 0)
            {
                updates.RemoveAll(u =>
                    u.ContentType == ModContentType.Mod &&
                    pinnedCurrentVersions.TryGetValue($"{u.Platform}:{u.ProjectId}", out var requiredVid) &&
                    !string.Equals(u.LatestVersion.VersionId, requiredVid, StringComparison.OrdinalIgnoreCase));
            }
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
        var touchedFabricMods = false;

        for (var i = 0; i < updates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var u = updates[i];
            var targetVer = u.LatestVersion;
            if (!targetVer.AllowDistribution || string.IsNullOrWhiteSpace(targetVer.DownloadUrl))
            {
                var mirror = await TryResolveModrinthMirrorBySha1Async(targetVer, statusProgress, ct).ConfigureAwait(false);
                if (mirror is null)
                    continue;
                targetVer = mirror;
            }

            statusProgress?.Report($"Обновление {i + 1}/{updates.Count}: {u.DisplayName} → {targetVer.VersionNumber}...");

            var targetDir = !string.IsNullOrWhiteSpace(u.InstalledFullPath)
                ? (Path.GetDirectoryName(u.InstalledFullPath) ?? GetContentSubDirectory(instance, u.ContentType))
                : GetContentSubDirectory(instance, u.ContentType);
            Directory.CreateDirectory(targetDir);

            var safeFileName = SanitizeContentFileName(targetVer.FileName);
            var headers = u.Platform == ModPlatform.CurseForge && IsCurseForgeDownloadHost(targetVer.DownloadUrl)
                ? _curseForge.GetDownloadHeaders()
                : null;
            PooledAssetInfo pooled;
            try
            {
                pooled = await _assetPool.EnsureDownloadedToPoolAsync(
                    targetVer.DownloadUrl!,
                    targetVer.Sha512,
                    targetVer.Sha1,
                    safeFileName,
                    headers,
                    null,
                    ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (u.Platform == ModPlatform.CurseForge && ex.StatusCode == HttpStatusCode.Forbidden)
            {
                var mirror = await TryResolveModrinthMirrorBySha1Async(targetVer, statusProgress, ct).ConfigureAwait(false);
                if (mirror is null)
                    continue;

                targetVer = mirror;
                safeFileName = SanitizeContentFileName(targetVer.FileName);
                pooled = await _assetPool.EnsureDownloadedToPoolAsync(
                    targetVer.DownloadUrl!,
                    targetVer.Sha512,
                    targetVer.Sha1,
                    safeFileName,
                    null,
                    null,
                    ct).ConfigureAwait(false);
            }

            var wasDisabled = u.InstalledFileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            var newFileName = wasDisabled ? safeFileName + ".disabled" : safeFileName;
            var newDestPath = Path.Combine(targetDir, newFileName);

            _fileLink.LinkOrCopy(pooled.PoolPath, newDestPath);

            // Remove old file if filename changed
            if (!string.IsNullOrWhiteSpace(u.InstalledFullPath) &&
                !string.Equals(Path.GetFullPath(u.InstalledFullPath), Path.GetFullPath(newDestPath), StringComparison.OrdinalIgnoreCase) &&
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
                VersionNumber = targetVer.VersionNumber,
                ContentType = u.ContentType,
                Platform = u.Platform,
                ProjectId = u.ProjectId,
                VersionId = targetVer.VersionId,
                IconUrl = u.IconUrl,
                Sha1 = pooled.Sha1,
                Sha512 = pooled.Sha512,
                Murmur2 = pooled.Murmur2,
                Dependencies = targetVer.Dependencies.ToList(),
                InstalledAt = DateTimeOffset.UtcNow
            }, ct).ConfigureAwait(false);

            updatedCount++;
            if (u.ContentType == ModContentType.Mod && instance.LoaderType != ModLoaderType.Vanilla)
                touchedFabricMods = true;
        }

        // Verify Fabric mod compatibility after updating mods so Sodium/Iris/Sodium Extra stay mutually aligned
        if (touchedFabricMods && updates.Count > 0)
        {
            statusProgress?.Report("Проверка совместимости обновлённых модов...");
            try
            {
                await VerifyAndFixModCompatibilityCoreAsync(
                    instance,
                    runRemoteIdentify: false,
                    autoDisableUnresolvable: false,
                    statusProgress,
                    ct).ConfigureAwait(false);
            }
            catch
            {
                // Non-fatal post-update check
            }
        }

        if (updatedCount > 0)
            await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);

        return updatedCount;
    }

    public async Task<InstanceUpgradePlan> PlanInstanceUpgradeAsync(
        Instance instance,
        string targetMinecraftVersion,
        ModLoaderType targetLoaderType,
        string? targetLoaderVersion,
        bool includeResourceAndShaderPacks = true,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(instance);

        statusProgress?.Report("Определение установленных модов и контента...");
        try
        {
            await CheckUpdatesAndEnrichIconsAsync(instance, ct).ConfigureAwait(false);
        }
        catch
        {
            // Continue with already known metadata if remote batch lookup partially failed
        }

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        var existingDb = await _modRepository.GetByInstanceAsync(instance.Id, ct).ConfigureAwait(false);
        var dbByBaseName = new Dictionary<string, ModItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in existingDb)
        {
            var baseKey = NormalizeBaseFileName(item.FileName);
            if (!dbByBaseName.ContainsKey(baseKey) || item.Platform != ModPlatform.Local)
                dbByBaseName[baseKey] = item;
        }

        var scannedFiles = new List<(string FullPath, string FileName, ModContentType Type, bool IsEnabled, ModItem? DbItem)>();
        ScanContentDir(Path.Combine(gameDir, "mods"), ModContentType.Mod, [".jar", ".jar.disabled"], dbByBaseName, scannedFiles);
        if (includeResourceAndShaderPacks)
        {
            ScanContentDir(Path.Combine(gameDir, "resourcepacks"), ModContentType.ResourcePack, [".zip", ".zip.disabled"], dbByBaseName, scannedFiles);
            ScanContentDir(Path.Combine(gameDir, "shaderpacks"), ModContentType.ShaderPack, [".zip", ".zip.disabled"], dbByBaseName, scannedFiles);
        }

        var planItems = new List<InstanceUpgradePlanItem>();
        var conflictResolutions = new List<string>();

        if (scannedFiles.Count == 0)
        {
            return new InstanceUpgradePlan(
                instance.MinecraftVersion,
                instance.LoaderType,
                targetMinecraftVersion,
                targetLoaderType,
                targetLoaderVersion,
                planItems,
                conflictResolutions);
        }

        // Fetch candidate versions for every identified content file targeting (targetMinecraftVersion, targetLoaderType)
        var candidatesByKey = new ConcurrentDictionary<string, List<ModVersionFile>>(StringComparer.OrdinalIgnoreCase);
        var displayNameByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fileMetaByKey = new Dictionary<string, (string FullPath, string FileName, ModContentType Type, bool IsEnabled, ModItem DbItem)>(StringComparer.OrdinalIgnoreCase);
        var localUnknownItems = new List<InstanceUpgradePlanItem>();

        var identifiable = new List<(string Key, string FullPath, string FileName, ModContentType Type, bool IsEnabled, ModItem DbItem)>();
        foreach (var f in scannedFiles)
        {
            var db = f.DbItem;
            var displayName = !string.IsNullOrWhiteSpace(db?.DisplayName) ? db.DisplayName : StripExtension(f.FileName);
            if (db is null || db.Platform == ModPlatform.Local || string.IsNullOrWhiteSpace(db.ProjectId))
            {
                var localIncompatibleMc = false;
                string? localReason = null;
                if (f.Type == ModContentType.Mod && f.IsEnabled && targetLoaderType != ModLoaderType.Vanilla)
                {
                    var localJar = ModUpgradeConflictResolver.TryReadModJarConstraints(f.FullPath, targetLoaderType);
                    if (localJar is not null &&
                        localJar.Depends.TryGetValue("minecraft", out var mcPreds) &&
                        !ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate(targetMinecraftVersion, mcPreds))
                    {
                        localIncompatibleMc = true;
                        localReason = $"Не совместим с MC {targetMinecraftVersion} (требует {string.Join(" || ", mcPreds)})";
                    }
                }

                localUnknownItems.Add(new InstanceUpgradePlanItem(
                    ContentType: f.Type,
                    Platform: ModPlatform.Local,
                    ProjectId: null,
                    DisplayName: displayName,
                    InstalledFileName: f.FileName,
                    InstalledFullPath: f.FullPath,
                    CurrentVersionNumber: db?.VersionNumber,
                    TargetVersion: null,
                    Action: f.Type == ModContentType.Mod
                        ? (localIncompatibleMc
                            ? InstanceUpgradeItemAction.DisableIncompatible
                            : (f.IsEnabled ? InstanceUpgradeItemAction.KeepLocalUnknown : InstanceUpgradeItemAction.KeepCompatible))
                        : InstanceUpgradeItemAction.KeepCompatible,
                    Reason: localReason ?? (f.Type == ModContentType.Mod
                        ? "Локальный файл (нет на Modrinth/CurseForge)"
                        : "Локальный пак оставлен без изменений"),
                    IconUrl: db?.IconUrl));
                continue;
            }

            var key = $"{f.Type}:{db.Platform}:{db.ProjectId}:{f.FileName}";
            fileMetaByKey[key] = (f.FullPath, f.FileName, f.Type, f.IsEnabled, db);
            displayNameByKey[key] = displayName;
            identifiable.Add((key, f.FullPath, f.FileName, f.Type, f.IsEnabled, db));
        }

        var doneCount = 0;
        using var gate = new SemaphoreSlim(6, 6);
        await Task.WhenAll(identifiable.Select(async item =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var loaderFilter = item.Type == ModContentType.Mod && targetLoaderType != ModLoaderType.Vanilla
                    ? (ModLoaderType?)targetLoaderType
                    : null;

                var versions = await GetVersionsAsync(
                    item.DbItem.Platform,
                    item.DbItem.ProjectId!,
                    targetMinecraftVersion,
                    loaderFilter,
                    item.Type,
                    ct).ConfigureAwait(false);

                // For shaders/resourcepacks, if exact MC version has no tag, check universal/all versions and keep existing if fine
                var ordered = ModUpgradeConflictResolver.OrderCandidatesForUpgrade(versions);
                candidatesByKey[item.Key] = ordered;

                var cur = Interlocked.Increment(ref doneCount);
                statusProgress?.Report($"Проверка совместимости ({cur}/{identifiable.Count}): {displayNameByKey[item.Key]}...");
            }
            catch
            {
                candidatesByKey[item.Key] = [];
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        // For Modrinth mods with explicit pinned VersionId dependencies (e.g. Iris -> Sodium), ensure pinned version is in candidate list if compatible
        var modItems = identifiable.Where(x => x.Type == ModContentType.Mod).ToList();
        var modKeyByProj = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in modItems)
            modKeyByProj[$"{m.DbItem.Platform}:{m.DbItem.ProjectId}"] = m.Key;

        var extraPinnedFetches = new List<(string TargetModKey, string PinnedVersionId)>();
        foreach (var m in modItems)
        {
            if (m.DbItem.Platform != ModPlatform.Modrinth) continue;
            if (!candidatesByKey.TryGetValue(m.Key, out var cands)) continue;

            foreach (var cand in cands.Take(5))
            {
                foreach (var dep in cand.Dependencies)
                {
                    if (dep.DependencyType != ModDependencyType.Required ||
                        string.IsNullOrWhiteSpace(dep.ProjectId) ||
                        string.IsNullOrWhiteSpace(dep.VersionId))
                        continue;

                    if (!modKeyByProj.TryGetValue($"{ModPlatform.Modrinth}:{dep.ProjectId}", out var targetKey))
                        continue;

                    if (candidatesByKey.TryGetValue(targetKey, out var targetCands) &&
                        !targetCands.Any(v => string.Equals(v.VersionId, dep.VersionId, StringComparison.OrdinalIgnoreCase)))
                    {
                        extraPinnedFetches.Add((targetKey, dep.VersionId));
                    }
                }
            }
        }

        foreach (var (targetKey, pinnedVid) in extraPinnedFetches.Distinct())
        {
            try
            {
                var pinned = await _modrinth.GetVersionByIdAsync(pinnedVid, ct).ConfigureAwait(false);
                if (pinned is not null &&
                    pinned.GameVersions.Contains(targetMinecraftVersion, StringComparer.OrdinalIgnoreCase) &&
                    IsFileLoaderCompatible(targetLoaderType, pinned.Loaders))
                {
                    if (candidatesByKey.TryGetValue(targetKey, out var list) &&
                        !list.Any(v => string.Equals(v.VersionId, pinned.VersionId, StringComparison.OrdinalIgnoreCase)))
                    {
                        list.Add(pinned);
                    }
                }
            }
            catch
            {
                // Ignore transient pin fetch failure
            }
        }

        // Run metadata constraint solver across all mods (resolves Sodium <-> Iris pins & Sodium <-> Indium incompatibilities.)
        statusProgress?.Report("Разрешение зависимостей и конфликтов версий...");
        var modCandidatesReadOnly = modItems.ToDictionary(
            m => m.Key,
            m => (IReadOnlyList<ModVersionFile>)(candidatesByKey.TryGetValue(m.Key, out var list) ? list : []),
            StringComparer.OrdinalIgnoreCase);

        var resolvedMods = ModUpgradeConflictResolver.ResolveMetadataConstraints(
            modCandidatesReadOnly,
            displayNameByKey,
            conflictResolutions);

        // Build plan items for Mods
        var activeModProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiredDepQueue = new List<(ModPlatform Platform, ModDependencyRef Dep, string RequiredBy)>();

        foreach (var m in modItems)
        {
            var displayName = displayNameByKey[m.Key];
            var db = m.DbItem;
            var res = resolvedMods[m.Key];
            activeModProjects.Add($"{db.Platform}:{db.ProjectId}");

            if (res.MarkedIncompatible)
            {
                planItems.Add(new InstanceUpgradePlanItem(
                    ModContentType.Mod,
                    db.Platform,
                    db.ProjectId,
                    displayName,
                    m.FileName,
                    m.FullPath,
                    db.VersionNumber,
                    null,
                    InstanceUpgradeItemAction.DisableIncompatible,
                    res.ResolutionNote ?? $"Несовместим с другими модами на MC {targetMinecraftVersion}",
                    db.IconUrl));
                continue;
            }

            if (res.SelectedVersion is null)
            {
                planItems.Add(new InstanceUpgradePlanItem(
                    ModContentType.Mod,
                    db.Platform,
                    db.ProjectId,
                    displayName,
                    m.FileName,
                    m.FullPath,
                    db.VersionNumber,
                    null,
                    m.IsEnabled ? InstanceUpgradeItemAction.DisableIncompatible : InstanceUpgradeItemAction.KeepCompatible,
                    m.IsEnabled
                        ? $"Нет версии под MC {targetMinecraftVersion} ({targetLoaderType})"
                        : "Уже отключён (нет версии под новую MC)",
                    db.IconUrl));
                continue;
            }

            var targetVer = res.SelectedVersion;
            var alreadySame =
                (!string.IsNullOrWhiteSpace(db.VersionId) && string.Equals(db.VersionId, targetVer.VersionId, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(db.Sha512) && !string.IsNullOrWhiteSpace(targetVer.Sha512) && string.Equals(db.Sha512, targetVer.Sha512, StringComparison.OrdinalIgnoreCase));

            if (!targetVer.AllowDistribution || string.IsNullOrWhiteSpace(targetVer.DownloadUrl))
            {
                var mirror = await TryResolveModrinthMirrorBySha1Async(targetVer, statusProgress, ct).ConfigureAwait(false);
                if (mirror is not null)
                {
                    targetVer = mirror;
                }
                else
                {
                    planItems.Add(new InstanceUpgradePlanItem(
                        ModContentType.Mod,
                        db.Platform,
                        db.ProjectId,
                        displayName,
                        m.FileName,
                        m.FullPath,
                        db.VersionNumber,
                        targetVer,
                        InstanceUpgradeItemAction.ManualBlocked,
                        "Автор запретил автоскачивание через CurseForge API",
                        db.IconUrl));
                    continue;
                }
            }

            // Collect required dependencies of upgraded mod
            if (m.IsEnabled)
            {
                foreach (var dep in targetVer.Dependencies)
                {
                    if (dep.DependencyType == ModDependencyType.Required && !string.IsNullOrWhiteSpace(dep.ProjectId))
                        requiredDepQueue.Add((db.Platform, dep, displayName));
                }
            }

            planItems.Add(new InstanceUpgradePlanItem(
                ModContentType.Mod,
                db.Platform,
                db.ProjectId,
                displayName,
                m.FileName,
                m.FullPath,
                db.VersionNumber,
                targetVer,
                alreadySame ? InstanceUpgradeItemAction.KeepCompatible : InstanceUpgradeItemAction.Upgrade,
                alreadySame
                    ? "Уже совместим с целевой версией"
                    : (res.ResolutionNote ?? $"Обновление до {targetVer.VersionNumber}"),
                db.IconUrl));
        }

        // Resolve missing required dependencies on target MC version (e.g. Fabric API / Cloth Config / YACL)
        var addedDepProjects = new HashSet<string>(activeModProjects, StringComparer.OrdinalIgnoreCase);
        foreach (var (platform, dep, requiredBy) in requiredDepQueue)
        {
            var depKey = $"{platform}:{dep.ProjectId}";
            if (!addedDepProjects.Add(depKey))
                continue;

            try
            {
                IModPlatformClient provider = platform == ModPlatform.CurseForge ? _curseForge : _modrinth;
                var depProj = await provider.GetProjectAsync(dep.ProjectId, ct).ConfigureAwait(false);
                if (depProj is null)
                    continue;

                ModVersionFile? depVer = null;
                if (platform == ModPlatform.Modrinth && !string.IsNullOrWhiteSpace(dep.VersionId))
                {
                    var exact = await _modrinth.GetVersionByIdAsync(dep.VersionId, ct).ConfigureAwait(false);
                    if (exact is not null &&
                        exact.GameVersions.Contains(targetMinecraftVersion, StringComparer.OrdinalIgnoreCase) &&
                        IsFileLoaderCompatible(targetLoaderType, exact.Loaders))
                    {
                        depVer = exact;
                    }
                }

                if (depVer is null)
                {
                    var loaderFilter = targetLoaderType == ModLoaderType.Vanilla ? (ModLoaderType?)null : targetLoaderType;
                    var depVersions = await provider.GetVersionsAsync(dep.ProjectId, targetMinecraftVersion, loaderFilter, ModContentType.Mod, ct).ConfigureAwait(false);
                    depVer = ModUpgradeConflictResolver.OrderCandidatesForUpgrade(depVersions).FirstOrDefault();
                }

                if (depVer is null)
                    continue;

                if (!depVer.AllowDistribution || string.IsNullOrWhiteSpace(depVer.DownloadUrl))
                {
                    var mirror = await TryResolveModrinthMirrorBySha1Async(depVer, statusProgress, ct).ConfigureAwait(false);
                    if (mirror is not null)
                        depVer = mirror;
                }

                var blocked = !depVer.AllowDistribution || string.IsNullOrWhiteSpace(depVer.DownloadUrl);
                planItems.Add(new InstanceUpgradePlanItem(
                    ModContentType.Mod,
                    platform,
                    dep.ProjectId,
                    depProj.Title,
                    depVer.FileName,
                    null,
                    null,
                    depVer,
                    blocked ? InstanceUpgradeItemAction.ManualBlocked : InstanceUpgradeItemAction.InstallDependency,
                    blocked
                        ? $"Требуется для {requiredBy} (ручная загрузка CurseForge)"
                        : $"Обязательная зависимость для {requiredBy}",
                    depProj.IconUrl));
            }
            catch
            {
                // Non-critical dependency lookup failure
            }
        }

        // ResourcePacks & ShaderPacks upgrades (non-destructive: if no new version exists, keep existing pack intact)
        foreach (var p in identifiable.Where(x => x.Type is ModContentType.ResourcePack or ModContentType.ShaderPack))
        {
            var displayName = displayNameByKey[p.Key];
            var db = p.DbItem;
            var best = candidatesByKey.TryGetValue(p.Key, out var list) ? list.FirstOrDefault() : null;
            if (best is null)
            {
                planItems.Add(new InstanceUpgradePlanItem(
                    p.Type, db.Platform, db.ProjectId, displayName, p.FileName, p.FullPath, db.VersionNumber,
                    null, InstanceUpgradeItemAction.KeepCompatible,
                    "Оставлен без изменений (совместим)", db.IconUrl));
                continue;
            }

            var same = !string.IsNullOrWhiteSpace(db.VersionId) && string.Equals(db.VersionId, best.VersionId, StringComparison.OrdinalIgnoreCase);
            if (!best.AllowDistribution || string.IsNullOrWhiteSpace(best.DownloadUrl))
            {
                planItems.Add(new InstanceUpgradePlanItem(
                    p.Type, db.Platform, db.ProjectId, displayName, p.FileName, p.FullPath, db.VersionNumber,
                    best, InstanceUpgradeItemAction.KeepCompatible,
                    "Оставлен текущий файл", db.IconUrl));
                continue;
            }

            planItems.Add(new InstanceUpgradePlanItem(
                p.Type, db.Platform, db.ProjectId, displayName, p.FileName, p.FullPath, db.VersionNumber,
                best, same ? InstanceUpgradeItemAction.KeepCompatible : InstanceUpgradeItemAction.Upgrade,
                same ? "Уже актуальная версия" : $"Обновление до {best.VersionNumber}", db.IconUrl));
        }

        planItems.AddRange(localUnknownItems);

        // Sort so actionable changes appear at top (Upgrade -> InstallDependency -> DisableIncompatible -> ManualBlocked -> Keep)
        var orderedPlan = planItems
            .OrderBy(i => i.Action switch
            {
                InstanceUpgradeItemAction.Upgrade => 0,
                InstanceUpgradeItemAction.InstallDependency => 1,
                InstanceUpgradeItemAction.DisableIncompatible => 2,
                InstanceUpgradeItemAction.ManualBlocked => 3,
                InstanceUpgradeItemAction.KeepLocalUnknown => 4,
                _ => 5
            })
            .ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new InstanceUpgradePlan(
            instance.MinecraftVersion,
            instance.LoaderType,
            targetMinecraftVersion,
            targetLoaderType,
            targetLoaderVersion,
            orderedPlan,
            conflictResolutions);
    }

    public async Task<InstanceUpgradeResult> ExecuteInstanceUpgradeAsync(
        Instance instance,
        InstanceUpgradePlan plan,
        bool autoDisableIncompatible = true,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(plan);

        var warnings = new List<string>();
        var blocked = new List<BlockedCurseForgeDownload>();
        var upgradedCount = 0;
        var installedDepsCount = 0;
        var disabledCount = 0;
        var skippedCount = 0;

        // Download all planned Upgrade / InstallDependency items to the shared asset pool in parallel
        var toDownload = plan.Items
            .Where(i => i.Action is InstanceUpgradeItemAction.Upgrade or InstanceUpgradeItemAction.InstallDependency && i.TargetVersion is not null)
            .ToList();

        var stagedBag = new ConcurrentBag<(InstanceUpgradePlanItem Item, ModVersionFile Version, PooledAssetInfo Asset)>();
        var blockedBag = new ConcurrentBag<BlockedCurseForgeDownload>();
        var warningsBag = new ConcurrentBag<string>();
        var completedCount = 0;

        await Parallel.ForEachAsync(
            toDownload,
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (item, token) =>
            {
                var ver = item.TargetVersion!;
                if (!ver.AllowDistribution || string.IsNullOrWhiteSpace(ver.DownloadUrl))
                {
                    Interlocked.Increment(ref skippedCount);
                    Interlocked.Increment(ref completedCount);
                    return;
                }

                try
                {
                    var safeFileName = SanitizeContentFileName(ver.FileName);
                    var headers = item.Platform == ModPlatform.CurseForge && IsCurseForgeDownloadHost(ver.DownloadUrl)
                        ? _curseForge.GetDownloadHeaders()
                        : null;
                    var pooled = await _assetPool.EnsureDownloadedToPoolAsync(
                        ver.DownloadUrl,
                        ver.Sha512,
                        ver.Sha1,
                        safeFileName,
                        headers,
                        null,
                        token).ConfigureAwait(false);
                    stagedBag.Add((item, ver, pooled));
                }
                catch (HttpRequestException ex) when (item.Platform == ModPlatform.CurseForge && ex.StatusCode == HttpStatusCode.Forbidden)
                {
                    var mirror = await TryResolveModrinthMirrorBySha1Async(ver, statusProgress, token).ConfigureAwait(false);
                    if (mirror is not null)
                    {
                        try
                        {
                            var pooled = await _assetPool.EnsureDownloadedToPoolAsync(
                                mirror.DownloadUrl!,
                                mirror.Sha512,
                                mirror.Sha1,
                                SanitizeContentFileName(mirror.FileName),
                                null,
                                null,
                                token).ConfigureAwait(false);
                            stagedBag.Add((item, mirror, pooled));
                            return;
                        }
                        catch (Exception mirrorEx) when (mirrorEx is not OperationCanceledException)
                        {
                            warningsBag.Add($"{item.DisplayName}: ошибка загрузки с зеркала Modrinth ({mirrorEx.Message}).");
                        }
                    }

                    blockedBag.Add(new BlockedCurseForgeDownload(
                        item.ProjectId ?? string.Empty,
                        item.DisplayName,
                        ver.FileName,
                        ver.ManualDownloadPageUrl ?? $"https://www.curseforge.com/projects/{item.ProjectId}",
                        item.ContentType,
                        item.IconUrl,
                        ver.VersionId,
                        ver.VersionNumber,
                        ver.Dependencies));
                    warningsBag.Add($"{item.DisplayName}: CurseForge ограничил прямое скачивание (HTTP 403).");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Interlocked.Increment(ref skippedCount);
                    warningsBag.Add($"{item.DisplayName}: ошибка загрузки ({ex.Message}).");
                }
                finally
                {
                    var done = Interlocked.Increment(ref completedCount);
                    statusProgress?.Report($"Скачивание {done}/{toDownload.Count}: {item.DisplayName} ({ver.VersionNumber})...");
                }
            }).ConfigureAwait(false);

        var stagedDownloads = stagedBag.ToList();
        blocked.AddRange(blockedBag);
        warnings.AddRange(warningsBag);

        // Apply all downloaded files into instance folders + update SQLite
        for (var idx = 0; idx < stagedDownloads.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            var (item, ver, pooled) = stagedDownloads[idx];
            var targetDir = !string.IsNullOrWhiteSpace(item.InstalledFullPath)
                ? (Path.GetDirectoryName(item.InstalledFullPath) ?? GetContentSubDirectory(instance, item.ContentType))
                : GetContentSubDirectory(instance, item.ContentType);
            Directory.CreateDirectory(targetDir);

            var wasDisabled = !string.IsNullOrWhiteSpace(item.InstalledFileName) &&
                              item.InstalledFileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            var safeVerFileName = SanitizeContentFileName(ver.FileName);
            var newFileName = wasDisabled ? safeVerFileName + ".disabled" : safeVerFileName;
            var newDestPath = Path.Combine(targetDir, newFileName);

            _fileLink.LinkOrCopy(pooled.PoolPath, newDestPath);

            if (!string.IsNullOrWhiteSpace(item.InstalledFullPath) &&
                !string.Equals(Path.GetFullPath(item.InstalledFullPath), Path.GetFullPath(newDestPath), StringComparison.OrdinalIgnoreCase) &&
                File.Exists(item.InstalledFullPath))
            {
                try { File.Delete(item.InstalledFullPath); } catch { /* ignore */ }
            }

            if (!string.IsNullOrWhiteSpace(item.InstalledFileName))
                await _modRepository.DeleteByFileNameAsync(instance.Id, item.InstalledFileName, ct).ConfigureAwait(false);

            await _modRepository.UpsertAsync(new ModItem
            {
                InstanceId = instance.Id,
                FileName = newFileName,
                IsEnabled = !wasDisabled,
                DisplayName = item.DisplayName,
                VersionNumber = ver.VersionNumber,
                ContentType = item.ContentType,
                Platform = item.Platform,
                ProjectId = item.ProjectId,
                VersionId = ver.VersionId,
                IconUrl = item.IconUrl,
                Sha1 = pooled.Sha1,
                Sha512 = pooled.Sha512,
                Murmur2 = pooled.Murmur2,
                Dependencies = ver.Dependencies.ToList(),
                InstalledAt = DateTimeOffset.UtcNow
            }, ct).ConfigureAwait(false);

            if (item.Action == InstanceUpgradeItemAction.InstallDependency)
                installedDepsCount++;
            else
                upgradedCount++;
        }

        // Collect ManualBlocked items for caller awareness
        foreach (var item in plan.Items.Where(i => i.Action == InstanceUpgradeItemAction.ManualBlocked && i.TargetVersion is not null))
        {
            var ver = item.TargetVersion!;
            blocked.Add(new BlockedCurseForgeDownload(
                item.ProjectId ?? string.Empty,
                item.DisplayName,
                ver.FileName,
                ver.ManualDownloadPageUrl ?? $"https://www.curseforge.com/projects/{item.ProjectId}",
                item.ContentType,
                item.IconUrl,
                ver.VersionId,
                ver.VersionNumber,
                ver.Dependencies));
        }

        // Auto-disable incompatible mods (.jar -> .jar.disabled) so game launches without crash
        if (autoDisableIncompatible)
        {
            foreach (var item in plan.Items.Where(i =>
                i.Action == InstanceUpgradeItemAction.DisableIncompatible &&
                i.ContentType == ModContentType.Mod &&
                !string.IsNullOrWhiteSpace(i.InstalledFullPath) &&
                File.Exists(i.InstalledFullPath)))
            {
                var src = item.InstalledFullPath!;
                if (src.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
                    continue;

                var dst = src + ".disabled";
                try
                {
                    File.Move(src, dst, overwrite: true);
                    await _modRepository.DeleteByFileNameAsync(instance.Id, item.InstalledFileName, ct).ConfigureAwait(false);
                    await _modRepository.UpsertAsync(new ModItem
                    {
                        InstanceId = instance.Id,
                        FileName = Path.GetFileName(dst),
                        IsEnabled = false,
                        DisplayName = item.DisplayName,
                        VersionNumber = item.CurrentVersionNumber,
                        ContentType = ModContentType.Mod,
                        Platform = item.Platform,
                        ProjectId = item.ProjectId,
                        IconUrl = item.IconUrl,
                        InstalledAt = DateTimeOffset.UtcNow
                    }, ct).ConfigureAwait(false);
                    disabledCount++;
                }
                catch (Exception ex)
                {
                    warnings.Add($"Не удалось отключить {item.DisplayName}: {ex.Message}");
                }
            }
        }

        // Update instance version & loader metadata BEFORE running full Fabric compatibility alignment
        instance.MinecraftVersion = plan.TargetMinecraftVersion;
        instance.LoaderType = plan.TargetLoaderType;
        instance.LoaderVersion = plan.TargetLoaderType == ModLoaderType.Vanilla ? null : plan.TargetLoaderVersion;

        await _instanceRepository.UpsertInstanceAsync(instance, ct).ConfigureAwait(false);

        // Full-instance Fabric JAR SemVer verification & two-way conflict alignment (checks ALL enabled mods: upgraded + kept + local.)
        if (plan.TargetLoaderType != ModLoaderType.Vanilla)
        {
            statusProgress?.Report("Полная проверка совместимости fabric.mod.json (Sodium / Iris / Sodium Extra и др.)...");
            var compatFix = await VerifyAndFixModCompatibilityCoreAsync(
                instance,
                runRemoteIdentify: false,
                autoDisableUnresolvable: autoDisableIncompatible,
                statusProgress,
                ct).ConfigureAwait(false);

            upgradedCount += compatFix.FixedModsCount;
            disabledCount += compatFix.DisabledModsCount;
            warnings.AddRange(compatFix.Changes);
            warnings.AddRange(compatFix.RemainingWarnings);
        }

        await _instanceRepository.UpsertInstanceAsync(instance, ct).ConfigureAwait(false);
        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);

        statusProgress?.Report($"Готово! Обновлено модов: {upgradedCount}, зависимостей: {installedDepsCount}, отключено несовместимых: {disabledCount}.");
        return new InstanceUpgradeResult(upgradedCount, installedDepsCount, disabledCount, skippedCount, warnings, blocked);
    }

    public Task<ModCompatibilityFixResult> VerifyAndFixModCompatibilityAsync(
        Instance instance,
        bool autoDisableUnresolvable = true,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default) =>
        VerifyAndFixModCompatibilityCoreAsync(instance, runRemoteIdentify: true, autoDisableUnresolvable, statusProgress, ct);

    private sealed class LiveFabricModSlot
    {
        public required string FullPath { get; set; }
        public required string FileName { get; set; }
        public required string DisplayName { get; set; }
        public required ModPlatform Platform { get; set; }
        public string? ProjectId { get; set; }
        public string? VersionId { get; set; }
        public string? VersionNumber { get; set; }
        public string? IconUrl { get; set; }
        public ModUpgradeConflictResolver.FabricJarConstraints? Constraints { get; set; }
        public bool IsDisabled { get; set; }
        public bool Modified { get; set; }
        public ModVersionFile? NewVersion { get; set; }
        public PooledAssetInfo? NewAsset { get; set; }
    }

    private async Task<ModCompatibilityFixResult> VerifyAndFixModCompatibilityCoreAsync(
        Instance instance,
        bool runRemoteIdentify,
        bool autoDisableUnresolvable,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);

        if (instance.LoaderType == ModLoaderType.Vanilla)
            return new ModCompatibilityFixResult(0, 0, 0, false, [], []);

        if (runRemoteIdentify)
        {
            statusProgress?.Report("Определение метаданных установленных модов...");
            try
            {
                await CheckUpdatesAndEnrichIconsAsync(instance, ct).ConfigureAwait(false);
            }
            catch
            {
                // Continue with already-stored DB metadata
            }
        }

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        var modsDir = Path.Combine(gameDir, "mods");
        if (!Directory.Exists(modsDir))
            return new ModCompatibilityFixResult(0, 0, 0, false, [], []);

        var dbMods = await _modRepository.GetByInstanceAsync(instance.Id, ct).ConfigureAwait(false);
        var dbByBase = new Dictionary<string, ModItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in dbMods)
        {
            var baseKey = NormalizeBaseFileName(item.FileName);
            if (!dbByBase.ContainsKey(baseKey) || item.Platform != ModPlatform.Local)
                dbByBase[baseKey] = item;
        }

        var slots = new List<LiveFabricModSlot>();
        foreach (var jarPath in Directory.EnumerateFiles(modsDir, "*.jar"))
        {
            var fileName = Path.GetFileName(jarPath);
            var baseKey = NormalizeBaseFileName(fileName);
            dbByBase.TryGetValue(baseKey, out var db);
            var constraints = ModUpgradeConflictResolver.TryReadModJarConstraints(jarPath, instance.LoaderType);
            slots.Add(new LiveFabricModSlot
            {
                FullPath = jarPath,
                FileName = fileName,
                DisplayName = !string.IsNullOrWhiteSpace(db?.DisplayName) ? db.DisplayName : (constraints?.ModId ?? StripExtension(fileName)),
                Platform = db?.Platform ?? ModPlatform.Local,
                ProjectId = db?.ProjectId,
                VersionId = db?.VersionId,
                VersionNumber = db?.VersionNumber ?? constraints?.Version,
                IconUrl = db?.IconUrl,
                Constraints = constraints
            });
        }

        if (slots.Count == 0)
            return new ModCompatibilityFixResult(0, 0, 0, false, [], []);

        var changes = new List<string>();
        var remainingWarnings = new List<string>();
        var candidateCache = new Dictionary<string, List<ModVersionFile>>(StringComparer.OrdinalIgnoreCase);
        var jarConstraintCache = new Dictionary<string, (PooledAssetInfo Asset, ModUpgradeConflictResolver.FabricJarConstraints Constraints)>(StringComparer.OrdinalIgnoreCase);
        var triedSwitches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var loaderAdjusted = false;
        var effectiveLoaderVersion = instance.LoaderVersion;

        List<ModUpgradeConflictResolver.FabricConstraintViolation> GetCurrentViolations(string? loaderVer)
        {
            var excluded = new HashSet<int>();
            var list = new List<ModUpgradeConflictResolver.FabricJarConstraints?>(slots.Count);
            for (var i = 0; i < slots.Count; i++)
            {
                if (slots[i].IsDisabled)
                    excluded.Add(i);
                list.Add(slots[i].Constraints);
            }
            return ModUpgradeConflictResolver.ValidateModSet(list, instance.MinecraftVersion, instance.LoaderType, loaderVer, excluded);
        }

        var initialViolations = GetCurrentViolations(effectiveLoaderVersion);
        var issuesFound = initialViolations.Count;
        if (issuesFound == 0)
            return new ModCompatibilityFixResult(0, 0, 0, false, [], []);

        async Task<List<ModVersionFile>> GetCandidatesForSlotAsync(LiveFabricModSlot slot)
        {
            if (string.IsNullOrWhiteSpace(slot.ProjectId) || slot.Platform == ModPlatform.Local)
                return [];

            var cacheKey = $"{slot.Platform}:{slot.ProjectId}";
            if (candidateCache.TryGetValue(cacheKey, out var cached))
                return cached;

            try
            {
                var vers = await GetVersionsAsync(
                    slot.Platform,
                    slot.ProjectId,
                    instance.MinecraftVersion,
                    instance.LoaderType,
                    ModContentType.Mod,
                    ct).ConfigureAwait(false);
                var ordered = ModUpgradeConflictResolver.OrderCandidatesForUpgrade(vers);
                candidateCache[cacheKey] = ordered;
                return ordered;
            }
            catch
            {
                candidateCache[cacheKey] = [];
                return [];
            }
        }

        async Task<(PooledAssetInfo Asset, ModUpgradeConflictResolver.FabricJarConstraints Constraints)?> DownloadAndReadCandidateAsync(
            LiveFabricModSlot slot,
            ModVersionFile cand)
        {
            if (!cand.AllowDistribution || string.IsNullOrWhiteSpace(cand.DownloadUrl))
                return null;

            var key = $"{slot.Platform}:{slot.ProjectId}:{cand.VersionId}";
            if (jarConstraintCache.TryGetValue(key, out var cached))
                return cached;

            try
            {
                var headers = slot.Platform == ModPlatform.CurseForge && IsCurseForgeDownloadHost(cand.DownloadUrl)
                    ? _curseForge.GetDownloadHeaders()
                    : null;
                var pooled = await _assetPool.EnsureDownloadedToPoolAsync(
                    cand.DownloadUrl, cand.Sha512, cand.Sha1, SanitizeContentFileName(cand.FileName), headers, null, ct).ConfigureAwait(false);
                var parsed = ModUpgradeConflictResolver.TryReadModJarConstraints(pooled.PoolPath, instance.LoaderType);
                if (parsed is null)
                    return null;

                var entry = (pooled, parsed);
                jarConstraintCache[key] = entry;
                return entry;
            }
            catch
            {
                return null;
            }
        }

        async Task<bool> TrySwitchSlotToResolveAsync(
            int slotIdx,
            Func<ModUpgradeConflictResolver.FabricJarConstraints, bool> satisfiesImmediateNeed,
            int currentHardViolations,
            bool allowTemporaryDepMismatchWhenFixingBreaks,
            string reasonLabel)
        {
            var slot = slots[slotIdx];
            var candidates = await GetCandidatesForSlotAsync(slot).ConfigureAwait(false);
            if (candidates.Count == 0)
                return false;

            var origConstraints = slot.Constraints;
            var origVersionId = slot.VersionId;
            var origVersionNumber = slot.VersionNumber;

            ModVersionFile? bestCand = null;
            PooledAssetInfo? bestAsset = null;
            ModUpgradeConflictResolver.FabricJarConstraints? bestConstraints = null;
            var bestScore = int.MaxValue;

            foreach (var cand in candidates.Take(16))
            {
                if (!string.IsNullOrWhiteSpace(origVersionId) &&
                    string.Equals(cand.VersionId, origVersionId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var switchKey = $"{slotIdx}:{cand.VersionId}";
                if (triedSwitches.Contains(switchKey))
                    continue;

                var loaded = await DownloadAndReadCandidateAsync(slot, cand).ConfigureAwait(false);
                if (loaded is null)
                    continue;

                var (asset, info) = loaded.Value;
                if (!satisfiesImmediateNeed(info))
                    continue;

                // Evaluate candidate against the ENTIRE mod set.
                slot.Constraints = info;
                var nextViolations = GetCurrentViolations(effectiveLoaderVersion);
                var nextMcErrors = nextViolations.Count(v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.MinecraftVersionMismatch);
                var nextBreakErrors = nextViolations.Count(v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.ModBreaksConflict);
                var nextDepErrors = nextViolations.Count(v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.ModDependencyVersionMismatch);
                slot.Constraints = origConstraints;

                // Never introduce a new Minecraft mismatch
                if (nextMcErrors > 0 && info.Depends.TryGetValue("minecraft", out var mp) &&
                    !ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate(instance.MinecraftVersion, mp))
                    continue;

                // Weight: MC mismatch (1000) > Breaks (100) > Dep mismatch (10)
                var score = nextMcErrors * 1000 + nextBreakErrors * 100 + nextDepErrors * 10;
                var totalNext = nextMcErrors + nextBreakErrors + nextDepErrors;

                // Accept if strictly fewer violations OR if fixing a Breaks conflict with 0 remaining breaks (so next pass aligns add-ons like Sodium Extra)
                var acceptable = totalNext < currentHardViolations ||
                                 (allowTemporaryDepMismatchWhenFixingBreaks && nextBreakErrors == 0 && nextMcErrors == 0);

                if (acceptable && score < bestScore)
                {
                    bestScore = score;
                    bestCand = cand;
                    bestAsset = asset;
                    bestConstraints = info;
                    if (score == 0)
                        break;
                }
            }

            if (bestCand is null || bestAsset is null || bestConstraints is null)
                return false;

            if (!string.IsNullOrWhiteSpace(origVersionId))
                triedSwitches.Add($"{slotIdx}:{origVersionId}");
            triedSwitches.Add($"{slotIdx}:{bestCand.VersionId}");
            slot.Constraints = bestConstraints;
            slot.VersionId = bestCand.VersionId;
            slot.VersionNumber = bestCand.VersionNumber;
            slot.NewVersion = bestCand;
            slot.NewAsset = bestAsset;
            slot.Modified = true;
            changes.Add($"{slot.DisplayName}: подобрана совместимая версия {bestCand.VersionNumber} ({reasonLabel}).");
            return true;
        }

        // Iterative fixed-point two-way solver (up to 16 passes)
        for (var pass = 0; pass < 16; pass++)
        {
            ct.ThrowIfCancellationRequested();
            var violations = GetCurrentViolations(effectiveLoaderVersion);
            if (violations.Count == 0)
                break;

            // Handle Fabric Loader version mismatch first (just switch loader to Latest stable by clearing pinned old version)
            var loaderErr = violations.FirstOrDefault(v => v.Kind == ModUpgradeConflictResolver.FabricViolationKind.LoaderVersionMismatch);
            if (loaderErr is not null && !string.IsNullOrWhiteSpace(effectiveLoaderVersion))
            {
                changes.Add($"{instance.LoaderType} обновлён с {effectiveLoaderVersion} на актуальную стабильную версию (требует {slots[loaderErr.SourceIndex].DisplayName}: {string.Join(" || ", loaderErr.Predicates)}).");
                effectiveLoaderVersion = null;
                instance.LoaderVersion = null;
                loaderAdjusted = true;
                continue;
            }

            var hardViolations = violations.Where(v => v.Kind != ModUpgradeConflictResolver.FabricViolationKind.LoaderVersionMismatch).ToList();
            if (hardViolations.Count == 0)
                break;

            var currentHardCount = hardViolations.Count;

            // Pick highest-priority violation: Minecraft mismatch -> Breaks -> Dependency mismatch
            var v = hardViolations.FirstOrDefault(x => x.Kind == ModUpgradeConflictResolver.FabricViolationKind.MinecraftVersionMismatch)
                    ?? hardViolations.FirstOrDefault(x => x.Kind == ModUpgradeConflictResolver.FabricViolationKind.ModBreaksConflict)
                    ?? hardViolations[0];

            var resolvedStep = false;

            if (v.Kind == ModUpgradeConflictResolver.FabricViolationKind.MinecraftVersionMismatch)
            {
                var src = slots[v.SourceIndex];
                statusProgress?.Report($"Подбор версии {src.DisplayName} для MC {instance.MinecraftVersion}...");
                resolvedStep = await TrySwitchSlotToResolveAsync(
                    v.SourceIndex,
                    info => !info.Depends.TryGetValue("minecraft", out var mp) ||
                            ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate(instance.MinecraftVersion, mp),
                    currentHardCount,
                    allowTemporaryDepMismatchWhenFixingBreaks: false,
                    $"совместимость с MC {instance.MinecraftVersion}").ConfigureAwait(false);

                if (!resolvedStep && autoDisableUnresolvable)
                {
                    src.IsDisabled = true;
                    changes.Add($"{src.DisplayName}: отключён (.jar.disabled) — нет сборки под MC {instance.MinecraftVersion}.");
                    resolvedStep = true;
                }
            }
            else if (v.Kind == ModUpgradeConflictResolver.FabricViolationKind.ModBreaksConflict && v.TargetIndex >= 0)
            {
                var src = slots[v.SourceIndex];
                var dst = slots[v.TargetIndex];
                statusProgress?.Report($"Разрешение конфликта {src.DisplayName} ↔ {dst.DisplayName}...");

                // Try upgrading/switching target (e.g. newer Iris that Sodium doesn't break)
                resolvedStep = await TrySwitchSlotToResolveAsync(
                    v.TargetIndex,
                    info => !ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate(info.Version, v.Predicates),
                    currentHardCount,
                    allowTemporaryDepMismatchWhenFixingBreaks: true,
                    $"совместимость с {src.DisplayName}").ConfigureAwait(false);

                // If target has no compatible version (e.g. Iris 1.11.4 is latest on MC 26.2), step source (Sodium 0.9.4 -> 0.9.2) to a build that does NOT break target.
                if (!resolvedStep)
                {
                    resolvedStep = await TrySwitchSlotToResolveAsync(
                        v.SourceIndex,
                        info => !info.Breaks.TryGetValue(v.TargetModId, out var bp) ||
                                !ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate(v.ActualVersion, bp),
                        currentHardCount,
                        allowTemporaryDepMismatchWhenFixingBreaks: true,
                        $"совместимость с {dst.DisplayName}").ConfigureAwait(false);
                }

                // If structurally incompatible (e.g. Sodium 0.6+ vs Indium), disable the lower-priority mod
                if (!resolvedStep && autoDisableUnresolvable)
                {
                    var srcPrio = ModUpgradeConflictResolver.GetModKeepPriority(src.Constraints?.ModId);
                    var dstPrio = ModUpgradeConflictResolver.GetModKeepPriority(dst.Constraints?.ModId);
                    var disableIdx = dstPrio <= srcPrio ? v.TargetIndex : v.SourceIndex;
                    var keptIdx = disableIdx == v.TargetIndex ? v.SourceIndex : v.TargetIndex;
                    slots[disableIdx].IsDisabled = true;
                    changes.Add($"{slots[disableIdx].DisplayName}: отключён (.jar.disabled) из-за несовместимости с {slots[keptIdx].DisplayName}.");
                    resolvedStep = true;
                }
            }
            else if (v.Kind == ModUpgradeConflictResolver.FabricViolationKind.ModDependencyVersionMismatch && v.TargetIndex >= 0)
            {
                var src = slots[v.SourceIndex];
                var dst = slots[v.TargetIndex];
                statusProgress?.Report($"Выравнивание версий {src.DisplayName} ↔ {dst.DisplayName}...");

                // Try adjusting Target (e.g. Sodium 0.9.3 -> 0.9.4 on MC 26.3, which satisfies both Iris >=0.9.3- and Sodium Extra =0.9.4.)
                resolvedStep = await TrySwitchSlotToResolveAsync(
                    v.TargetIndex,
                    info => ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate(info.Version, v.Predicates),
                    currentHardCount,
                    allowTemporaryDepMismatchWhenFixingBreaks: false,
                    $"требуется для {src.DisplayName}").ConfigureAwait(false);

                // If Target cannot move without breaking another mod (e.g. Sodium pinned to 0.9.2 for Iris on MC 26.2), adjust Source (Sodium Extra 0.9.6 -> 0.9.5).
                if (!resolvedStep)
                {
                    resolvedStep = await TrySwitchSlotToResolveAsync(
                        v.SourceIndex,
                        info => !info.Depends.TryGetValue(v.TargetModId, out var dp) ||
                                ModUpgradeConflictResolver.SatisfiesFabricVersionPredicate(v.ActualVersion, dp),
                        currentHardCount,
                        allowTemporaryDepMismatchWhenFixingBreaks: false,
                        $"совместимость с {dst.DisplayName} {v.ActualVersion}").ConfigureAwait(false);
                }

                // If neither side has a compatible build, disable the dependent add-on
                if (!resolvedStep && autoDisableUnresolvable)
                {
                    src.IsDisabled = true;
                    changes.Add($"{src.DisplayName}: отключён (.jar.disabled) — требует {v.TargetModId} ({string.Join(" || ", v.Predicates)}), установлена {v.ActualVersion}.");
                    resolvedStep = true;
                }
            }

            if (!resolvedStep)
                break;
        }

        // Persist all resolved file replacements & disables onto disk + SQLite
        var fixedCount = 0;
        var disabledCount = 0;

        foreach (var slot in slots)
        {
            ct.ThrowIfCancellationRequested();
            if (slot.IsDisabled)
            {
                if (File.Exists(slot.FullPath) && !slot.FullPath.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
                {
                    var dst = slot.FullPath + ".disabled";
                    try
                    {
                        File.Move(slot.FullPath, dst, overwrite: true);
                        await _modRepository.DeleteByFileNameAsync(instance.Id, slot.FileName, ct).ConfigureAwait(false);
                        await _modRepository.UpsertAsync(new ModItem
                        {
                            InstanceId = instance.Id,
                            FileName = Path.GetFileName(dst),
                            IsEnabled = false,
                            DisplayName = slot.DisplayName,
                            VersionNumber = slot.VersionNumber,
                            ContentType = ModContentType.Mod,
                            Platform = slot.Platform,
                            ProjectId = slot.ProjectId,
                            VersionId = slot.VersionId,
                            IconUrl = slot.IconUrl,
                            InstalledAt = DateTimeOffset.UtcNow
                        }, ct).ConfigureAwait(false);
                        disabledCount++;
                    }
                    catch (Exception ex)
                    {
                        remainingWarnings.Add($"Не удалось отключить {slot.DisplayName}: {ex.Message}");
                    }
                }
                continue;
            }

            if (slot.Modified && slot.NewVersion is { } newVer && slot.NewAsset is { } newAsset)
            {
                var safeNewFileName = SanitizeContentFileName(newVer.FileName);
                var newDestPath = Path.Combine(modsDir, safeNewFileName);
                _fileLink.LinkOrCopy(newAsset.PoolPath, newDestPath);

                if (!string.Equals(Path.GetFullPath(slot.FullPath), Path.GetFullPath(newDestPath), StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(slot.FullPath))
                {
                    try { File.Delete(slot.FullPath); } catch { /* ignore */ }
                }

                await _modRepository.DeleteByFileNameAsync(instance.Id, slot.FileName, ct).ConfigureAwait(false);
                await _modRepository.UpsertAsync(new ModItem
                {
                    InstanceId = instance.Id,
                    FileName = safeNewFileName,
                    IsEnabled = true,
                    DisplayName = slot.DisplayName,
                    VersionNumber = newVer.VersionNumber,
                    ContentType = ModContentType.Mod,
                    Platform = slot.Platform,
                    ProjectId = slot.ProjectId,
                    VersionId = newVer.VersionId,
                    IconUrl = slot.IconUrl,
                    Sha1 = newAsset.Sha1,
                    Sha512 = newAsset.Sha512,
                    Murmur2 = newAsset.Murmur2,
                    Dependencies = newVer.Dependencies.ToList(),
                    InstalledAt = DateTimeOffset.UtcNow
                }, ct).ConfigureAwait(false);
                fixedCount++;
            }
        }

        if (loaderAdjusted)
            await _instanceRepository.UpsertInstanceAsync(instance, ct).ConfigureAwait(false);

        if (fixedCount > 0 || disabledCount > 0 || loaderAdjusted)
            await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);

        // Report any remaining unresolved violations clearly
        foreach (var rem in GetCurrentViolations(effectiveLoaderVersion))
        {
            var srcName = slots[rem.SourceIndex].DisplayName;
            var msg = rem.Kind switch
            {
                ModUpgradeConflictResolver.FabricViolationKind.MinecraftVersionMismatch =>
                    $"Конфликт MC: {srcName} требует minecraft {string.Join(" || ", rem.Predicates)}, сборка на {instance.MinecraftVersion}.",
                ModUpgradeConflictResolver.FabricViolationKind.ModBreaksConflict when rem.TargetIndex >= 0 =>
                    $"Конфликт: {srcName} несовместим с {slots[rem.TargetIndex].DisplayName} ({rem.ActualVersion}).",
                ModUpgradeConflictResolver.FabricViolationKind.ModDependencyVersionMismatch when rem.TargetIndex >= 0 =>
                    $"Зависимость: {srcName} требует {rem.TargetModId} {string.Join(" || ", rem.Predicates)}, установлена {rem.ActualVersion}.",
                _ => $"Предупреждение совместимости: {srcName} ({rem.TargetModId})."
            };
            if (!remainingWarnings.Contains(msg, StringComparer.Ordinal))
                remainingWarnings.Add(msg);
        }

        return new ModCompatibilityFixResult(issuesFound, fixedCount, disabledCount, loaderAdjusted, changes, remainingWarnings);
    }

    public async Task<string?> GetCachedContentIconPathAsync(string? iconUrl, string cacheKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(iconUrl))
            return null;

        Directory.CreateDirectory(_pathService.ContentIconsCacheDirectory);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{cacheKey}|{iconUrl}"))).ToLowerInvariant()[..20];
        var cachedPath = Path.Combine(_pathService.ContentIconsCacheDirectory, $"{hash}.png");

        if (File.Exists(cachedPath) && new FileInfo(cachedPath).Length > 0)
            return cachedPath;

        var sharedTask = _iconDownloadTasks.GetOrAdd(cachedPath, _ => DownloadIconInternalAsync(iconUrl, cachedPath));
        return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<string?> DownloadIconInternalAsync(string iconUrl, string cachedPath)
    {
        var tmp = cachedPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using var client = _httpFactory.CreateClient("Wyden-ContentIcons");
            client.Timeout = TimeSpan.FromSeconds(12);
            var bytes = await client.GetByteArrayAsync(iconUrl).ConfigureAwait(false);
            if (bytes.Length == 0)
                return null;

            await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
            File.Move(tmp, cachedPath, overwrite: true);
            return cachedPath;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { /* ignore */ }
            }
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

            // Always honor explicit Modrinth pinned version_id (e.g. Iris Shaders -> exact compatible Sodium build)
            if (!string.IsNullOrWhiteSpace(dep.VersionId) && platform == ModPlatform.Modrinth)
            {
                var exact = await _modrinth.GetVersionByIdAsync(dep.VersionId, ct).ConfigureAwait(false);
                if (exact is not null)
                {
                    if (string.IsNullOrWhiteSpace(depProjId))
                        depProjId = exact.ProjectId;

                    if (exact.GameVersions.Contains(targetInstance.MinecraftVersion, StringComparer.OrdinalIgnoreCase) &&
                        IsFileLoaderCompatible(targetInstance.LoaderType, exact.Loaders))
                    {
                        pinnedVersion = exact;
                    }
                }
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
                depVersion = ModUpgradeConflictResolver.OrderCandidatesForUpgrade(vers).FirstOrDefault();
            }

            if (depVersion is null)
                continue;

            if (!depProject.AllowDistribution || !depVersion.AllowDistribution || string.IsNullOrWhiteSpace(depVersion.DownloadUrl))
            {
                var mirror = await TryResolveModrinthMirrorBySha1Async(depVersion, statusProgress, ct).ConfigureAwait(false);
                if (mirror is not null)
                {
                    depVersion = mirror;
                }
                else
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
            }

            statusProgress?.Report($"Установка зависимости «{depProject.Title}»...");
            try
            {
                await DownloadAndLinkContentFileAsync(targetInstance, depProject, depVersion, null, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (platform == ModPlatform.CurseForge && ex.StatusCode == HttpStatusCode.Forbidden)
            {
                var mirror = await TryResolveModrinthMirrorBySha1Async(depVersion, statusProgress, ct).ConfigureAwait(false);
                if (mirror is not null)
                {
                    await DownloadAndLinkContentFileAsync(targetInstance, depProject, mirror, null, ct).ConfigureAwait(false);
                }
                else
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

    private async Task<ModVersionFile?> TryResolveModrinthMirrorBySha1Async(
        ModVersionFile version,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        if (version.Platform != ModPlatform.CurseForge || string.IsNullOrWhiteSpace(version.Sha1))
            return null;

        statusProgress?.Report($"Поиск зеркала «{version.FileName}» на Modrinth...");
        var mirror = await _modrinth.LookupVersionBySha1Async(version.Sha1, ct).ConfigureAwait(false);
        if (mirror is null || string.IsNullOrWhiteSpace(mirror.DownloadUrl))
            return null;

        return version with
        {
            DownloadUrl = mirror.DownloadUrl,
            Sha512 = mirror.Sha512 ?? version.Sha512,
            AllowDistribution = true
        };
    }

    private static bool IsCurseForgeDownloadHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        return uri.Host.EndsWith("curseforge.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.EndsWith("forgecdn.net", StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeContentFileName(string? fileName)
    {
        var normalized = (fileName ?? string.Empty).Replace('\\', '/');
        var name = Path.GetFileName(normalized).Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
            throw new InvalidDataException($"Недопустимое имя файла контента: '{fileName}'.");
        return name;
    }

    private async Task DownloadAndLinkContentFileAsync(
        Instance targetInstance,
        ModSearchHit project,
        ModVersionFile version,
        string? targetSubDirectory,
        CancellationToken ct)
    {
        var safeFileName = SanitizeContentFileName(version.FileName);
        var headers = project.Platform == ModPlatform.CurseForge && IsCurseForgeDownloadHost(version.DownloadUrl)
            ? _curseForge.GetDownloadHeaders()
            : null;
        var pooled = await _assetPool.EnsureDownloadedToPoolAsync(
            version.DownloadUrl!,
            version.Sha512,
            version.Sha1,
            safeFileName,
            headers,
            null,
            ct).ConfigureAwait(false);

        var targetDir = GetContentSubDirectory(targetInstance, project.ContentType, targetSubDirectory);
        Directory.CreateDirectory(targetDir);
        var destPath = Path.Combine(targetDir, safeFileName);
        _fileLink.LinkOrCopy(pooled.PoolPath, destPath);

        await _modRepository.UpsertAsync(new ModItem
        {
            InstanceId = targetInstance.Id,
            FileName = safeFileName,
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

            if (depsEl.TryGetProperty("quilt-loader", out var ql) && !string.IsNullOrWhiteSpace(ql.GetString()))
            {
                loaderType = ModLoaderType.Quilt;
                loaderVersion = ql.GetString();
            }
            else if (depsEl.TryGetProperty("fabric-loader", out var fl) && !string.IsNullOrWhiteSpace(fl.GetString()))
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

        // Parse & download all client files via shared pool + hardlinks (respecting Zip Slip.)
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

    private static bool IsFileLoaderCompatible(ModLoaderType targetLoader, IReadOnlyList<ModLoaderType> fileLoaders) =>
        targetLoader == ModLoaderType.Vanilla ||
        fileLoaders.Count == 0 ||
        fileLoaders.Contains(targetLoader) ||
        (targetLoader == ModLoaderType.Quilt && fileLoaders.Contains(ModLoaderType.Fabric));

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
                var primaryEl = mlArr[0];
                foreach (var ml in mlArr.EnumerateArray())
                {
                    if (ml.TryGetProperty("primary", out var prim) && prim.ValueKind == JsonValueKind.True)
                    {
                        primaryEl = ml;
                        break;
                    }
                }

                var primaryLoaderId = primaryEl.TryGetProperty("id", out var lid) ? lid.GetString() ?? string.Empty : string.Empty;
                if (primaryLoaderId.StartsWith("quilt-", StringComparison.OrdinalIgnoreCase))
                {
                    loaderType = ModLoaderType.Quilt;
                    loaderVersion = primaryLoaderId["quilt-".Length..];
                }
                else if (primaryLoaderId.StartsWith("fabric-", StringComparison.OrdinalIgnoreCase))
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
                    var mirror = await TryResolveModrinthMirrorBySha1Async(fileInfo, statusProgress, token).ConfigureAwait(false);
                    if (mirror is not null)
                    {
                        fileInfo = mirror;
                    }
                    else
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
                }

                try
                {
                    var safeName = SanitizeContentFileName(fileInfo.FileName);
                    var reqHeaders = IsCurseForgeDownloadHost(fileInfo.DownloadUrl) ? headers : null;
                    var pooled = await _assetPool.EnsureDownloadedToPoolAsync(
                        fileInfo.DownloadUrl!,
                        fileInfo.Sha512,
                        fileInfo.Sha1,
                        safeName,
                        reqHeaders,
                        null,
                        token).ConfigureAwait(false);

                    var dest = Path.Combine(gameDir, "mods", safeName);
                    _fileLink.LinkOrCopy(pooled.PoolPath, dest);
                    var done = Interlocked.Increment(ref completed);
                    statusProgress?.Report($"Модпак «{packName}»: моды {done}/{filePairs.Count}...");
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
                {
                    var mirror = await TryResolveModrinthMirrorBySha1Async(fileInfo, statusProgress, token).ConfigureAwait(false);
                    if (mirror is not null)
                    {
                        var safeMirrorName = SanitizeContentFileName(mirror.FileName);
                        var pooled = await _assetPool.EnsureDownloadedToPoolAsync(
                            mirror.DownloadUrl!,
                            mirror.Sha512,
                            mirror.Sha1,
                            safeMirrorName,
                            null,
                            null,
                            token).ConfigureAwait(false);
                        var dest = Path.Combine(gameDir, "mods", safeMirrorName);
                        _fileLink.LinkOrCopy(pooled.PoolPath, dest);
                        var done = Interlocked.Increment(ref completed);
                        statusProgress?.Report($"Модпак «{packName}»: моды {done}/{filePairs.Count}...");
                    }
                    else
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
        using var providerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        providerCts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            return await client.SearchAsync(query, providerCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ModSearchResult([], 0, $"{client.Platform}: превышено время ожидания ответа");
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
