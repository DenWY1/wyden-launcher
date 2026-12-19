namespace Wyden.Core.Interfaces;

public sealed record LauncherUpdateInfo(
    bool IsUpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string? DownloadUrl,
    string? Sha256,
    string? ReleaseNotesUrl,
    bool IsReachable = true,
    string? ErrorMessage = null);

public interface IUpdateCheckService
{
    Task<LauncherUpdateInfo> CheckForUpdatesAsync(string currentVersion, CancellationToken ct = default);

    Task<string> DownloadAndVerifyUpdateAsync(
        LauncherUpdateInfo update,
        IProgress<double>? progress = null,
        CancellationToken ct = default);
}
