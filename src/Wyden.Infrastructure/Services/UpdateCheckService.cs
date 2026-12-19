using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Services;

/// <summary>
/// Checks wydenmc.net/releases/latest.json with automatic fallback to GitHub Releases (DenWY1/wyden-launcher),
/// and supports streaming download + SHA-256 verification of the Windows installer.
/// </summary>
public sealed partial class UpdateCheckService : IUpdateCheckService
{
    public const string DefaultManifestUrl = "https://wydenmc.net/releases/latest.json";
    public const string GitHubReleasesApiUrl = "https://api.github.com/repos/DenWY1/wyden-launcher/releases?per_page=10";
    public const string ReleasesPageUrl = "https://github.com/DenWY1/wyden-launcher/releases";

    private static readonly string[] TrustedUpdateHostSuffixes =
    [
        "github.com",
        "githubusercontent.com",
        "wydenmc.net",
        "wydenmc.github.io"
    ];

    private readonly IHttpClientFactoryService _httpFactory;
    private readonly IPathService _pathService;

    public UpdateCheckService(IHttpClientFactoryService httpFactory, IPathService pathService)
    {
        _httpFactory = httpFactory;
        _pathService = pathService;
    }

    public async Task<LauncherUpdateInfo> CheckForUpdatesAsync(string currentVersion, CancellationToken ct = default)
    {
        // 1. Primary: wydenmc.net manifest (fast timeout so offline/unpurchased domain falls back quickly)
        var primary = await TryCheckPrimaryManifestAsync(currentVersion, ct).ConfigureAwait(false);
        if (primary is not null)
            return primary;

        // 2. Fallback: GitHub Releases API (supports both stable releases and beta pre-releases)
        var github = await TryCheckGitHubReleasesAsync(currentVersion, ct).ConfigureAwait(false);
        if (github is not null)
            return github;

        return new LauncherUpdateInfo(
            IsUpdateAvailable: false,
            CurrentVersion: currentVersion,
            LatestVersion: currentVersion,
            DownloadUrl: null,
            Sha256: null,
            ReleaseNotesUrl: ReleasesPageUrl,
            IsReachable: false,
            ErrorMessage: "Update servers unreachable.");
    }

    public async Task<string> DownloadAndVerifyUpdateAsync(
        LauncherUpdateInfo update,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
            throw new InvalidOperationException("Ссылка для скачивания обновления отсутствует.");

        if (!Uri.TryCreate(update.DownloadUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !IsTrustedHost(uri.Host))
        {
            throw new InvalidOperationException($"Недоверенный URL обновления: {update.DownloadUrl}");
        }

        var rawFileName = Path.GetFileName(uri.LocalPath);
        if (string.IsNullOrWhiteSpace(rawFileName))
            rawFileName = $"WydenSetup-{update.LatestVersion}-win-x64.exe";

        var safeName = string.Concat(rawFileName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var updatesDir = Path.Combine(_pathService.CacheDirectory, "updates");
        Directory.CreateDirectory(updatesDir);

        var finalPath = Path.Combine(updatesDir, safeName);
        var partPath = finalPath + ".part";

        // Reuse already-downloaded verified file if checksum matches
        if (File.Exists(finalPath) && !string.IsNullOrWhiteSpace(update.Sha256))
        {
            var existingHash = await ComputeSha256HexAsync(finalPath, ct).ConfigureAwait(false);
            if (string.Equals(existingHash, update.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report(100.0);
                return finalPath;
            }
        }

        using var client = _httpFactory.CreateClient("Wyden-Updater");
        client.Timeout = TimeSpan.FromMinutes(10);

        using var resp = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
        await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buffer = new byte[81920];
            long received = 0;
            int read;
            var lastReported = -1.0;

            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                received += read;

                if (totalBytes > 0)
                {
                    var pct = Math.Clamp(received * 100.0 / totalBytes, 0.0, 99.0);
                    if (pct - lastReported >= 0.5)
                    {
                        lastReported = pct;
                        progress?.Report(pct);
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(update.Sha256))
        {
            var actualHash = await ComputeSha256HexAsync(partPath, ct).ConfigureAwait(false);
            var expectedHash = update.Sha256.Trim();
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(partPath); } catch { /* ignore */ }
                throw new InvalidDataException(
                    $"Ошибка проверки SHA-256 обновления (ожидалось {expectedHash[..Math.Min(12, expectedHash.Length)]}..., получено {actualHash[..12]}...).");
            }
        }

        File.Move(partPath, finalPath, overwrite: true);
        progress?.Report(100.0);
        return finalPath;
    }

    private async Task<LauncherUpdateInfo?> TryCheckPrimaryManifestAsync(string currentVersion, CancellationToken ct)
    {
        try
        {
            using var client = _httpFactory.CreateClient("Wyden-Updater");
            client.Timeout = TimeSpan.FromSeconds(4);

            using var resp = await client.GetAsync(DefaultManifestUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var latest = root.TryGetProperty("version", out var vp) && vp.ValueKind == JsonValueKind.String
                ? vp.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(latest))
                return null;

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
            return null;
        }
    }

    private async Task<LauncherUpdateInfo?> TryCheckGitHubReleasesAsync(string currentVersion, CancellationToken ct)
    {
        try
        {
            using var client = _httpFactory.CreateClient("Wyden-Updater");
            client.Timeout = TimeSpan.FromSeconds(10);

            using var req = new HttpRequestMessage(HttpMethod.Get, GitHubReleasesApiUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                if (rel.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
                    continue;

                var tag = rel.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
                    ? tagProp.GetString()?.Trim()
                    : null;
                if (string.IsNullOrWhiteSpace(tag))
                    continue;

                var latest = tag.TrimStart('v', 'V');
                var htmlUrl = rel.TryGetProperty("html_url", out var htmlProp) && htmlProp.ValueKind == JsonValueKind.String
                    ? htmlProp.GetString()?.Trim()
                    : ReleasesPageUrl;

                string? setupName = null;
                string? setupUrl = null;
                string? zipName = null;
                string? zipUrl = null;
                string? sumsUrl = null;

                if (rel.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assetsProp.EnumerateArray())
                    {
                        var name = asset.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String
                            ? nProp.GetString()?.Trim()
                            : null;
                        var url = asset.TryGetProperty("browser_download_url", out var uProp) && uProp.ValueKind == JsonValueKind.String
                            ? uProp.GetString()?.Trim()
                            : null;
                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                            continue;

                        if (name.StartsWith("WydenSetup-", StringComparison.OrdinalIgnoreCase) &&
                            name.EndsWith("-win-x64.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            setupName = name;
                            setupUrl = url;
                        }
                        else if (name.StartsWith("Wyden-", StringComparison.OrdinalIgnoreCase) &&
                                 name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase))
                        {
                            zipName = name;
                            zipUrl = url;
                        }
                        else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                        {
                            sumsUrl = url;
                        }
                    }
                }

                var chosenName = setupName ?? zipName;
                var chosenUrl = setupUrl ?? zipUrl;
                var isNewer = SemanticVersionComparer.IsNewer(latest, currentVersion);

                string? sha256 = null;
                if (isNewer && !string.IsNullOrWhiteSpace(chosenName) && !string.IsNullOrWhiteSpace(sumsUrl))
                {
                    sha256 = await TryFetchChecksumFromSumsAsync(client, sumsUrl, chosenName, ct).ConfigureAwait(false);
                }

                return new LauncherUpdateInfo(
                    IsUpdateAvailable: isNewer,
                    CurrentVersion: currentVersion,
                    LatestVersion: latest,
                    DownloadUrl: chosenUrl ?? htmlUrl,
                    Sha256: sha256,
                    ReleaseNotesUrl: htmlUrl ?? ReleasesPageUrl,
                    IsReachable: true);
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<string?> TryFetchChecksumFromSumsAsync(
        HttpClient client,
        string sumsUrl,
        string fileName,
        CancellationToken ct)
    {
        try
        {
            using var resp = await client.GetAsync(sumsUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var m = ChecksumLineRegex().Match(line);
                if (m.Success && string.Equals(m.Groups[2].Value.Trim(), fileName, StringComparison.OrdinalIgnoreCase))
                    return m.Groups[1].Value.ToLowerInvariant();
            }
        }
        catch
        {
            // Optional checksum fetch failure
        }

        return null;
    }

    private static bool IsTrustedHost(string host) =>
        TrustedUpdateHostSuffixes.Any(s =>
            host.Equals(s, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + s, StringComparison.OrdinalIgnoreCase));

    private static async Task<string> ComputeSha256HexAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    [GeneratedRegex(@"^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$")]
    private static partial Regex ChecksumLineRegex();
}
