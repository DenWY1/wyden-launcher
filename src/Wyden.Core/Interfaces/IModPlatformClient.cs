using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public enum ModEnvironmentFilter
{
    Any,
    Client,
    Server,
    ClientAndServer
}

public sealed record ModSearchQuery(
    string Query,
    ModContentType ContentType = ModContentType.Mod,
    string? MinecraftVersion = null,
    ModLoaderType? LoaderType = null,
    string? Category = null,
    string SortBy = "relevance",
    int Offset = 0,
    int Limit = 25,
    ModEnvironmentFilter Environment = ModEnvironmentFilter.Any,
    bool OpenSourceOnly = false,
    IReadOnlyList<string>? PluginLoaders = null);

public sealed record ModSearchHit(
    ModPlatform Platform,
    string ProjectId,
    string Slug,
    string Title,
    string Summary,
    string? IconUrl,
    long Downloads,
    IReadOnlyList<string> Categories,
    ModContentType ContentType = ModContentType.Mod,
    string? Author = null,
    string? ProjectUrl = null,
    bool AllowDistribution = true);

public sealed record ModSearchResult(
    IReadOnlyList<ModSearchHit> Hits,
    int TotalHits,
    string? WarningMessage = null);

public sealed record ModVersionFile(
    ModPlatform Platform,
    string ProjectId,
    string VersionId,
    string VersionNumber,
    string DisplayName,
    string FileName,
    string? DownloadUrl,
    long FileSize,
    string? Sha1,
    string? Sha512,
    IReadOnlyList<string> GameVersions,
    IReadOnlyList<ModLoaderType> Loaders,
    IReadOnlyList<ModDependencyRef> Dependencies,
    DateTimeOffset PublishedAt,
    bool AllowDistribution = true,
    string? ManualDownloadPageUrl = null,
    string VersionType = "release");

public sealed record IdentifiedRemoteContent(
    ModPlatform Platform,
    string ProjectId,
    string VersionId,
    string DisplayName,
    string? VersionNumber,
    string? IconUrl,
    string? ProjectUrl,
    IReadOnlyList<ModDependencyRef> Dependencies);

public sealed record ModUpdateCandidate(
    ModPlatform Platform,
    string InstalledFileName,
    string InstalledFullPath,
    string ProjectId,
    string DisplayName,
    string? CurrentVersionNumber,
    ModVersionFile LatestVersion,
    string? IconUrl,
    ModContentType ContentType = ModContentType.Mod);

public enum InstanceUpgradeItemAction
{
    Upgrade = 0,
    KeepCompatible = 1,
    InstallDependency = 2,
    DisableIncompatible = 3,
    ManualBlocked = 4,
    KeepLocalUnknown = 5
}

public sealed record InstanceUpgradePlanItem(
    ModContentType ContentType,
    ModPlatform Platform,
    string? ProjectId,
    string DisplayName,
    string InstalledFileName,
    string? InstalledFullPath,
    string? CurrentVersionNumber,
    ModVersionFile? TargetVersion,
    InstanceUpgradeItemAction Action,
    string Reason,
    string? IconUrl = null);

public sealed record InstanceUpgradePlan(
    string SourceMinecraftVersion,
    ModLoaderType SourceLoaderType,
    string TargetMinecraftVersion,
    ModLoaderType TargetLoaderType,
    string? TargetLoaderVersion,
    IReadOnlyList<InstanceUpgradePlanItem> Items,
    IReadOnlyList<string> ConflictResolutions);

public sealed record InstanceUpgradeResult(
    int UpgradedCount,
    int InstalledDependenciesCount,
    int DisabledCount,
    int SkippedCount,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<BlockedCurseForgeDownload> BlockedDownloads);

public sealed record ModCompatibilityFixResult(
    int IssuesFound,
    int FixedModsCount,
    int DisabledModsCount,
    bool LoaderVersionAdjusted,
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> RemainingWarnings);

public sealed record BlockedCurseForgeDownload(
    string ProjectId,
    string ProjectTitle,
    string FileName,
    string BrowserDownloadUrl,
    ModContentType ContentType,
    string? IconUrl,
    string VersionId,
    string VersionNumber,
    IReadOnlyList<ModDependencyRef> Dependencies);

public sealed record ContentInstallResult(
    bool Succeeded,
    string InstalledFileName,
    IReadOnlyList<string> InstalledDependencyNames,
    IReadOnlyList<ModSearchHit> OptionalDependencies,
    IReadOnlyList<BlockedCurseForgeDownload> BlockedDownloads,
    string? Message = null);

public sealed record ServerContentInstallResult(
    bool Succeeded,
    string InstalledFileName,
    IReadOnlyList<string> InstalledDependencyNames,
    string? ManualDownloadUrl = null,
    string? Message = null);

public sealed record ModpackInstallResult(
    Instance CreatedInstance,
    int InstalledFilesCount,
    IReadOnlyList<BlockedCurseForgeDownload> BlockedDownloads);

public sealed record CurseForgeKeyDiagnosticResult(
    bool SearchSucceeded,
    bool GamesSucceeded,
    int GamesStatusCode,
    int SearchStatusCode,
    int KeyLength,
    bool HasExpectedPrefix,
    int DollarCount,
    int SampleSearchTotalHits,
    string? ResponseSnippet,
    string Message,
    string? DiagnosticLogPath);

public interface IModPlatformClient
{
    ModPlatform Platform { get; }
    bool IsConfigured { get; }

    Task<ModSearchResult> SearchAsync(ModSearchQuery query, CancellationToken ct = default);
    Task<ModSearchHit?> GetProjectAsync(string projectId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, ModSearchHit>> GetProjectsBatchAsync(IEnumerable<string> projectIds, CancellationToken ct = default);
    Task<IReadOnlyList<ModVersionFile>> GetVersionsAsync(
        string projectId,
        string? minecraftVersion,
        ModLoaderType? loaderType,
        ModContentType contentType = ModContentType.Mod,
        CancellationToken ct = default,
        IReadOnlyList<string>? pluginLoaders = null);
}

/// <summary>
/// Единый каталог контента (Modrinth + CurseForge), автоподгрузка зависимостей,
/// пул+hardlink установка, распознавание по хешам и обновление в один клик.
/// </summary>
public interface IContentCatalogService
{
    bool IsCurseForgeConfigured { get; }

    Task<ModSearchResult> SearchAsync(
        ModPlatform? platformFilter,
        ModSearchQuery query,
        CancellationToken ct = default);

    Task<IReadOnlyList<ModVersionFile>> GetVersionsAsync(
        ModPlatform platform,
        string projectId,
        string? minecraftVersion,
        ModLoaderType? loaderType,
        ModContentType contentType = ModContentType.Mod,
        CancellationToken ct = default,
        IReadOnlyList<string>? pluginLoaders = null);

    Task<ContentInstallResult> InstallContentAsync(
        Instance targetInstance,
        ModSearchHit project,
        ModVersionFile? specificVersion = null,
        IProgress<string>? statusProgress = null,
        string? targetSubDirectory = null,
        CancellationToken ct = default);

    Task<ServerContentInstallResult> InstallServerContentAsync(
        ModSearchHit project,
        string targetDirectory,
        string minecraftVersion,
        ModLoaderType? loaderType,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? pluginLoaders = null);

    Task<ModpackInstallResult> InstallModpackAsync(
        ModSearchHit modpackProject,
        ModVersionFile? specificVersion = null,
        string? customInstanceName = null,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default);

    Task<ContentInstallResult> CompleteManualCurseForgeImportAsync(
        Instance targetInstance,
        BlockedCurseForgeDownload blockedItem,
        string localDownloadedFilePath,
        string? targetSubDirectory = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<ModUpdateCandidate>> CheckUpdatesAndEnrichIconsAsync(
        Instance instance,
        CancellationToken ct = default);

    Task<int> ApplyUpdatesAsync(
        Instance instance,
        IReadOnlyList<ModUpdateCandidate> updates,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default);

    Task<InstanceUpgradePlan> PlanInstanceUpgradeAsync(
        Instance instance,
        string targetMinecraftVersion,
        ModLoaderType targetLoaderType,
        string? targetLoaderVersion,
        bool includeResourceAndShaderPacks = true,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default);

    Task<InstanceUpgradeResult> ExecuteInstanceUpgradeAsync(
        Instance instance,
        InstanceUpgradePlan plan,
        bool autoDisableIncompatible = true,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default);

    Task<ModCompatibilityFixResult> VerifyAndFixModCompatibilityAsync(
        Instance instance,
        bool autoDisableUnresolvable = true,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default);

    Task<string?> GetCachedContentIconPathAsync(string? iconUrl, string cacheKey, CancellationToken ct = default);

    Task<CurseForgeKeyDiagnosticResult> VerifyCurseForgeKeyAsync(string? rawKey, CancellationToken ct = default);
}
