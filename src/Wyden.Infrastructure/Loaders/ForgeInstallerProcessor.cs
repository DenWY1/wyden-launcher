using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Loaders;

public sealed class ForgeInstallerProcessor
{
    private const string MarkerFileName = ".wyden-installed";
    private static readonly Regex VarTokenRegex = new(@"\{([A-Za-z0-9_]+)\}", RegexOptions.Compiled);

    private readonly IPathService _pathService;
    private readonly IDownloadManager _downloadManager;
    private readonly ISettingsStore _settingsStore;
    private readonly ISecretProtector _secretProtector;

    public ForgeInstallerProcessor(
        IPathService pathService,
        IDownloadManager downloadManager,
        ISecretProtector secretProtector,
        ISettingsStore settingsStore)
    {
        _pathService = pathService;
        _downloadManager = downloadManager;
        _secretProtector = secretProtector;
        _settingsStore = settingsStore;
    }

    public bool IsProfileAlreadyInstalled(string profileId, out string versionJsonPath)
    {
        var versionDir = Path.Combine(_pathService.VersionsDirectory, profileId);
        versionJsonPath = Path.Combine(versionDir, $"{profileId}.json");
        var markerPath = Path.Combine(versionDir, MarkerFileName);
        if (!File.Exists(versionJsonPath) || !File.Exists(markerPath))
            return false;

        // Verify locally generated/patched artifacts (empty url in version.json) still exist on disk
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(versionJsonPath));
            if (doc.RootElement.TryGetProperty("libraries", out var libs) && libs.ValueKind == JsonValueKind.Array)
            {
                foreach (var lib in libs.EnumerateArray())
                {
                    if (lib.TryGetProperty("downloads", out var dl) &&
                        dl.TryGetProperty("artifact", out var art))
                    {
                        var url = art.TryGetProperty("url", out var u) ? u.GetString() : null;
                        var rel = art.TryGetProperty("path", out var p) ? p.GetString() : null;
                        if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(rel))
                        {
                            var full = Path.Combine(_pathService.LibrariesDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
                            if (!File.Exists(full))
                                return false;
                        }
                    }
                }
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    public async Task<ModLoaderInstallResult> ExecuteInstallerAsync(
        string installerJarPath,
        string resolvedLoaderVersion,
        string minecraftClientJarPath,
        string javaExecutablePath,
        string fallbackMavenBaseUrl,
        IProgress<ModLoaderInstallProgress>? progress,
        Action<string>? logCallback,
        CancellationToken ct)
    {
        if (!File.Exists(installerJarPath))
            throw new FileNotFoundException("Файл установщика загрузчика не найден.", installerJarPath);

        var tempExtractDir = Path.Combine(_pathService.CacheDirectory, "installer-work", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempExtractDir);

        try
        {
            using var archive = ZipFile.OpenRead(installerJarPath);
            var profileEntry = archive.GetEntry("install_profile.json")
                ?? throw new InvalidDataException("В архиве установщика отсутствует install_profile.json.");

            string profileJsonText;
            using (var reader = new StreamReader(profileEntry.Open(), Encoding.UTF8))
                profileJsonText = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(profileJsonText);
            var root = doc.RootElement;

            // Legacy Forge (1.12.2 and older) uses install + versionInfo instead of spec.
            if (!root.TryGetProperty("spec", out _) &&
                root.TryGetProperty("install", out var legacyInstall) &&
                root.TryGetProperty("versionInfo", out var legacyVersionInfo))
            {
                return await ExecuteLegacyInstallerAsync(
                    archive,
                    legacyInstall,
                    legacyVersionInfo,
                    resolvedLoaderVersion,
                    progress,
                    logCallback,
                    ct).ConfigureAwait(false);
            }

            return await ExecuteModernInstallerAsync(
                archive,
                root,
                installerJarPath,
                resolvedLoaderVersion,
                minecraftClientJarPath,
                javaExecutablePath,
                fallbackMavenBaseUrl,
                tempExtractDir,
                progress,
                logCallback,
                ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempExtractDir))
                    Directory.Delete(tempExtractDir, recursive: true);
            }
            catch
            {
                // Ignore temp cleanup failure
            }
        }
    }

    private async Task<ModLoaderInstallResult> ExecuteLegacyInstallerAsync(
        ZipArchive archive,
        JsonElement installEl,
        JsonElement versionInfoEl,
        string resolvedLoaderVersion,
        IProgress<ModLoaderInstallProgress>? progress,
        Action<string>? logCallback,
        CancellationToken ct)
    {
        var profileId = installEl.TryGetProperty("target", out var t) && !string.IsNullOrWhiteSpace(t.GetString())
            ? t.GetString()!
            : versionInfoEl.GetProperty("id").GetString() ?? $"forge-{resolvedLoaderVersion}";

        progress?.Report(new ModLoaderInstallProgress("Распаковка Forge (legacy)...", 40, profileId));
        logCallback?.Invoke($"Установка legacy-профиля Forge: {profileId}");

        // Extract universal jar to libraries/<mavenPath>
        var filePath = installEl.TryGetProperty("filePath", out var fp) ? fp.GetString() : null;
        var mavenPath = installEl.TryGetProperty("path", out var mp) ? mp.GetString() : null;
        if (!string.IsNullOrWhiteSpace(filePath) && !string.IsNullOrWhiteSpace(mavenPath))
        {
            var jarEntry = archive.GetEntry(filePath) ?? archive.GetEntry(filePath.TrimStart('/'));
            if (jarEntry is not null)
            {
                var dest = MavenArtifactHelper.ToLocalFilePath(_pathService.LibrariesDirectory, mavenPath);
                var parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrWhiteSpace(parent))
                    Directory.CreateDirectory(parent);
                jarEntry.ExtractToFile(dest, overwrite: true);
                logCallback?.Invoke($"Извлечён артефакт: {Path.GetFileName(dest)}");
            }
        }

        // Write versionInfo as versions/<profileId>/<profileId>.json (normalizing old maven URLs)
        var versionDir = Path.Combine(_pathService.VersionsDirectory, profileId);
        Directory.CreateDirectory(versionDir);
        var versionJsonPath = Path.Combine(versionDir, $"{profileId}.json");

        var rawVersionJson = versionInfoEl.GetRawText()
            .Replace("http://files.minecraftforge.net/maven/", "https://maven.minecraftforge.net/", StringComparison.OrdinalIgnoreCase)
            .Replace("https://files.minecraftforge.net/maven/", "https://maven.minecraftforge.net/", StringComparison.OrdinalIgnoreCase);

        await File.WriteAllTextAsync(versionJsonPath, rawVersionJson, Encoding.UTF8, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(versionDir, MarkerFileName), $"{resolvedLoaderVersion}\n{DateTimeOffset.UtcNow:O}", ct).ConfigureAwait(false);

        progress?.Report(new ModLoaderInstallProgress("Forge установлен", 100, profileId));
        return new ModLoaderInstallResult(profileId, versionJsonPath, resolvedLoaderVersion);
    }

    private async Task<ModLoaderInstallResult> ExecuteModernInstallerAsync(
        ZipArchive archive,
        JsonElement root,
        string installerJarPath,
        string resolvedLoaderVersion,
        string minecraftClientJarPath,
        string javaExecutablePath,
        string fallbackMavenBaseUrl,
        string tempExtractDir,
        IProgress<ModLoaderInstallProgress>? progress,
        Action<string>? logCallback,
        CancellationToken ct)
    {
        var profileId = root.GetProperty("version").GetString()
            ?? throw new InvalidDataException("В install_profile.json не указано поле version.");
        var mcVersion = root.TryGetProperty("minecraft", out var mcProp) ? mcProp.GetString() ?? string.Empty : string.Empty;
        var jsonEntryName = (root.TryGetProperty("json", out var jp) ? jp.GetString() : "/version.json") ?? "/version.json";
        jsonEntryName = jsonEntryName.TrimStart('/');

        // Extract bundled maven/* artifacts from the installer JAR directly into libraries/
        progress?.Report(new ModLoaderInstallProgress("Распаковка встроенных библиотек...", 10, profileId));
        var extractedBundled = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var normalized = entry.FullName.Replace('\\', '/');
            if (!normalized.StartsWith("maven/", StringComparison.OrdinalIgnoreCase)) continue;

            var relLibPath = normalized["maven/".Length..];
            var destPath = Storage.ZipSlipGuard.GetSafeExtractPath(_pathService.LibrariesDirectory, relLibPath);
            var parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);

            entry.ExtractToFile(destPath, overwrite: true);
            extractedBundled++;
        }

        if (extractedBundled > 0)
            logCallback?.Invoke($"Извлечено встроенных артефактов из установщика: {extractedBundled}");

        // Pre-read version.json from installer JAR so we can download Forge runtime libraries
        // in parallel with the CPU-bound Java processors instead of waiting sequentially afterwards.
        var versionEntry = archive.GetEntry(jsonEntryName)
            ?? throw new InvalidDataException($"В установщике не найден {jsonEntryName}.");
        string versionJsonContent;
        using (var reader = new StreamReader(versionEntry.Open(), Encoding.UTF8))
            versionJsonContent = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

        var runtimeLibDownloads = ExtractDownloadableLibrariesFromVersionJson(versionJsonContent, fallbackMavenBaseUrl);

        // Download installer processor libraries
        progress?.Report(new ModLoaderInstallProgress("Загрузка библиотек установщика...", 18, profileId));
        var libDownloads = new List<DownloadTaskItem>();
        if (root.TryGetProperty("libraries", out var libsEl) && libsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var lib in libsEl.EnumerateArray())
            {
                var task = BuildLibraryDownloadTask(lib, fallbackMavenBaseUrl);
                if (task is not null && !File.Exists(task.DestinationPath))
                    libDownloads.Add(task);
            }
        }

        if (libDownloads.Count > 0)
        {
            logCallback?.Invoke($"Загрузка {libDownloads.Count} библиотек процессоров...");
            await _downloadManager.DownloadBatchAsync(
                $"Процессоры {profileId}",
                libDownloads,
                new Progress<DownloadBatchProgress>(bp =>
                    progress?.Report(new ModLoaderInstallProgress("Загрузка библиотек установщика...", 18 + bp.Percentage * 0.27, $"{bp.CompletedFiles}/{bp.TotalFiles}"))),
                ct).ConfigureAwait(false);
        }

        // Overlap runtime library downloads with Java processors so network and CPU work concurrently
        Task runtimeLibPrefetchTask = Task.CompletedTask;
        if (runtimeLibDownloads.Count > 0)
        {
            var seenProcPaths = new HashSet<string>(libDownloads.Select(d => d.DestinationPath), StringComparer.OrdinalIgnoreCase);
            var remainingRuntimeLibs = runtimeLibDownloads
                .Where(d => !seenProcPaths.Contains(d.DestinationPath) && !File.Exists(d.DestinationPath))
                .ToList();
            if (remainingRuntimeLibs.Count > 0)
            {
                logCallback?.Invoke($"Параллельная загрузка {remainingRuntimeLibs.Count} библиотек {profileId}...");
                runtimeLibPrefetchTask = _downloadManager.DownloadBatchAsync($"Библиотеки {profileId}", remainingRuntimeLibs, null, ct);
                _ = runtimeLibPrefetchTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        // Build processor variable dictionary from install_profile.json "data" (client side)
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SIDE"] = "client",
            ["MINECRAFT_JAR"] = minecraftClientJarPath,
            ["INSTALLER"] = installerJarPath,
            ["ROOT"] = _pathService.RootDirectory,
            ["LIBRARY_DIR"] = _pathService.LibrariesDirectory,
            ["MINECRAFT_VERSION"] = mcVersion
        };

        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in dataEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                if (!prop.Value.TryGetProperty("client", out var clientValProp)) continue;
                var rawVal = clientValProp.GetString();
                if (rawVal is null) continue;

                variables[prop.Name] = ResolveDataValue(rawVal, archive, tempExtractDir);
            }
        }

        // Execute client-side processors sequentially via Java
        var processors = new List<JsonElement>();
        if (root.TryGetProperty("processors", out var procsEl) && procsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var proc in procsEl.EnumerateArray())
            {
                if (IsClientSideProcessor(proc))
                    processors.Add(proc);
            }
        }

        var consoleJavaPath = ResolveConsoleJavaExecutable(javaExecutablePath);
        logCallback?.Invoke($"Запуск пост-процессоров ({processors.Count} шагов) через {Path.GetFileName(consoleJavaPath)}...");

        for (var i = 0; i < processors.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var proc = processors[i];
            var jarCoords = proc.GetProperty("jar").GetString() ?? string.Empty;
            var procName = jarCoords.Split(':').ElementAtOrDefault(1) ?? jarCoords;
            var stepPercent = 46 + (i / (double)Math.Max(1, processors.Count)) * 48;

            // Skip processor if all declared outputs already exist with valid SHA-1
            if (AreProcessorOutputsValid(proc, variables))
            {
                logCallback?.Invoke($"[Процессор {i + 1}/{processors.Count}] {procName} — кэш актуален, пропуск.");
                progress?.Report(new ModLoaderInstallProgress($"Процессор {i + 1}/{processors.Count}: {procName}", stepPercent, "кэш"));
                continue;
            }

            progress?.Report(new ModLoaderInstallProgress($"Выполнение процессора {i + 1}/{processors.Count}...", stepPercent, procName));
            logCallback?.Invoke($"[Процессор {i + 1}/{processors.Count}] {procName}...");

            var jarPath = MavenArtifactHelper.ToLocalFilePath(_pathService.LibrariesDirectory, jarCoords);
            if (!File.Exists(jarPath))
                throw new FileNotFoundException($"Не найден JAR процессора: {jarCoords}", jarPath);

            var mainClass = ReadMainClassFromJar(jarPath)
                ?? throw new InvalidDataException($"В манифесте процессора {jarCoords} отсутствует Main-Class.");

            var cpList = new List<string> { jarPath };
            if (proc.TryGetProperty("classpath", out var cpEl) && cpEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var cpItem in cpEl.EnumerateArray())
                {
                    var cpCoords = cpItem.GetString();
                    if (string.IsNullOrWhiteSpace(cpCoords)) continue;
                    var cpPath = MavenArtifactHelper.ToLocalFilePath(_pathService.LibrariesDirectory, cpCoords);
                    if (!string.IsNullOrWhiteSpace(cpPath))
                        cpList.Add(cpPath);
                }
            }

            var procArgs = new List<string>();
            if (proc.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var argEl in argsEl.EnumerateArray())
                {
                    var rawArg = argEl.GetString();
                    if (rawArg is null) continue;
                    procArgs.Add(ResolveProcessorArgument(rawArg, variables, archive, tempExtractDir));
                }
            }

            await RunJavaProcessorAsync(consoleJavaPath, cpList, mainClass, procArgs, procName, logCallback, ct).ConfigureAwait(false);
        }

        // Wait for background runtime library prefetch (ignore non-fatal errors here; launcher will retry if needed)
        try
        {
            await runtimeLibPrefetchTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Non-fatal prefetch error: VanillaGameLauncher will verify & download any remaining libraries
        }

        // Save version.json into versions/<profileId>/<profileId>.json & write marker
        progress?.Report(new ModLoaderInstallProgress("Сохранение профиля загрузчика...", 96, profileId));
        var versionDir = Path.Combine(_pathService.VersionsDirectory, profileId);
        Directory.CreateDirectory(versionDir);
        var versionJsonPath = Path.Combine(versionDir, $"{profileId}.json");
        await File.WriteAllTextAsync(versionJsonPath, versionJsonContent, Encoding.UTF8, ct).ConfigureAwait(false);

        await File.WriteAllTextAsync(
            Path.Combine(versionDir, MarkerFileName),
            $"{resolvedLoaderVersion}\n{DateTimeOffset.UtcNow:O}",
            ct).ConfigureAwait(false);

        logCallback?.Invoke($"Профиль {profileId} успешно установлен.");
        progress?.Report(new ModLoaderInstallProgress("Загрузчик готов", 100, profileId));
        return new ModLoaderInstallResult(profileId, versionJsonPath, resolvedLoaderVersion);
    }

    private DownloadTaskItem? BuildLibraryDownloadTask(JsonElement libEl, string fallbackMavenBaseUrl)
    {
        string? relPath = null;
        string? url = null;
        string? sha1 = null;
        long size = 0;

        if (libEl.TryGetProperty("downloads", out var dlEl) && dlEl.TryGetProperty("artifact", out var artEl))
        {
            relPath = artEl.TryGetProperty("path", out var p) ? p.GetString() : null;
            url = artEl.TryGetProperty("url", out var u) ? u.GetString() : null;
            sha1 = artEl.TryGetProperty("sha1", out var s) ? s.GetString() : null;
            size = artEl.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
        }

        if (string.IsNullOrWhiteSpace(relPath) && libEl.TryGetProperty("name", out var nameProp))
            relPath = MavenArtifactHelper.ToRelativePath(nameProp.GetString() ?? string.Empty);

        if (string.IsNullOrWhiteSpace(relPath))
            return null;

        var destPath = Path.Combine(_pathService.LibrariesDirectory, relPath.Replace('/', Path.DirectorySeparatorChar));

        if (string.IsNullOrWhiteSpace(url))
        {
            if (File.Exists(destPath))
                return null;

            if (!libEl.TryGetProperty("downloads", out _))
            {
                var baseUrl = libEl.TryGetProperty("url", out var repoProp)
                    ? repoProp.GetString()
                    : fallbackMavenBaseUrl;
                url = MavenArtifactHelper.NormalizeMavenUrl(baseUrl, relPath);
            }
            else
            {
                return null;
            }
        }

        return new DownloadTaskItem
        {
            Title = Path.GetFileName(destPath),
            Url = url,
            DestinationPath = destPath,
            ExpectedSha1 = sha1,
            TotalBytes = size
        };
    }

    private string ResolveDataValue(string rawValue, ZipArchive archive, string tempExtractDir)
    {
        if (rawValue.Length >= 2 && rawValue.StartsWith('\'') && rawValue.EndsWith('\''))
            return rawValue[1..^1];

        if (rawValue.Length >= 2 && rawValue.StartsWith('[') && rawValue.EndsWith(']'))
        {
            var localPath = MavenArtifactHelper.ToLocalFilePath(_pathService.LibrariesDirectory, rawValue);
            var parent = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);
            return localPath;
        }

        if (rawValue.StartsWith('/'))
        {
            var entryName = rawValue.TrimStart('/');
            var entry = archive.GetEntry(entryName);
            if (entry is not null)
            {
                var extractedPath = Storage.ZipSlipGuard.GetSafeExtractPath(tempExtractDir, entryName);
                var parent = Path.GetDirectoryName(extractedPath);
                if (!string.IsNullOrWhiteSpace(parent))
                    Directory.CreateDirectory(parent);
                entry.ExtractToFile(extractedPath, overwrite: true);
                return extractedPath;
            }
        }

        return rawValue;
    }

    private string ResolveProcessorArgument(
        string rawArg,
        Dictionary<string, string> variables,
        ZipArchive archive,
        string tempExtractDir)
    {
        // Case 1: whole argument is [maven:coord]
        if (rawArg.Length >= 2 && rawArg.StartsWith('[') && rawArg.EndsWith(']'))
        {
            var localPath = MavenArtifactHelper.ToLocalFilePath(_pathService.LibrariesDirectory, rawArg);
            var parent = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);
            return localPath;
        }

        // Case 2: substitute {VAR} tokens
        var substituted = VarTokenRegex.Replace(rawArg, match =>
        {
            var key = match.Groups[1].Value;
            return variables.TryGetValue(key, out var val) ? val : match.Value;
        });

        // Case 3: literal quotes inside substituted value
        if (substituted.Length >= 2 && substituted.StartsWith('\'') && substituted.EndsWith('\''))
            return substituted[1..^1];

        // Case 4: installer archive path like /data/client.lzma
        if (substituted.StartsWith('/'))
        {
            var entryName = substituted.TrimStart('/');
            var entry = archive.GetEntry(entryName);
            if (entry is not null)
            {
                var extractedPath = Storage.ZipSlipGuard.GetSafeExtractPath(tempExtractDir, entryName);
                var parent = Path.GetDirectoryName(extractedPath);
                if (!string.IsNullOrWhiteSpace(parent))
                    Directory.CreateDirectory(parent);
                entry.ExtractToFile(extractedPath, overwrite: true);
                return extractedPath;
            }
        }

        return substituted;
    }

    private static bool IsClientSideProcessor(JsonElement procEl)
    {
        if (!procEl.TryGetProperty("sides", out var sidesEl) || sidesEl.ValueKind != JsonValueKind.Array)
            return true;

        var count = 0;
        foreach (var s in sidesEl.EnumerateArray())
        {
            count++;
            if (string.Equals(s.GetString(), "client", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return count == 0;
    }

    private bool AreProcessorOutputsValid(JsonElement procEl, Dictionary<string, string> variables)
    {
        if (!procEl.TryGetProperty("outputs", out var outputsEl) || outputsEl.ValueKind != JsonValueKind.Object)
            return false;

        var hasAny = false;
        foreach (var prop in outputsEl.EnumerateObject())
        {
            hasAny = true;
            var outputPath = ExpandSimpleVar(prop.Name, variables);
            var expectedSha1 = ExpandSimpleVar(prop.Value.GetString() ?? string.Empty, variables).Trim('\'');

            if (string.IsNullOrWhiteSpace(outputPath) || !File.Exists(outputPath))
                return false;

            if (expectedSha1.Length == 40)
            {
                var actualSha1 = ComputeSha1(outputPath);
                if (!string.Equals(actualSha1, expectedSha1, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }

        return hasAny;
    }

    private string ExpandSimpleVar(string input, Dictionary<string, string> variables)
    {
        if (input.Length >= 2 && input.StartsWith('[') && input.EndsWith(']'))
            return MavenArtifactHelper.ToLocalFilePath(_pathService.LibrariesDirectory, input);

        return VarTokenRegex.Replace(input, match =>
        {
            var key = match.Groups[1].Value;
            return variables.TryGetValue(key, out var val) ? val : match.Value;
        });
    }

    private static string? ReadMainClassFromJar(string jarPath)
    {
        using var zip = ZipFile.OpenRead(jarPath);
        var manifestEntry = zip.GetEntry("META-INF/MANIFEST.MF");
        if (manifestEntry is null)
            return null;

        using var reader = new StreamReader(manifestEntry.Open(), Encoding.UTF8);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith(' ') && lines.Count > 0)
                lines[^1] += line[1..];
            else
                lines.Add(line);
        }

        foreach (var line in lines)
        {
            if (line.StartsWith("Main-Class:", StringComparison.OrdinalIgnoreCase))
                return line["Main-Class:".Length..].Trim();
        }

        return null;
    }

    private async Task RunJavaProcessorAsync(
        string javaPath,
        List<string> classpath,
        string mainClass,
        List<string> args,
        string procName,
        Action<string>? logCallback,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = javaPath,
            WorkingDirectory = _pathService.RootDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // Honor manual HTTP / SOCKS5 proxy inside Java processors (e.g. DOWNLOAD_MOJMAPS)
        AddProxyJvmArguments(psi);

        psi.ArgumentList.Add("-Xmx1536M");
        psi.ArgumentList.Add("-Dfile.encoding=UTF-8");
        // Short-lived CLI processors finish ~30% faster with C1-only compilation (avoids heavy C2 JIT warmup)
        if (!procName.Contains("specialsource", StringComparison.OrdinalIgnoreCase) &&
            !procName.Contains("renamer", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("-XX:+TieredCompilation");
            psi.ArgumentList.Add("-XX:TieredStopAtLevel=1");
        }
        psi.ArgumentList.Add("-cp");
        psi.ArgumentList.Add(string.Join(Path.PathSeparator, classpath));
        psi.ArgumentList.Add(mainClass);

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        var stderrLines = new List<string>();
        var suppressedVerboseLines = 0;

        proc.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            var trimmed = e.Data.TrimStart();
            if (trimmed.StartsWith("Copying ", StringComparison.Ordinal) ||
                trimmed.StartsWith("Patching ", StringComparison.Ordinal) ||
                trimmed.StartsWith("Can't Find Class:", StringComparison.Ordinal) ||
                trimmed.StartsWith("Skipping ", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref suppressedVerboseLines);
                return;
            }

            logCallback?.Invoke($"  [{procName}] {e.Data}");
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lock (stderrLines) stderrLines.Add(e.Data);
                logCallback?.Invoke($"  [{procName} ERR] {e.Data}");
            }
        };

        if (!proc.Start())
            throw new InvalidOperationException($"Не удалось запустить Java-процессор {procName}.");

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            throw;
        }

        if (suppressedVerboseLines > 0)
            logCallback?.Invoke($"  [{procName}] Готово (обработано {suppressedVerboseLines} классов/ресурсов).");

        if (proc.ExitCode != 0)
        {
            var tail = stderrLines.Count > 0 ? string.Join(" | ", stderrLines.TakeLast(5)) : $"код выхода {proc.ExitCode}";
            throw new InvalidOperationException($"Процессор {procName} завершился с ошибкой: {tail}");
        }
    }

    private void AddProxyJvmArguments(ProcessStartInfo psi)
    {
        var proxy = _settingsStore.Current.Proxy;
        if (proxy.Mode == ProxyMode.Http && !string.IsNullOrWhiteSpace(proxy.Host))
        {
            psi.ArgumentList.Add($"-Dhttp.proxyHost={proxy.Host.Trim()}");
            psi.ArgumentList.Add($"-Dhttp.proxyPort={proxy.Port}");
            psi.ArgumentList.Add($"-Dhttps.proxyHost={proxy.Host.Trim()}");
            psi.ArgumentList.Add($"-Dhttps.proxyPort={proxy.Port}");
            if (!string.IsNullOrWhiteSpace(proxy.Username))
            {
                psi.ArgumentList.Add($"-Dhttp.proxyUser={proxy.Username}");
                psi.ArgumentList.Add($"-Dhttps.proxyUser={proxy.Username}");
                var pwd = _secretProtector.Unprotect(proxy.EncryptedPasswordBase64);
                if (!string.IsNullOrEmpty(pwd))
                {
                    psi.ArgumentList.Add($"-Dhttp.proxyPassword={pwd}");
                    psi.ArgumentList.Add($"-Dhttps.proxyPassword={pwd}");
                }
            }
        }
        else if (proxy.Mode == ProxyMode.Socks5 && !string.IsNullOrWhiteSpace(proxy.Host))
        {
            psi.ArgumentList.Add($"-DsocksProxyHost={proxy.Host.Trim()}");
            psi.ArgumentList.Add($"-DsocksProxyPort={proxy.Port}");
        }
        else if (proxy.Mode == ProxyMode.System)
        {
            psi.ArgumentList.Add("-Djava.net.useSystemProxies=true");
        }
    }

    private static string ResolveConsoleJavaExecutable(string javaExecutablePath)
    {
        if (javaExecutablePath.EndsWith("javaw.exe", StringComparison.OrdinalIgnoreCase))
        {
            var consoleCandidate = Path.Combine(Path.GetDirectoryName(javaExecutablePath) ?? string.Empty, "java.exe");
            if (File.Exists(consoleCandidate))
                return consoleCandidate;
        }

        return javaExecutablePath;
    }

    private List<DownloadTaskItem> ExtractDownloadableLibrariesFromVersionJson(string versionJsonContent, string fallbackMavenBaseUrl)
    {
        var result = new List<DownloadTaskItem>();
        try
        {
            using var doc = JsonDocument.Parse(versionJsonContent);
            if (!doc.RootElement.TryGetProperty("libraries", out var libsEl) || libsEl.ValueKind != JsonValueKind.Array)
                return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var lib in libsEl.EnumerateArray())
            {
                var task = BuildLibraryDownloadTask(lib, fallbackMavenBaseUrl);
                if (task is not null && !string.IsNullOrWhiteSpace(task.Url) && seen.Add(task.DestinationPath) && !File.Exists(task.DestinationPath))
                    result.Add(task);
            }
        }
        catch
        {
            // Non-fatal prefetch parse error
        }

        return result;
    }

    private static string ComputeSha1(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA1.HashData(fs)).ToLowerInvariant();
    }
}
