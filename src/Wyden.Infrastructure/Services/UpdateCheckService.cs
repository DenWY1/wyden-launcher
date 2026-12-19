using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Services;

/// <summary>
/// Checks wydenmc.net/releases/latest.json for newer Wyden Launcher builds.
/// Fails silently/gracefully when offline or before the release server is live.
/// </summary>
public sealed class UpdateCheckService : IUpdateCheckService
{
    public const string DefaultManifestUrl = "https://wydenmc.net/releases/latest.json";
    public const string ReleasesPageUrl = "https://wydenmc.net";

    private readonly IHttpClientFactoryService _httpFactory;

    public UpdateCheckService(IHttpClientFactoryService httpFactory)
    {
        _httpFactory = httpFactory;
    }

    public async Task<LauncherUpdateInfo> CheckForUpdatesAsync(string currentVersion, CancellationToken ct = default)
    {
        try
        {
            using var client = _httpFactory.CreateClient("Wyden-Updater");
            client.Timeout = TimeSpan.FromSeconds(8);

            using var resp = await client.GetAsync(DefaultManifestUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new LauncherUpdateInfo(
                    IsUpdateAvailable: false,
                    CurrentVersion: currentVersion,
                    LatestVersion: currentVersion,
                    DownloadUrl: null,
                    Sha256: null,
                    ReleaseNotesUrl: ReleasesPageUrl,
                    IsReachable: false,
                    ErrorMessage: $"HTTP {(int)resp.StatusCode}");
            }

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var latest = root.TryGetProperty("version", out var vp) && vp.ValueKind == JsonValueKind.String
                ? vp.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(latest))
                latest = currentVersion;

            var installerUrl = root.TryGetProperty("installerUrl", out var ip) && ip.ValueKind == JsonValueKind.String
                ? ip.GetString()?.Trim()
                : null;
            var installerSha256 = root.TryGetProperty("installerSha256", out var isp) && isp.ValueKind == JsonValueKind.String
                ? isp.GetString()?.Trim()
                : null;
            var zipDownloadUrl = root.TryGetProperty("downloadUrl", out var dp) && dp.ValueKind == JsonValueKind.String
                ? dp.GetString()?.Trim()
                : null;
            var zipSha256 = root.TryGetProperty("sha256", out var sp) && sp.ValueKind == JsonValueKind.String
                ? sp.GetString()?.Trim()
                : null;
            var downloadUrl = !string.IsNullOrWhiteSpace(installerUrl) ? installerUrl : zipDownloadUrl;
            var sha256 = !string.IsNullOrWhiteSpace(installerUrl) && !string.IsNullOrWhiteSpace(installerSha256)
                ? installerSha256
                : zipSha256;
            var notesUrl = root.TryGetProperty("releaseNotesUrl", out var np) && np.ValueKind == JsonValueKind.String
                ? np.GetString()?.Trim()
                : ReleasesPageUrl;

            var isNewer = SemanticVersionComparer.IsNewer(latest, currentVersion);
            return new LauncherUpdateInfo(
                IsUpdateAvailable: isNewer,
                CurrentVersion: currentVersion,
                LatestVersion: latest,
                DownloadUrl: downloadUrl,
                Sha256: sha256,
                ReleaseNotesUrl: notesUrl,
                IsReachable: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new LauncherUpdateInfo(
                IsUpdateAvailable: false,
                CurrentVersion: currentVersion,
                LatestVersion: currentVersion,
                DownloadUrl: null,
                Sha256: null,
                ReleaseNotesUrl: ReleasesPageUrl,
                IsReachable: false,
                ErrorMessage: ex.Message);
        }
    }
}
