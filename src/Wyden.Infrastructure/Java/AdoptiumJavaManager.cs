using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Java;

public sealed partial class AdoptiumJavaManager : IJavaManager
{
    private readonly IHttpClientFactoryService _httpFactory;
    private readonly IPathService _pathService;
    private readonly IDownloadManager _downloadManager;
    private readonly ISettingsStore _settingsStore;
    private readonly SemaphoreSlim _installLock = new(1, 1);
    private readonly ConcurrentDictionary<int, JavaRuntime> _resolvedMajorCache = new();
    private static readonly ConcurrentDictionary<string, (long LastWriteTicks, JavaRuntime Runtime)> ProbeCache = new(StringComparer.OrdinalIgnoreCase);

    public AdoptiumJavaManager(
        IHttpClientFactoryService httpFactory,
        IPathService pathService,
        IDownloadManager downloadManager,
        ISettingsStore settingsStore)
    {
        _httpFactory = httpFactory;
        _pathService = pathService;
        _downloadManager = downloadManager;
        _settingsStore = settingsStore;
    }

    public async Task<IReadOnlyList<JavaRuntime>> GetAvailableRuntimesAsync(CancellationToken ct = default)
    {
        var result = new List<JavaRuntime>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Managed portable Java installations in launcher's JavaDirectory (Zulu & Temurin)
        if (Directory.Exists(_pathService.JavaDirectory))
        {
            foreach (var dir in Directory.EnumerateDirectories(_pathService.JavaDirectory))
            {
                var folderName = Path.GetFileName(dir);
                if (!folderName.StartsWith("temurin-", StringComparison.OrdinalIgnoreCase) &&
                    !folderName.StartsWith("zulu-", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (folderName.Contains("-tmp-", StringComparison.OrdinalIgnoreCase))
                    continue;

                var javaw = FindJavawInDirectory(dir);
                if (javaw is null || !seenPaths.Add(javaw))
                    continue;

                var probed = await ProbeJavaExecutableAsync(javaw, JavaSource.ManagedAdoptium, ct).ConfigureAwait(false);
                if (probed is not null)
                    result.Add(probed);
            }
        }

        // System installations
        var system = await ScanSystemJavaAsync(ct).ConfigureAwait(false);
        foreach (var rt in system)
        {
            if (seenPaths.Add(rt.ExecutablePath))
                result.Add(rt);
        }

        return result
            .OrderByDescending(r => r.Source == JavaSource.ManagedAdoptium)
            .ThenByDescending(r => r.MajorVersion)
            .ToList();
    }

    public async Task<IReadOnlyList<JavaRuntime>> ScanSystemJavaAsync(CancellationToken ct = default)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddCandidate(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (File.Exists(path))
            {
                candidates.Add(Path.GetFullPath(path));
                return;
            }

            var javaw = Path.Combine(path, "bin", "javaw.exe");
            if (File.Exists(javaw))
                candidates.Add(Path.GetFullPath(javaw));
        }

        TryAddCandidate(Environment.GetEnvironmentVariable("JAVA_HOME"));

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            var candidate = Path.Combine(trimmed, "javaw.exe");
            if (File.Exists(candidate))
                candidates.Add(Path.GetFullPath(candidate));
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        var searchRoots = new[]
        {
            Path.Combine(programFiles, "Eclipse Adoptium"),
            Path.Combine(programFiles, "Java"),
            Path.Combine(programFiles, "Microsoft"),
            Path.Combine(programFiles, "Zulu"),
            Path.Combine(programFiles, "BellSoft"),
            Path.Combine(programFiles, "Amazon Corretto"),
            Path.Combine(programFiles, "Semeru"),
            Path.Combine(programFiles, "SapMachine"),
            Path.Combine(programFiles, "LibericaJDK"),
            Path.Combine(userProfile, ".jdks"),
            Path.Combine(localAppData, "Programs", "Eclipse Adoptium"),
            Path.Combine(localAppData, "Programs", "AdoptOpenJDK"),
            Path.Combine(localAppData, "Programs", "Zulu")
        };

        foreach (var root in searchRoots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(root))
                    TryAddCandidate(sub);
            }
            catch
            {
                // Ignore restricted directories
            }
        }

        // Reuse Java runtimes already installed by other Minecraft launchers.
        var launcherJavaRoots = new[]
        {
            // Official Minecraft Launcher (Microsoft Store / UWP & Win32)
            Path.Combine(localAppData, "Packages", "Microsoft.4297127D64EC6_8wekyb3d8bbwe", "LocalCache", "Local", "runtime"),
            Path.Combine(programFilesX86, "Minecraft Launcher", "runtime"),
            Path.Combine(programFiles, "Minecraft Launcher", "runtime"),
            // Modrinth App
            Path.Combine(appData, "ModrinthApp", "meta", "java_versions"),
            // Prism Launcher / MultiMC
            Path.Combine(appData, "PrismLauncher", "java"),
            Path.Combine(localAppData, "Programs", "PrismLauncher", "java"),
            // CurseForge App
            Path.Combine(userProfile, "curseforge", "minecraft", "Install", "runtime"),
            // ATLauncher
            Path.Combine(appData, "ATLauncher", "runtimes"),
            // TLauncher / Legacy Launcher / .minecraft runtime
            Path.Combine(appData, ".tlauncher", "jvms"),
            Path.Combine(appData, ".minecraft", "runtime")
        };

        foreach (var root in launcherJavaRoots)
        {
            if (!Directory.Exists(root)) continue;
            FindJavawExecutablesBounded(root, maxDepth: 4, candidates);
        }

        var found = new System.Collections.Concurrent.ConcurrentBag<JavaRuntime>();
        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (exe, token) =>
            {
                var probed = await ProbeJavaExecutableAsync(exe, JavaSource.SystemDetected, token).ConfigureAwait(false);
                if (probed is not null)
                    found.Add(probed);
            }).ConfigureAwait(false);

        return found
            .OrderByDescending(j => j.MajorVersion)
            .ThenBy(j => j.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void FindJavawExecutablesBounded(string directory, int maxDepth, HashSet<string> results)
    {
        if (maxDepth < 0 || !Directory.Exists(directory))
            return;

        var direct = Path.Combine(directory, "bin", "javaw.exe");
        if (File.Exists(direct))
        {
            results.Add(Path.GetFullPath(direct));
            return; // Found a JRE/JDK root; no need to descend into its internal subdirectories
        }

        if (maxDepth == 0)
            return;

        try
        {
            foreach (var sub in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(sub);
                if (string.Equals(name, "lib", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "jmods", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "legal", StringComparison.OrdinalIgnoreCase))
                    continue;

                FindJavawExecutablesBounded(sub, maxDepth - 1, results);
            }
        }
        catch
        {
            // Ignore restricted directories
        }
    }

    public async Task<JavaRuntime> EnsureJavaMajorVersionAsync(int majorVersion, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (majorVersion <= 0)
            majorVersion = 21;

        // Instant in-memory cache hit for already-verified runtime (avoids process spawn & directory scans on warm launches)
        if (_resolvedMajorCache.TryGetValue(majorVersion, out var cachedRuntime) &&
            File.Exists(cachedRuntime.ExecutablePath))
        {
            progress?.Report(100.0);
            return cachedRuntime;
        }

        // Check all managed Java folders first (zulu-{major} and temurin-{major})
        foreach (var existingManaged in EnumerateManagedJavaCandidates(majorVersion))
        {
            var probed = await ProbeJavaExecutableAsync(existingManaged, JavaSource.ManagedAdoptium, ct).ConfigureAwait(false);
            if (probed is not null && probed.Is64Bit && probed.MajorVersion == majorVersion)
            {
                _resolvedMajorCache[majorVersion] = probed;
                progress?.Report(100.0);
                return probed;
            }
        }

        // Reuse compatible 64-bit Java already installed on this PC (system JDK/JRE or another Minecraft launcher)
        var systemRuntimes = await ScanSystemJavaAsync(ct).ConfigureAwait(false);
        var exactSystem = systemRuntimes.FirstOrDefault(r => r.Is64Bit && r.MajorVersion == majorVersion);
        if (exactSystem is not null)
        {
            _resolvedMajorCache[majorVersion] = exactSystem;
            progress?.Report(100.0);
            return exactSystem;
        }

        if (!_settingsStore.Current.AutoDownloadJava)
        {
            throw new InvalidOperationException(
                $"Требуется Java {majorVersion} (x64), но автозагрузка Java отключена в настройках. Включите автозагрузку или укажите путь к javaw.exe вручную.");
        }

        // Download and extract portable Windows x64 OpenJDK (fast Azul Zulu CDN first, Adoptium Temurin fallback)
        await _installLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Double-check after acquiring lock
            foreach (var existingManaged in EnumerateManagedJavaCandidates(majorVersion))
            {
                var probed = await ProbeJavaExecutableAsync(existingManaged, JavaSource.ManagedAdoptium, ct).ConfigureAwait(false);
                if (probed is not null && probed.Is64Bit && probed.MajorVersion == majorVersion)
                {
                    _resolvedMajorCache[majorVersion] = probed;
                    progress?.Report(100.0);
                    return probed;
                }
            }

            Directory.CreateDirectory(_pathService.JavaDirectory);
            Directory.CreateDirectory(_pathService.CacheDirectory);

            var (zipPath, managedDir, vendorName, releaseName) = await DownloadPortableJavaZipAsync(majorVersion, progress, ct).ConfigureAwait(false);

            progress?.Report(88.0);
            var tempExtractDir = Path.Combine(_pathService.JavaDirectory, $"java-{majorVersion}-tmp-{Guid.NewGuid():N}");
            try
            {
                await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, tempExtractDir, overwriteFiles: true), ct).ConfigureAwait(false);

                var extractedJavaw = FindJavawInDirectory(tempExtractDir)
                    ?? throw new InvalidDataException($"В архиве Java {majorVersion} ({vendorName}) не найден bin\\javaw.exe.");

                var javaRootDir = Directory.GetParent(Path.GetDirectoryName(extractedJavaw)!)!.FullName;

                if (Directory.Exists(managedDir))
                    Directory.Delete(managedDir, recursive: true);

                if (string.Equals(Path.GetFullPath(javaRootDir), Path.GetFullPath(tempExtractDir), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Move(tempExtractDir, managedDir);
                }
                else
                {
                    Directory.Move(javaRootDir, managedDir);
                    if (Directory.Exists(tempExtractDir))
                        Directory.Delete(tempExtractDir, recursive: true);
                }
            }
            finally
            {
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { /* ignore */ }
                try { if (Directory.Exists(tempExtractDir)) Directory.Delete(tempExtractDir, recursive: true); } catch { /* ignore */ }
            }

            progress?.Report(100.0);
            var finalJavaw = Path.Combine(managedDir, "bin", "javaw.exe");
            var installed = await ProbeJavaExecutableAsync(finalJavaw, JavaSource.ManagedAdoptium, ct).ConfigureAwait(false)
                ?? new JavaRuntime
                {
                    MajorVersion = majorVersion,
                    FullVersion = releaseName,
                    Vendor = vendorName,
                    ExecutablePath = finalJavaw,
                    Source = JavaSource.ManagedAdoptium,
                    Is64Bit = true
                };
            _resolvedMajorCache[majorVersion] = installed;
            return installed;
        }
        finally
        {
            _installLock.Release();
        }
    }

    private IEnumerable<string> EnumerateManagedJavaCandidates(int majorVersion)
    {
        foreach (var prefix in new[] { "zulu", "temurin" })
        {
            var dir = Path.Combine(_pathService.JavaDirectory, $"{prefix}-{majorVersion}");
            var javaw = FindJavawInDirectory(dir);
            if (javaw is not null)
                yield return javaw;
        }
    }

    private async Task<(string ZipPath, string ManagedDir, string VendorName, string ReleaseName)> DownloadPortableJavaZipAsync(
        int majorVersion,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var dlProgress = new Progress<double>(p => progress?.Report(p * 0.85));
        Exception? zuluError = null;

        // Try Azul Zulu CDN first (Java 8/11/16/17/21/25+).
        try
        {
            var zulu = await FetchAzulAssetAsync(majorVersion, ct).ConfigureAwait(false);
            if (zulu is not null)
            {
                var zipPath = Path.Combine(_pathService.CacheDirectory, $"zulu-{majorVersion}-win-x64.zip");
                var downloadTask = new DownloadTaskItem
                {
                    Title = $"Azul Zulu Java {majorVersion} ({zulu.Value.ReleaseName})",
                    Url = zulu.Value.Url,
                    DestinationPath = zipPath,
                    ExpectedSha256 = zulu.Value.Sha256,
                    TotalBytes = zulu.Value.Size
                };

                await _downloadManager.DownloadFileAsync(downloadTask, dlProgress, ct).ConfigureAwait(false);
                var managedDir = Path.Combine(_pathService.JavaDirectory, $"zulu-{majorVersion}");
                return (zipPath, managedDir, "Azul Zulu", zulu.Value.ReleaseName);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            zuluError = ex;
        }

        // Fallback to Eclipse Adoptium Temurin.
        try
        {
            var (downloadUrl, sha256, sizeBytes, releaseName) = await FetchAdoptiumAssetAsync(majorVersion, ct).ConfigureAwait(false);
            var zipPath = Path.Combine(_pathService.CacheDirectory, $"temurin-{majorVersion}-win-x64.zip");
            var downloadTask = new DownloadTaskItem
            {
                Title = $"Eclipse Temurin Java {majorVersion} ({releaseName})",
                Url = downloadUrl,
                DestinationPath = zipPath,
                ExpectedSha256 = sha256,
                TotalBytes = sizeBytes
            };

            await _downloadManager.DownloadFileAsync(downloadTask, dlProgress, ct).ConfigureAwait(false);
            var managedDir = Path.Combine(_pathService.JavaDirectory, $"temurin-{majorVersion}");
            return (zipPath, managedDir, "Eclipse Adoptium", releaseName);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception adoptiumError)
        {
            if (zuluError is not null)
                throw new IOException($"Не удалось скачать Java {majorVersion} ни с Azul Zulu ({zuluError.Message}), ни с Eclipse Adoptium ({adoptiumError.Message}).", adoptiumError);
            throw;
        }
    }

    private async Task<(string Url, string? Sha256, long Size, string ReleaseName)?> FetchAzulAssetAsync(int majorVersion, CancellationToken ct)
    {
        using var client = _httpFactory.CreateClient("azul");

        foreach (var packageType in new[] { "jre", "jdk" })
        {
            var listUrl = $"https://api.azul.com/metadata/v1/zulu/packages/?java_version={majorVersion}&os=windows&arch=x64&archive_type=zip&java_package_type={packageType}&javafx_bundled=false&latest=true&page_size=5";
            using var listResp = await client.GetAsync(listUrl, ct).ConfigureAwait(false);
            if (!listResp.IsSuccessStatusCode)
                continue;

            var listJson = await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var uuid = TryParseAzulPackageUuid(listJson);
            if (string.IsNullOrWhiteSpace(uuid))
                continue;

            var detailUrl = $"https://api.azul.com/metadata/v1/zulu/packages/{Uri.EscapeDataString(uuid)}";
            using var detailResp = await client.GetAsync(detailUrl, ct).ConfigureAwait(false);
            if (!detailResp.IsSuccessStatusCode)
                continue;

            var detailJson = await detailResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = TryParseAzulPackageDetailJson(detailJson, majorVersion);
            if (parsed is not null)
                return parsed.Value;
        }

        return null;
    }

    public static string? TryParseAzulPackageUuid(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return null;

            foreach (var pkg in doc.RootElement.EnumerateArray())
            {
                var name = pkg.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || !name.EndsWith("win_x64.zip", StringComparison.OrdinalIgnoreCase))
                    continue;

                var uuid = pkg.TryGetProperty("package_uuid", out var uProp) ? uProp.GetString() : null;
                if (!string.IsNullOrWhiteSpace(uuid))
                    return uuid;
            }
        }
        catch { /* ignore malformed JSON */ }
        return null;
    }

    public static (string Url, string? Sha256, long Size, string ReleaseName)? TryParseAzulPackageDetailJson(string json, int majorVersion)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var name = root.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
            var url = root.TryGetProperty("download_url", out var uProp) ? uProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(url) || !url.EndsWith("win_x64.zip", StringComparison.OrdinalIgnoreCase))
                return null;

            var sha256 = root.TryGetProperty("sha256_hash", out var sProp) ? sProp.GetString() : null;
            var size = root.TryGetProperty("size", out var szProp) && szProp.ValueKind == JsonValueKind.Number ? szProp.GetInt64() : 0;
            var releaseName = !string.IsNullOrWhiteSpace(name)
                ? Path.GetFileNameWithoutExtension(name)
                : $"Zulu {majorVersion}";

            return (url, sha256, size, releaseName);
        }
        catch { /* ignore malformed JSON */ }
        return null;
    }

    private async Task<(string Url, string? Sha256, long Size, string ReleaseName)> FetchAdoptiumAssetAsync(int majorVersion, CancellationToken ct)
    {
        using var client = _httpFactory.CreateClient("adoptium");

        // Primary endpoint: /v3/assets/latest/{major}/hotspot (fast, covers all active LTS & current releases: 8, 11, 17, 21, 25+)
        // Prefer compact JRE first, fall back to JDK if JRE isn't published for this major version.
        foreach (var imageType in new[] { "jre", "jdk" })
        {
            var url = $"https://api.adoptium.net/v3/assets/latest/{majorVersion}/hotspot?architecture=x64&image_type={imageType}&os=windows&vendor=eclipse";
            using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                continue;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = TryParseAdoptiumLatestAssetJson(json, majorVersion);
            if (parsed is not null)
                return parsed.Value;
        }

        // Fallback endpoint: /v3/assets/feature_releases/{major}/ga (covers archived non-LTS majors like Java 16, 18, 19, 20, 22, 23, 24)
        foreach (var imageType in new[] { "jre", "jdk" })
        {
            var url = $"https://api.adoptium.net/v3/assets/feature_releases/{majorVersion}/ga?architecture=x64&heap_size=normal&image_type={imageType}&jvm_impl=hotspot&os=windows&page=0&page_size=3&vendor=eclipse";
            using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                continue;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = TryParseAdoptiumFeatureReleaseJson(json, majorVersion);
            if (parsed is not null)
                return parsed.Value;
        }

        throw new InvalidOperationException($"Не удалось найти portable-сборку Eclipse Temurin Java {majorVersion} (Windows x64) через Adoptium API.");
    }

    public static (string Url, string? Sha256, long Size, string ReleaseName)? TryParseAdoptiumLatestAssetJson(string json, int majorVersion)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return null;

            foreach (var asset in doc.RootElement.EnumerateArray())
            {
                if (!asset.TryGetProperty("binary", out var binary) ||
                    !binary.TryGetProperty("package", out var pkg))
                    continue;

                var link = pkg.TryGetProperty("link", out var linkProp) ? linkProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(link) || !link.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    continue;

                var checksum = pkg.TryGetProperty("checksum", out var csProp) ? csProp.GetString() : null;
                var size = pkg.TryGetProperty("size", out var sizeProp) && sizeProp.ValueKind == JsonValueKind.Number ? sizeProp.GetInt64() : 0;
                var releaseName = asset.TryGetProperty("release_name", out var rnProp)
                    ? rnProp.GetString() ?? $"Temurin {majorVersion}"
                    : $"Temurin {majorVersion}";

                return (link, checksum, size, releaseName);
            }
        }
        catch { /* ignore malformed JSON */ }
        return null;
    }

    public static (string Url, string? Sha256, long Size, string ReleaseName)? TryParseAdoptiumFeatureReleaseJson(string json, int majorVersion)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return null;

            foreach (var release in doc.RootElement.EnumerateArray())
            {
                var releaseName = release.TryGetProperty("release_name", out var rnProp)
                    ? rnProp.GetString() ?? $"Temurin {majorVersion}"
                    : $"Temurin {majorVersion}";

                if (!release.TryGetProperty("binaries", out var binaries) || binaries.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var binary in binaries.EnumerateArray())
                {
                    if (!binary.TryGetProperty("package", out var pkg))
                        continue;

                    var link = pkg.TryGetProperty("link", out var linkProp) ? linkProp.GetString() : null;
                    if (string.IsNullOrWhiteSpace(link) || !link.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var checksum = pkg.TryGetProperty("checksum", out var csProp) ? csProp.GetString() : null;
                    var size = pkg.TryGetProperty("size", out var sizeProp) && sizeProp.ValueKind == JsonValueKind.Number ? sizeProp.GetInt64() : 0;
                    return (link, checksum, size, releaseName);
                }
            }
        }
        catch { /* ignore malformed JSON */ }
        return null;
    }

    private static string? FindJavawInDirectory(string rootDir)
    {
        if (!Directory.Exists(rootDir))
            return null;

        var direct = Path.Combine(rootDir, "bin", "javaw.exe");
        if (File.Exists(direct))
            return direct;

        try
        {
            foreach (var sub in Directory.EnumerateDirectories(rootDir))
            {
                var nested = Path.Combine(sub, "bin", "javaw.exe");
                if (File.Exists(nested))
                    return nested;
            }
        }
        catch
        {
            // Ignore IO errors
        }

        return null;
    }

    public static async Task<JavaRuntime?> ProbeJavaExecutableAsync(string javawPath, JavaSource source, CancellationToken ct)
    {
        if (!File.Exists(javawPath))
            return null;

        var fullJavawPath = Path.GetFullPath(javawPath);
        long lastWriteTicks = 0;
        try { lastWriteTicks = File.GetLastWriteTimeUtc(fullJavawPath).Ticks; }
        catch { /* ignore */ }

        if (lastWriteTicks > 0 &&
            ProbeCache.TryGetValue(fullJavawPath, out var cached) &&
            cached.LastWriteTicks == lastWriteTicks)
        {
            return new JavaRuntime
            {
                MajorVersion = cached.Runtime.MajorVersion,
                FullVersion = cached.Runtime.FullVersion,
                ExecutablePath = cached.Runtime.ExecutablePath,
                Vendor = cached.Runtime.Vendor,
                Is64Bit = cached.Runtime.Is64Bit,
                Source = source
            };
        }

        // Probe via sibling java.exe so -version writes to stderr
        var binDir = Path.GetDirectoryName(fullJavawPath);
        var javaExe = binDir is not null && File.Exists(Path.Combine(binDir, "java.exe"))
            ? Path.Combine(binDir, "java.exe")
            : fullJavawPath;

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = javaExe,
                    Arguments = "-version",
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            if (!proc.Start())
                return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return null;
            }

            var output = (await stderrTask.ConfigureAwait(false)) + "\n" + (await stdoutTask.ConfigureAwait(false));
            var match = JavaVersionRegex().Match(output);
            if (!match.Success)
                return null;

            var fullVersion = match.Groups[1].Value;
            var major = ParseMajorVersion(fullVersion);
            if (major <= 0)
                return null;

            // Standard 32-bit HotSpot prints "Client VM" / "Server VM" without "32-Bit"; require an explicit 64-bit marker.
            var is64 = output.Contains("64-Bit", StringComparison.OrdinalIgnoreCase) ||
                       output.Contains("amd64", StringComparison.OrdinalIgnoreCase) ||
                       output.Contains("x86_64", StringComparison.OrdinalIgnoreCase) ||
                       output.Contains("aarch64", StringComparison.OrdinalIgnoreCase);

            var vendor = output.Contains("Temurin", StringComparison.OrdinalIgnoreCase) || output.Contains("Adoptium", StringComparison.OrdinalIgnoreCase)
                ? "Eclipse Adoptium"
                : output.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
                    ? "Microsoft OpenJDK"
                    : output.Contains("Zulu", StringComparison.OrdinalIgnoreCase)
                        ? "Azul Zulu"
                        : output.Contains("Oracle", StringComparison.OrdinalIgnoreCase) || output.Contains("Java(TM)", StringComparison.OrdinalIgnoreCase)
                            ? "Oracle Java"
                            : "OpenJDK";

            var runtime = new JavaRuntime
            {
                MajorVersion = major,
                FullVersion = fullVersion,
                Vendor = vendor,
                ExecutablePath = fullJavawPath,
                Source = source,
                Is64Bit = is64
            };
            if (lastWriteTicks > 0)
                ProbeCache[fullJavawPath] = (lastWriteTicks, runtime);
            return runtime;
        }
        catch
        {
            return null;
        }
    }

    private static int ParseMajorVersion(string versionStr)
    {
        var parts = versionStr.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return 0;

        if (parts[0] == "1" && parts.Length > 1 && int.TryParse(parts[1], out var legacyMajor))
            return legacyMajor;

        return int.TryParse(parts[0], out var modernMajor) ? modernMajor : 0;
    }

    [GeneratedRegex(@"version\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex JavaVersionRegex();
}
