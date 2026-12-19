using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public sealed record ModLoaderVersionInfo(
    string Version,
    bool IsStable,
    string? MinecraftVersion = null,
    string? Badge = null);

public sealed record ModLoaderInstallProgress(
    string Stage,
    double Percent,
    string? Detail = null);

public sealed record ModLoaderInstallResult(
    string ProfileId,
    string VersionJsonPath,
    string ResolvedLoaderVersion);

public interface IModLoaderInstaller
{
    ModLoaderType LoaderType { get; }
    Task<IReadOnlySet<string>?> GetSupportedMinecraftVersionsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ModLoaderVersionInfo>> GetAvailableVersionsAsync(string minecraftVersion, CancellationToken ct = default);
    Task<ModLoaderInstallResult> InstallAsync(
        Instance instance,
        string? requestedLoaderVersion,
        string minecraftClientJarPath,
        string javaExecutablePath,
        IProgress<ModLoaderInstallProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken ct = default);
}

public interface IModLoaderService
{
    Task<IReadOnlySet<string>?> GetSupportedMinecraftVersionsAsync(
        ModLoaderType loaderType,
        CancellationToken ct = default);

    Task<IReadOnlyList<ModLoaderVersionInfo>> GetAvailableVersionsAsync(
        ModLoaderType loaderType,
        string minecraftVersion,
        bool includeUnstable = true,
        CancellationToken ct = default);

    Task<ModLoaderInstallResult> EnsureInstalledAsync(
        Instance instance,
        string minecraftClientJarPath,
        string javaExecutablePath,
        IProgress<ModLoaderInstallProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken ct = default);
}
