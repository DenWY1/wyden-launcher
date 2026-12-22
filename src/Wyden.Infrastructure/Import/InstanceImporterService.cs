using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Catalog;
using Wyden.Infrastructure.Storage;

namespace Wyden.Infrastructure.Import;

/// <summary>
/// Импорт сборок из сторонних лаунчеров (Prism / MultiMC, Modrinth App, CurseForge, ATLauncher, TLauncher, .minecraft)
/// и из архивов (.mrpack, CurseForge .zip, Prism/MultiMC .zip, Wyden .zip) с защитой Zip Slip.
/// </summary>
public sealed class InstanceImporterService : IInstanceImporter
{
    private static readonly string[] UserDataSubDirectories =
    [
        "mods", "config", "saves", "resourcepacks", "shaderpacks", "screenshots", "datapacks", "kubejs", "defaultconfigs"
    ];

    private static readonly string[] UserDataRootFiles =
    [
        "options.txt", "optionsof.txt", "servers.dat"
    ];

    private static readonly Regex McVersionRegex = new(@"\b1\.\d{1,2}(?:\.\d{1,2})?\b|\b26\.\d+(?:\.\d+)?\b", RegexOptions.Compiled);

    private readonly IPathService _pathService;
    private readonly IInstanceRepository _instanceRepository;
    private readonly IInstanceManifestService _manifestService;
    private readonly ISettingsStore _settingsStore;
    private readonly IAssetPoolService _assetPool;
    private readonly IFileLinkService _fileLink;
    private readonly CurseForgeCatalogProvider _curseForge;

    public InstanceImporterService(
        IPathService pathService,
        IInstanceRepository instanceRepository,
        IInstanceManifestService manifestService,
        ISettingsStore settingsStore,
        IAssetPoolService assetPool,
        IFileLinkService fileLink,
        CurseForgeCatalogProvider curseForge)
    {
        _pathService = pathService;
        _instanceRepository = instanceRepository;
        _manifestService = manifestService;
        _settingsStore = settingsStore;
        _assetPool = assetPool;
        _fileLink = fileLink;
        _curseForge = curseForge;
    }

    public Task<IReadOnlyList<DetectedExternalInstance>> DetectInstalledLaunchersAsync(CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<DetectedExternalInstance>>(() =>
        {
            var found = new List<DetectedExternalInstance>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            void TryAdd(DetectedExternalInstance item)
            {
                if (seenPaths.Add(Path.GetFullPath(item.RootPath)))
                    found.Add(item);
            }

            // 1. Prism Launcher & MultiMC
            var prismMultiMcRoots = new (string Label, string Dir)[]
            {
                ("Prism Launcher", Path.Combine(appData, "PrismLauncher", "instances")),
                ("Prism Launcher", Path.Combine(localAppData, "PrismLauncher", "instances")),
                ("MultiMC", Path.Combine(appData, "MultiMC", "instances")),
                ("MultiMC", Path.Combine(userProfile, "MultiMC", "instances")),
                ("MultiMC", @"C:\MultiMC\instances")
            };

            foreach (var (label, root) in prismMultiMcRoots)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(root)) continue;
                foreach (var dir in SafeEnumerateDirectories(root))
                {
                    var cfgPath = Path.Combine(dir, "instance.cfg");
                    var packPath = Path.Combine(dir, "mmc-pack.json");
                    if (!File.Exists(cfgPath) && !File.Exists(packPath)) continue;

                    var name = ParsePrismInstanceName(cfgPath) ?? Path.GetFileName(dir);
                    var (mcVer, loader, _) = ParseMmcPack(packPath);
                    var gameDir = ResolvePrismGameDir(dir);
                    TryAdd(new DetectedExternalInstance(label, name, gameDir, mcVer, loader));
                }
            }

            // 2. Modrinth App
            var modrinthRoots = new[]
            {
                Path.Combine(appData, "ModrinthApp", "profiles"),
                Path.Combine(appData, "com.modrinth.theseus", "profiles")
            };

            foreach (var root in modrinthRoots)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(root)) continue;
                foreach (var dir in SafeEnumerateDirectories(root))
                {
                    var folderName = Path.GetFileName(dir);
                    if (string.IsNullOrWhiteSpace(folderName) || folderName.StartsWith('.')) continue;
                    var (mcVer, loader) = InferVersionAndLoaderFromFolder(dir, folderName);
                    TryAdd(new DetectedExternalInstance("Modrinth App", folderName, dir, mcVer, loader));
                }
            }

            // 3. CurseForge App
            var cfRoots = new[]
            {
                Path.Combine(userProfile, "curseforge", "minecraft", "Instances"),
                Path.Combine(localAppData, "Overwolf", "CurseForge", "Minecraft", "Instances")
            };

            foreach (var root in cfRoots)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(root)) continue;
                foreach (var dir in SafeEnumerateDirectories(root))
                {
                    var metaPath = Path.Combine(dir, "minecraftinstance.json");
                    if (!File.Exists(metaPath)) continue;
                    var (name, mcVer, loader) = ParseCurseForgeInstanceJson(metaPath, Path.GetFileName(dir));
                    TryAdd(new DetectedExternalInstance("CurseForge", name, dir, mcVer, loader));
                }
            }

            // 4. ATLauncher
            var atRoot = Path.Combine(appData, "ATLauncher", "instances");
            if (Directory.Exists(atRoot))
            {
                foreach (var dir in SafeEnumerateDirectories(atRoot))
                {
                    ct.ThrowIfCancellationRequested();
                    var metaPath = Path.Combine(dir, "instance.json");
                    if (!File.Exists(metaPath)) continue;
                    var (name, mcVer, loader) = ParseAtLauncherInstanceJson(metaPath, Path.GetFileName(dir));
                    TryAdd(new DetectedExternalInstance("ATLauncher", name, dir, mcVer, loader));
                }
            }

            // 5. TLauncher isolated modpack folders (.minecraft/versions/<PackName>/mods|saves|config)
            var dotMinecraft = Path.Combine(appData, ".minecraft");
            var versionsDir = Path.Combine(dotMinecraft, "versions");
            if (Directory.Exists(versionsDir))
            {
                foreach (var dir in SafeEnumerateDirectories(versionsDir))
                {
                    ct.ThrowIfCancellationRequested();
                    var hasPackContent = Directory.Exists(Path.Combine(dir, "mods")) ||
                                         Directory.Exists(Path.Combine(dir, "saves")) ||
                                         Directory.Exists(Path.Combine(dir, "config"));
                    if (!hasPackContent) continue;

                    var folderName = Path.GetFileName(dir);
                    var (mcVer, loader) = InferVersionAndLoaderFromFolder(dir, folderName);
                    TryAdd(new DetectedExternalInstance("TLauncher", folderName, dir, mcVer, loader));
                }
            }

            // 6. Standard .minecraft folder
            if (Directory.Exists(dotMinecraft))
            {
                var hasAnyData = Directory.Exists(Path.Combine(dotMinecraft, "saves")) ||
                                 Directory.Exists(Path.Combine(dotMinecraft, "mods")) ||
                                 File.Exists(Path.Combine(dotMinecraft, "options.txt"));
                if (hasAnyData)
                {
                    var (mcVer, loader) = InferVersionAndLoaderFromFolder(dotMinecraft, ".minecraft");
                    TryAdd(new DetectedExternalInstance(".minecraft", "Стандартный .minecraft", dotMinecraft, mcVer, loader));
                }
            }

            return found;
        }, ct);
    }

    public async Task<Instance> ImportAsync(DetectedExternalInstance source, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Directory.Exists(source.RootPath))
            throw new DirectoryNotFoundException($"Папка исходной сборки не найдена: {source.RootPath}");

        progress?.Report(5);

        var existingInstances = await _instanceRepository.GetAllInstancesAsync(ct).ConfigureAwait(false);
        var uniqueName = EnsureUniqueName(source.Name, existingInstances);
        var folderName = _pathService.ResolveUniqueInstanceFolderName(uniqueName);

        var mcVersion = string.IsNullOrWhiteSpace(source.MinecraftVersion) ? "1.21.4" : source.MinecraftVersion;
        string? loaderVersion = null;

        // Try reading exact loader version if source is inside Prism/MultiMC or CurseForge or ATLauncher
        var parentDir = Directory.GetParent(source.RootPath)?.FullName;
        if (!string.IsNullOrWhiteSpace(parentDir) && File.Exists(Path.Combine(parentDir, "mmc-pack.json")))
        {
            var (_, _, lv) = ParseMmcPack(Path.Combine(parentDir, "mmc-pack.json"));
            loaderVersion = lv;
        }
        else if (File.Exists(Path.Combine(source.RootPath, "minecraftinstance.json")))
        {
            loaderVersion = ParseCurseForgeLoaderVersion(Path.Combine(source.RootPath, "minecraftinstance.json"));
        }

        var instance = new Instance
        {
            Name = uniqueName,
            FolderName = folderName,
            MinecraftVersion = mcVersion,
            LoaderType = source.LoaderType,
            LoaderVersion = loaderVersion,
            SyncSettingsEnabled = _settingsStore.Current.SyncNewInstancesByDefault,
            SortOrder = existingInstances.Count
        };

        var targetGameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(targetGameDir);

        // Gather files to copy (only gameplay/user files, never gigabytes of external libraries/assets)
        var copyPairs = new List<(string Source, string Dest)>();

        foreach (var rootFile in UserDataRootFiles)
        {
            var srcFile = Path.Combine(source.RootPath, rootFile);
            if (File.Exists(srcFile))
                copyPairs.Add((srcFile, Path.Combine(targetGameDir, rootFile)));
        }

        foreach (var subDir in UserDataSubDirectories)
        {
            var srcDir = Path.Combine(source.RootPath, subDir);
            if (!Directory.Exists(srcDir)) continue;
            foreach (var file in SafeEnumerateFiles(srcDir))
            {
                if (Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                    continue;
                var rel = Path.GetRelativePath(source.RootPath, file);
                copyPairs.Add((file, Path.Combine(targetGameDir, rel)));
            }
        }

        progress?.Report(15);

        await Task.Run(() =>
        {
            var total = Math.Max(1, copyPairs.Count);
            for (var i = 0; i < copyPairs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (src, dst) = copyPairs[i];
                var dir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
                File.Copy(src, dst, overwrite: true);

                if (i % 10 == 0 || i == copyPairs.Count - 1)
                    progress?.Report(15.0 + 80.0 * (i + 1) / total);
            }
        }, ct).ConfigureAwait(false);

        await _instanceRepository.UpsertInstanceAsync(instance, ct).ConfigureAwait(false);
        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
        progress?.Report(100);
        return instance;
    }

    public async Task<Instance> ImportArchiveAsync(string archivePath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            throw new FileNotFoundException("Архив сборки не найден.", archivePath);

        progress?.Report(5);

        using var zip = ZipFile.OpenRead(archivePath);

        // 1. Modrinth .mrpack (contains modrinth.index.json)
        if (zip.GetEntry("modrinth.index.json") is not null)
            return await ImportMrpackArchiveAsync(zip, archivePath, progress, ct).ConfigureAwait(false);

        // 2. CurseForge .zip modpack (contains manifest.json)
        if (zip.GetEntry("manifest.json") is not null)
            return await ImportCurseForgeZipAsync(zip, archivePath, progress, ct).ConfigureAwait(false);

        // 3. Prism / MultiMC exported .zip (contains mmc-pack.json or instance.cfg)
        var mmcEntry = zip.Entries.FirstOrDefault(e =>
            e.FullName.Equals("mmc-pack.json", StringComparison.OrdinalIgnoreCase) ||
            e.FullName.EndsWith("/mmc-pack.json", StringComparison.OrdinalIgnoreCase));
        if (mmcEntry is not null)
            return await ImportPrismZipAsync(zip, mmcEntry, archivePath, progress, ct).ConfigureAwait(false);

        // 4. Wyden portable .zip (contains instance.json or raw mods/config/saves)
        return await ImportGenericZipAsync(zip, archivePath, progress, ct).ConfigureAwait(false);
    }

    private async Task<Instance> ImportMrpackArchiveAsync(ZipArchive zip, string archivePath, IProgress<double>? progress, CancellationToken ct)
    {
        var indexEntry = zip.GetEntry("modrinth.index.json")!;
        using var reader = new StreamReader(indexEntry.Open());
        using var doc = JsonDocument.Parse(await reader.ReadToEndAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;

        var packName = root.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String
            ? np.GetString()
            : Path.GetFileNameWithoutExtension(archivePath);

        var mcVersion = "1.21.4";
        var loader = ModLoaderType.Vanilla;
        string? loaderVer = null;

        if (root.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
        {
            if (deps.TryGetProperty("minecraft", out var mcv)) mcVersion = mcv.GetString() ?? mcVersion;
            if (deps.TryGetProperty("quilt-loader", out var ql)) { loader = ModLoaderType.Quilt; loaderVer = ql.GetString(); }
            else if (deps.TryGetProperty("fabric-loader", out var fl)) { loader = ModLoaderType.Fabric; loaderVer = fl.GetString(); }
            else if (deps.TryGetProperty("neoforge", out var nf)) { loader = ModLoaderType.NeoForge; loaderVer = nf.GetString(); }
            else if (deps.TryGetProperty("forge", out var fg)) { loader = ModLoaderType.Forge; loaderVer = fg.GetString(); }
        }

        var existing = await _instanceRepository.GetAllInstancesAsync(ct).ConfigureAwait(false);
        var uniqueName = EnsureUniqueName(packName ?? "Modrinth Pack", existing);

        var instance = new Instance
        {
            Name = uniqueName,
            FolderName = _pathService.ResolveUniqueInstanceFolderName(uniqueName),
            MinecraftVersion = mcVersion,
            LoaderType = loader,
            LoaderVersion = loaderVer,
            SyncSettingsEnabled = _settingsStore.Current.SyncNewInstancesByDefault,
            SortOrder = existing.Count
        };

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(gameDir);

        // Download files[] via AssetPool + Hardlink (respecting env.client != unsupported and ZipSlipGuard)
        var downloads = new List<(string RelPath, string Url, string? Sha512, string? Sha1)>();
        if (root.TryGetProperty("files", out var filesArr) && filesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in filesArr.EnumerateArray())
            {
                if (f.TryGetProperty("env", out var envEl) && envEl.ValueKind == JsonValueKind.Object &&
                    envEl.TryGetProperty("client", out var clientEnv) &&
                    string.Equals(clientEnv.GetString(), "unsupported", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relPath = f.TryGetProperty("path", out var pp) ? pp.GetString() : null;
                if (string.IsNullOrWhiteSpace(relPath)) continue;

                string? url = null;
                if (f.TryGetProperty("downloads", out var dlArr) && dlArr.ValueKind == JsonValueKind.Array && dlArr.GetArrayLength() > 0)
                    url = dlArr[0].GetString();
                if (string.IsNullOrWhiteSpace(url)) continue;

                string? sha512 = null;
                string? sha1 = null;
                if (f.TryGetProperty("hashes", out var hEl) && hEl.ValueKind == JsonValueKind.Object)
                {
                    if (hEl.TryGetProperty("sha512", out var s512)) sha512 = s512.GetString();
                    if (hEl.TryGetProperty("sha1", out var s1)) sha1 = s1.GetString();
                }

                downloads.Add((relPath, url, sha512, sha1));
            }
        }

        using var gate = new SemaphoreSlim(4, 4);
        var doneCount = 0;
        var tasks = downloads.Select(async item =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var safeDest = ZipSlipGuard.GetSafeExtractPath(gameDir, item.RelPath);
                var pooled = await _assetPool.EnsureDownloadedToPoolAsync(item.Url, item.Sha512, item.Sha1, Path.GetFileName(item.RelPath), null, null, ct).ConfigureAwait(false);
                _fileLink.LinkOrCopy(pooled.PoolPath, safeDest);
                var n = Interlocked.Increment(ref doneCount);
                progress?.Report(10.0 + 65.0 * n / Math.Max(1, downloads.Count));
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Extract overrides/ and client-overrides/ safely with ZipSlipGuard
        ExtractPrefixedEntriesSafely(zip, gameDir, "overrides/", ct);
        ExtractPrefixedEntriesSafely(zip, gameDir, "client-overrides/", ct);

        await _instanceRepository.UpsertInstanceAsync(instance, ct).ConfigureAwait(false);
        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
        progress?.Report(100);
        return instance;
    }

    private async Task<Instance> ImportCurseForgeZipAsync(ZipArchive zip, string archivePath, IProgress<double>? progress, CancellationToken ct)
    {
        var manifestEntry = zip.GetEntry("manifest.json")!;
        using var reader = new StreamReader(manifestEntry.Open());
        using var doc = JsonDocument.Parse(await reader.ReadToEndAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;

        var packName = root.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String
            ? np.GetString()
            : Path.GetFileNameWithoutExtension(archivePath);
        var overridesFolder = root.TryGetProperty("overrides", out var ov) && ov.ValueKind == JsonValueKind.String
            ? ov.GetString() ?? "overrides"
            : "overrides";

        var mcVersion = "1.21.4";
        var loader = ModLoaderType.Vanilla;
        string? loaderVer = null;

        if (root.TryGetProperty("minecraft", out var mcEl) && mcEl.ValueKind == JsonValueKind.Object)
        {
            if (mcEl.TryGetProperty("version", out var vEl)) mcVersion = vEl.GetString() ?? mcVersion;
            if (mcEl.TryGetProperty("modLoaders", out var loadersArr) && loadersArr.ValueKind == JsonValueKind.Array && loadersArr.GetArrayLength() > 0)
            {
                var loaderId = loadersArr[0].TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                (loader, loaderVer) = ParseLoaderIdString(loaderId);
            }
        }

        var existing = await _instanceRepository.GetAllInstancesAsync(ct).ConfigureAwait(false);
        var uniqueName = EnsureUniqueName(packName ?? "CurseForge Pack", existing);

        var instance = new Instance
        {
            Name = uniqueName,
            FolderName = _pathService.ResolveUniqueInstanceFolderName(uniqueName),
            MinecraftVersion = mcVersion,
            LoaderType = loader,
            LoaderVersion = loaderVer,
            SyncSettingsEnabled = _settingsStore.Current.SyncNewInstancesByDefault,
            SortOrder = existing.Count
        };

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(Path.Combine(gameDir, "mods"));

        // Download CurseForge manifest files[] if CurseForge API key is configured
        if (_curseForge.IsConfigured &&
            root.TryGetProperty("files", out var filesArr) &&
            filesArr.ValueKind == JsonValueKind.Array)
        {
            var fileRefs = new List<(int ProjectId, int FileId)>();
            foreach (var f in filesArr.EnumerateArray())
            {
                if (f.TryGetProperty("projectID", out var pid) && f.TryGetProperty("fileID", out var fid))
                    fileRefs.Add((pid.GetInt32(), fid.GetInt32()));
            }

            var headers = _curseForge.GetDownloadHeaders();
            using var gate = new SemaphoreSlim(4, 4);
            var done = 0;

            var tasks = fileRefs.Select(async pair =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var fileInfo = await _curseForge.GetFileByIdAsync(pair.ProjectId, pair.FileId, ct).ConfigureAwait(false);
                    if (fileInfo is not null && !string.IsNullOrWhiteSpace(fileInfo.DownloadUrl))
                    {
                        var pooled = await _assetPool.EnsureDownloadedToPoolAsync(fileInfo.DownloadUrl, fileInfo.Sha512, fileInfo.Sha1, fileInfo.FileName, headers, null, ct).ConfigureAwait(false);
                        var safeDest = ZipSlipGuard.GetSafeExtractPath(Path.Combine(gameDir, "mods"), fileInfo.FileName);
                        _fileLink.LinkOrCopy(pooled.PoolPath, safeDest);
                    }
                }
                catch
                {
                    // Skip individual blocked/unavailable files cleanly
                }
                finally
                {
                    var n = Interlocked.Increment(ref done);
                    progress?.Report(10.0 + 65.0 * n / Math.Max(1, fileRefs.Count));
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        ExtractPrefixedEntriesSafely(zip, gameDir, overridesFolder.TrimEnd('/') + "/", ct);

        await _instanceRepository.UpsertInstanceAsync(instance, ct).ConfigureAwait(false);
        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
        progress?.Report(100);
        return instance;
    }

    private async Task<Instance> ImportPrismZipAsync(ZipArchive zip, ZipArchiveEntry mmcEntry, string archivePath, IProgress<double>? progress, CancellationToken ct)
    {
        var prefix = mmcEntry.FullName[..^"mmc-pack.json".Length];
        string? name = null;
        var cfgEntry = zip.GetEntry($"{prefix}instance.cfg");
        if (cfgEntry is not null)
        {
            using var sr = new StreamReader(cfgEntry.Open());
            var cfgText = await sr.ReadToEndAsync(ct).ConfigureAwait(false);
            foreach (var line in cfgText.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("name=", StringComparison.OrdinalIgnoreCase))
                {
                    name = trimmed[5..].Trim();
                    break;
                }
            }
        }

        string mcVer = "1.21.4";
        var loader = ModLoaderType.Vanilla;
        string? loaderVer = null;

        using (var sr = new StreamReader(mmcEntry.Open()))
        {
            (mcVer, loader, loaderVer) = ParseMmcPackJson(await sr.ReadToEndAsync(ct).ConfigureAwait(false));
        }

        var existing = await _instanceRepository.GetAllInstancesAsync(ct).ConfigureAwait(false);
        var uniqueName = EnsureUniqueName(name ?? Path.GetFileNameWithoutExtension(archivePath), existing);

        var instance = new Instance
        {
            Name = uniqueName,
            FolderName = _pathService.ResolveUniqueInstanceFolderName(uniqueName),
            MinecraftVersion = mcVer,
            LoaderType = loader,
            LoaderVersion = loaderVer,
            SyncSettingsEnabled = _settingsStore.Current.SyncNewInstancesByDefault,
            SortOrder = existing.Count
        };

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(gameDir);

        ExtractPrefixedEntriesSafely(zip, gameDir, $"{prefix}.minecraft/", ct);
        ExtractPrefixedEntriesSafely(zip, gameDir, $"{prefix}minecraft/", ct);

        await _instanceRepository.UpsertInstanceAsync(instance, ct).ConfigureAwait(false);
        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
        progress?.Report(100);
        return instance;
    }

    private async Task<Instance> ImportGenericZipAsync(ZipArchive zip, string archivePath, IProgress<double>? progress, CancellationToken ct)
    {
        var name = Path.GetFileNameWithoutExtension(archivePath);
        var mcVer = "1.21.4";
        var loader = ModLoaderType.Vanilla;
        string? loaderVer = null;

        var manifestEntry = zip.GetEntry("instance.json");
        if (manifestEntry is not null)
        {
            try
            {
                using var sr = new StreamReader(manifestEntry.Open());
                var manifest = JsonSerializer.Deserialize<InstanceManifest>(await sr.ReadToEndAsync(ct).ConfigureAwait(false));
                if (manifest is not null)
                {
                    if (!string.IsNullOrWhiteSpace(manifest.Name)) name = manifest.Name;
                    if (!string.IsNullOrWhiteSpace(manifest.McVersion)) mcVer = manifest.McVersion;
                    loader = manifest.Loader.ToLowerInvariant() switch
                    {
                        "fabric" => ModLoaderType.Fabric,
                        "quilt" => ModLoaderType.Quilt,
                        "forge" => ModLoaderType.Forge,
                        "neoforge" => ModLoaderType.NeoForge,
                        _ => ModLoaderType.Vanilla
                    };
                    loaderVer = manifest.LoaderVersion;
                }
            }
            catch
            {
                // Ignore non-Wyden instance.json
            }
        }

        var existing = await _instanceRepository.GetAllInstancesAsync(ct).ConfigureAwait(false);
        var uniqueName = EnsureUniqueName(name, existing);

        var instance = new Instance
        {
            Name = uniqueName,
            FolderName = _pathService.ResolveUniqueInstanceFolderName(uniqueName),
            MinecraftVersion = mcVer,
            LoaderType = loader,
            LoaderVersion = loaderVer,
            SyncSettingsEnabled = _settingsStore.Current.SyncNewInstancesByDefault,
            SortOrder = existing.Count
        };

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(gameDir);

        var entries = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name) && !e.FullName.Equals("instance.json", StringComparison.OrdinalIgnoreCase)).ToList();
        for (var i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries[i];
            var destPath = ZipSlipGuard.GetSafeExtractPath(gameDir, entry.FullName);
            var dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            entry.ExtractToFile(destPath, overwrite: true);

            if (i % 10 == 0 || i == entries.Count - 1)
                progress?.Report(10.0 + 85.0 * (i + 1) / Math.Max(1, entries.Count));
        }

        await _instanceRepository.UpsertInstanceAsync(instance, ct).ConfigureAwait(false);
        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
        progress?.Report(100);
        return instance;
    }

    private static void ExtractPrefixedEntriesSafely(ZipArchive zip, string destRoot, string prefix, CancellationToken ct)
    {
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name)) continue;

            var normalized = entry.FullName.Replace('\\', '/');
            if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

            var relative = normalized[prefix.Length..].TrimStart('/');
            if (string.IsNullOrWhiteSpace(relative)) continue;

            var destPath = ZipSlipGuard.GetSafeExtractPath(destRoot, relative);
            var dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            entry.ExtractToFile(destPath, overwrite: true);
        }
    }

    private static string EnsureUniqueName(string rawName, IReadOnlyList<Instance> existing)
    {
        var baseName = string.IsNullOrWhiteSpace(rawName) ? "Импортированная сборка" : rawName.Trim();
        var used = new HashSet<string>(existing.Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(baseName)) return baseName;

        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{baseName} ({i})";
            if (!used.Contains(candidate)) return candidate;
        }
        return $"{baseName} ({Guid.NewGuid().ToString("N")[..4]})";
    }

    private static string? ParsePrismInstanceName(string cfgPath)
    {
        if (!File.Exists(cfgPath)) return null;
        try
        {
            foreach (var line in File.ReadLines(cfgPath))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("name=", StringComparison.OrdinalIgnoreCase))
                    return trimmed[5..].Trim();
            }
        }
        catch { /* ignore */ }
        return null;
    }

    private static string ResolvePrismGameDir(string instanceRoot)
    {
        var dotMc = Path.Combine(instanceRoot, ".minecraft");
        if (Directory.Exists(dotMc)) return dotMc;
        var mc = Path.Combine(instanceRoot, "minecraft");
        if (Directory.Exists(mc)) return mc;
        return instanceRoot;
    }

    private static (string McVersion, ModLoaderType Loader, string? LoaderVersion) ParseMmcPack(string packPath)
    {
        if (!File.Exists(packPath)) return ("1.21.4", ModLoaderType.Vanilla, null);
        try
        {
            return ParseMmcPackJson(File.ReadAllText(packPath));
        }
        catch
        {
            return ("1.21.4", ModLoaderType.Vanilla, null);
        }
    }

    private static (string McVersion, ModLoaderType Loader, string? LoaderVersion) ParseMmcPackJson(string json)
    {
        var mcVer = "1.21.4";
        var loader = ModLoaderType.Vanilla;
        string? loaderVer = null;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("components", out var comps) && comps.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in comps.EnumerateArray())
            {
                var uid = c.TryGetProperty("uid", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                var ver = c.TryGetProperty("version", out var v) ? v.GetString() : null;
                if (uid.Equals("net.minecraft", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(ver))
                    mcVer = ver;
                else if (uid.Equals("org.quiltmc.quilt-loader", StringComparison.OrdinalIgnoreCase))
                    (loader, loaderVer) = (ModLoaderType.Quilt, ver);
                else if (uid.Equals("net.fabricmc.fabric-loader", StringComparison.OrdinalIgnoreCase))
                    (loader, loaderVer) = (ModLoaderType.Fabric, ver);
                else if (uid.Equals("net.neoforged", StringComparison.OrdinalIgnoreCase))
                    (loader, loaderVer) = (ModLoaderType.NeoForge, ver);
                else if (uid.Equals("net.minecraftforge", StringComparison.OrdinalIgnoreCase))
                    (loader, loaderVer) = (ModLoaderType.Forge, ver);
            }
        }

        return (mcVer, loader, loaderVer);
    }

    private static (string Name, string McVersion, ModLoaderType Loader) ParseCurseForgeInstanceJson(string metaPath, string fallbackName)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? fallbackName : fallbackName;
            var mcVer = root.TryGetProperty("gameVersion", out var gv) && gv.ValueKind == JsonValueKind.String ? gv.GetString() ?? "1.21.4" : "1.21.4";
            var loader = ModLoaderType.Vanilla;
            if (root.TryGetProperty("baseModLoader", out var bml) && bml.ValueKind == JsonValueKind.Object &&
                bml.TryGetProperty("name", out var bmlName) && bmlName.ValueKind == JsonValueKind.String)
            {
                (loader, _) = ParseLoaderIdString(bmlName.GetString() ?? string.Empty);
            }
            return (name, mcVer, loader);
        }
        catch
        {
            return (fallbackName, "1.21.4", ModLoaderType.Vanilla);
        }
    }

    private static string? ParseCurseForgeLoaderVersion(string metaPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            if (doc.RootElement.TryGetProperty("baseModLoader", out var bml) && bml.ValueKind == JsonValueKind.Object &&
                bml.TryGetProperty("forgeVersion", out var fv) && fv.ValueKind == JsonValueKind.String)
            {
                return fv.GetString();
            }
        }
        catch { /* ignore */ }
        return null;
    }

    private static (string Name, string McVersion, ModLoaderType Loader) ParseAtLauncherInstanceJson(string metaPath, string fallbackName)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;
            var mcVer = root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() ?? "1.21.4" : "1.21.4";
            var name = fallbackName;
            var loader = ModLoaderType.Vanilla;

            if (root.TryGetProperty("launcher", out var l) && l.ValueKind == JsonValueKind.Object)
            {
                if (l.TryGetProperty("name", out var ln) && ln.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ln.GetString()))
                    name = ln.GetString()!;
                if (l.TryGetProperty("loaderVersion", out var lv) && lv.ValueKind == JsonValueKind.Object &&
                    lv.TryGetProperty("type", out var lt) && lt.ValueKind == JsonValueKind.String)
                {
                    (loader, _) = ParseLoaderIdString(lt.GetString() ?? string.Empty);
                }
            }
            return (name, mcVer, loader);
        }
        catch
        {
            return (fallbackName, "1.21.4", ModLoaderType.Vanilla);
        }
    }

    private static (string McVersion, ModLoaderType Loader) InferVersionAndLoaderFromFolder(string dir, string folderName)
    {
        var loader = ModLoaderType.Vanilla;
        var lower = folderName.ToLowerInvariant();
        if (lower.Contains("neoforge")) loader = ModLoaderType.NeoForge;
        else if (lower.Contains("quilt")) loader = ModLoaderType.Quilt;
        else if (lower.Contains("fabric")) loader = ModLoaderType.Fabric;
        else if (lower.Contains("forge")) loader = ModLoaderType.Forge;

        var verMatch = McVersionRegex.Match(folderName);
        var mcVer = verMatch.Success ? verMatch.Value : "1.21.4";

        // Check TLauncher / Vanilla version json inside folder
        var jsonFile = Path.Combine(dir, $"{folderName}.json");
        if (File.Exists(jsonFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(jsonFile));
                if (doc.RootElement.TryGetProperty("inheritsFrom", out var inh) && inh.ValueKind == JsonValueKind.String)
                    mcVer = inh.GetString() ?? mcVer;
            }
            catch { /* ignore */ }
        }

        // If mods exist and loader still Vanilla, infer from first jar metadata
        if (loader == ModLoaderType.Vanilla && Directory.Exists(Path.Combine(dir, "mods")))
        {
            var firstJar = Directory.EnumerateFiles(Path.Combine(dir, "mods"), "*.jar").FirstOrDefault();
            if (firstJar is not null)
            {
                try
                {
                    using var z = ZipFile.OpenRead(firstJar);
                    if (z.GetEntry("quilt.mod.json") is not null) loader = ModLoaderType.Quilt;
                    else if (z.GetEntry("fabric.mod.json") is not null) loader = ModLoaderType.Fabric;
                    else if (z.GetEntry("META-INF/neoforge.mods.toml") is not null) loader = ModLoaderType.NeoForge;
                    else if (z.GetEntry("META-INF/mods.toml") is not null || z.GetEntry("mcmod.info") is not null) loader = ModLoaderType.Forge;
                }
                catch { /* ignore */ }
            }
        }

        return (mcVer, loader);
    }

    private static (ModLoaderType Loader, string? Version) ParseLoaderIdString(string raw)
    {
        var lower = raw.ToLowerInvariant();
        if (lower.StartsWith("neoforge"))
            return (ModLoaderType.NeoForge, raw.Contains('-') ? raw[(raw.IndexOf('-') + 1)..] : null);
        if (lower.StartsWith("quilt"))
            return (ModLoaderType.Quilt, raw.Contains('-') ? raw[(raw.IndexOf('-') + 1)..] : null);
        if (lower.StartsWith("fabric"))
            return (ModLoaderType.Fabric, raw.Contains('-') ? raw[(raw.IndexOf('-') + 1)..] : null);
        if (lower.StartsWith("forge"))
            return (ModLoaderType.Forge, raw.Contains('-') ? raw[(raw.IndexOf('-') + 1)..] : null);
        return (ModLoaderType.Vanilla, null);
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        try { return Directory.EnumerateDirectories(path).ToList(); }
        catch { return []; }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string path)
    {
        try { return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).ToList(); }
        catch { return []; }
    }
}
