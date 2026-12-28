using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Helpers;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Loaders;
using Microsoft.Data.Sqlite;

namespace Wyden.Infrastructure.Minecraft;

public sealed class VanillaGameLauncher : IGameLauncher
{
    private const string ResourcesBaseUrl = "https://resources.download.minecraft.net";
    private const int MaxBufferedLogs = 3000;

    private readonly IPathService _pathService;
    private readonly ISettingsStore _settingsStore;
    private readonly IMinecraftVersionCatalog _versionCatalog;
    private readonly IDownloadManager _downloadManager;
    private readonly IJavaManager _javaManager;
    private readonly IModLoaderService _modLoaderService;
    private readonly IAuthSessionService _authSessionService;
    private readonly IInstanceRepository _instanceRepository;
    private readonly IInstanceManifestService _manifestService;
    private readonly IPresenceService _presenceService;
    private readonly ISettingsSyncService _settingsSync;
    private readonly ILauncherDatabase _database;
    private readonly IFileLinkService _fileLinkService;
    private readonly ISkinModService _skinModService;

    private readonly ConcurrentDictionary<string, Process> _runningProcesses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WindowsProcessJob> _runningJobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _userKilledInstances = new(StringComparer.Ordinal);
    private readonly object _logsLock = new();
    private readonly List<GameLogLine> _recentLogs = [];
    private readonly Lock _postExitSyncLock = new();
    private Task _pendingPostExitSyncTask = Task.CompletedTask;

    public VanillaGameLauncher(
        IPathService pathService,
        ISettingsStore settingsStore,
        IMinecraftVersionCatalog versionCatalog,
        IDownloadManager downloadManager,
        IJavaManager javaManager,
        IModLoaderService modLoaderService,
        IAuthSessionService authSessionService,
        IInstanceRepository instanceRepository,
        IInstanceManifestService manifestService,
        IPresenceService presenceService,
        ISettingsSyncService settingsSync,
        ILauncherDatabase database,
        IFileLinkService fileLinkService,
        ISkinModService skinModService)
    {
        _pathService = pathService;
        _settingsStore = settingsStore;
        _versionCatalog = versionCatalog;
        _downloadManager = downloadManager;
        _javaManager = javaManager;
        _modLoaderService = modLoaderService;
        _authSessionService = authSessionService;
        _instanceRepository = instanceRepository;
        _manifestService = manifestService;
        _presenceService = presenceService;
        _settingsSync = settingsSync;
        _database = database;
        _fileLinkService = fileLinkService;
        _skinModService = skinModService;
    }

    public event EventHandler<GameLogLine>? LogReceived;
    public event EventHandler<GameLaunchProgress>? LaunchProgressChanged;
    public event EventHandler<GameExitedEventArgs>? GameExited;

    public bool IsRunning(string instanceId) =>
        _runningProcesses.TryGetValue(instanceId, out var proc) && !SafeHasExited(proc);

    public IReadOnlyList<string> GetRunningInstanceIds() =>
        _runningProcesses.Where(kv => !SafeHasExited(kv.Value)).Select(kv => kv.Key).ToList();

    private static bool SafeHasExited(Process proc)
    {
        try { return proc.HasExited; }
        catch (ObjectDisposedException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    public IReadOnlyList<GameLogLine> GetRecentLogs()
    {
        lock (_logsLock)
            return _recentLogs.ToList();
    }

    public void ClearLogs()
    {
        lock (_logsLock)
            _recentLogs.Clear();
    }

    public Task KillAsync(string instanceId, CancellationToken ct = default)
    {
        if (_runningProcesses.TryGetValue(instanceId, out var proc))
        {
            try
            {
                if (!proc.HasExited)
                {
                    _userKilledInstances[instanceId] = 1;
                    EmitLauncherLog($"Принудительное завершение процесса (PID {proc.Id})...", GameLogLevel.Warn);
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                EmitLauncherLog($"Не удалось завершить процесс: {ex.Message}", GameLogLevel.Error);
            }
        }

        if (_runningJobs.TryRemove(instanceId, out var job))
            job.TerminateRemainingChildrenAndDispose();

        return Task.CompletedTask;
    }

    public async Task LaunchAsync(GameLaunchOptions options, IProgress<string>? statusProgress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var instance = options.Instance;
        var account = options.Account;

        if (IsRunning(instance.Id))
            throw new InvalidOperationException($"Сборка «{instance.Name}» уже запущена.");

        void Report(string stage, double percent, string? detail = null, bool indeterminate = false)
        {
            statusProgress?.Report(string.IsNullOrWhiteSpace(detail) ? stage : $"{stage} — {detail}");
            LaunchProgressChanged?.Invoke(this, new GameLaunchProgress(instance.Id, stage, percent, detail, indeterminate));
        }

        var launchPrepSw = Stopwatch.StartNew();
        var loaderSummary = instance.LoaderType == ModLoaderType.Vanilla
            ? "Vanilla"
            : $"{instance.LoaderType} {instance.LoaderVersion ?? "latest"}";
        EmitLauncherLog($"Подготовка запуска «{instance.Name}» (Minecraft {instance.MinecraftVersion}, {loaderSummary}, аккаунт {account.Username})...");

        // Ensure isolated instance folders exist (named after instance name)
        _pathService.EnsureDirectoriesExist();
        var folderKey = _pathService.MigrateLegacyInstanceFolderIfNeeded(instance.Id, instance.Name, instance.FolderName);
        if (!string.Equals(instance.FolderName, folderKey, StringComparison.Ordinal))
            instance.FolderName = folderKey;

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        ValidateFreeDiskSpace(gameDir);
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(Path.Combine(gameDir, "mods"));
        Directory.CreateDirectory(Path.Combine(gameDir, "config"));
        Directory.CreateDirectory(Path.Combine(gameDir, "saves"));
        Directory.CreateDirectory(Path.Combine(gameDir, "resourcepacks"));
        Directory.CreateDirectory(Path.Combine(gameDir, "shaderpacks"));
        Directory.CreateDirectory(Path.Combine(gameDir, "screenshots"));
        Directory.CreateDirectory(Path.Combine(gameDir, "logs"));

        // Prepare CustomSkinLoader config & local offline skin PNG if CustomSkinLoader is installed
        try
        {
            await _skinModService.PrepareSkinModConfigBeforeLaunchAsync(
                instance,
                account,
                msg => EmitLauncherLog(msg),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            EmitLauncherLog($"Не удалось обновить конфигурацию CustomSkinLoader: {ex.Message}", GameLogLevel.Warn);
        }

        // Fetch & parse base Mojang version metadata JSON
        Report("Загрузка метаданных Mojang...", 4, instance.MinecraftVersion, indeterminate: true);
        var baseVersionJsonPath = await _versionCatalog.EnsureVersionJsonAsync(instance.MinecraftVersion, ct).ConfigureAwait(false);
        var baseVersionJsonText = await File.ReadAllTextAsync(baseVersionJsonPath, ct).ConfigureAwait(false);
        var baseMeta = ParseVersionMetadata(baseVersionJsonText);
        EmitLauncherLog($"Базовые метаданные загружены: {baseMeta.Id} (требуется Java {baseMeta.RequiredJavaMajor}).");

        // Start auth token preparation in parallel with Java/libraries/assets verification to hide HTTP latency
        var authSessionTask = _authSessionService.PrepareLaunchSessionAsync(account, msg => EmitLauncherLog(msg), ct);
        _ = authSessionTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        // Resolve Java + verify/download Vanilla client JAR + asset index in parallel
        Report($"Подготовка Java {baseMeta.RequiredJavaMajor} и клиента...", 10, null, indeterminate: true);
        var baseVersionDir = Path.Combine(_pathService.VersionsDirectory, baseMeta.Id);
        Directory.CreateDirectory(baseVersionDir);
        var clientJarPath = Path.Combine(baseVersionDir, $"{baseMeta.Id}.jar");

        var javaTask = ResolveJavaExecutableAsync(
            instance,
            baseMeta.RequiredJavaMajor,
            new Progress<double>(p => Report($"Загрузка Java {baseMeta.RequiredJavaMajor}...", 10 + p * 0.16, $"{p:0}%")),
            ct);

        Task clientJarTask = Task.CompletedTask;
        if (!string.IsNullOrWhiteSpace(baseMeta.ClientJarUrl))
        {
            clientJarTask = Task.Run(async () =>
            {
                TrySeedClientJarFromExternalCaches(baseMeta.Id, clientJarPath, baseMeta.ClientJarSize);
                await _downloadManager.DownloadFileAsync(new DownloadTaskItem
                {
                    Title = $"Minecraft {baseMeta.Id} client.jar",
                    Url = baseMeta.ClientJarUrl,
                    DestinationPath = clientJarPath,
                    ExpectedSha1 = baseMeta.ClientJarSha1,
                    TotalBytes = baseMeta.ClientJarSize
                }, new Progress<double>(p => Report("Загрузка клиента Minecraft...", 27 + p * 0.06, $"{p:0}%")), ct).ConfigureAwait(false);
            }, ct);
        }

        Task assetIndexPrefetchTask = Task.CompletedTask;
        if (baseMeta.AssetIndex is not null)
        {
            var baseIndexPath = Path.Combine(_pathService.AssetsDirectory, "indexes", $"{baseMeta.AssetIndex.Id}.json");
            assetIndexPrefetchTask = _downloadManager.DownloadFileAsync(new DownloadTaskItem
            {
                Title = $"Asset Index {baseMeta.AssetIndex.Id}",
                Url = baseMeta.AssetIndex.Url,
                DestinationPath = baseIndexPath,
                ExpectedSha1 = baseMeta.AssetIndex.Sha1,
                TotalBytes = baseMeta.AssetIndex.Size
            }, null, ct);
        }

        await Task.WhenAll(javaTask, clientJarTask, assetIndexPrefetchTask).ConfigureAwait(false);
        var javaExePath = await javaTask.ConfigureAwait(false);
        EmitLauncherLog($"Java готова: {javaExePath}");

        // Install mod loader (Fabric / Forge / NeoForge) & merge inheritsFrom profile metadata
        var versionMeta = baseMeta;
        if (instance.LoaderType != ModLoaderType.Vanilla)
        {
            Report($"Подготовка загрузчика {instance.LoaderType}...", 34, instance.LoaderVersion ?? "latest", indeterminate: true);
            var loaderResult = await _modLoaderService.EnsureInstalledAsync(
                instance,
                clientJarPath,
                javaExePath,
                new Progress<ModLoaderInstallProgress>(lp =>
                    Report(lp.Stage, 34 + lp.Percent * 0.16, lp.Detail)),
                msg => EmitLauncherLog(msg),
                ct).ConfigureAwait(false);

            var childJsonText = await File.ReadAllTextAsync(loaderResult.VersionJsonPath, ct).ConfigureAwait(false);
            var childMeta = ParseVersionMetadata(childJsonText);
            versionMeta = MergeWithParent(baseMeta, childMeta);

            // Re-resolve Java if loader explicitly requires a newer major version than Vanilla
            if (versionMeta.RequiredJavaMajor > baseMeta.RequiredJavaMajor)
            {
                EmitLauncherLog($"Загрузчик требует Java {versionMeta.RequiredJavaMajor} — обновляем runtime...");
                javaExePath = await ResolveJavaExecutableAsync(instance, versionMeta.RequiredJavaMajor,
                    new Progress<double>(p => Report($"Загрузка Java {versionMeta.RequiredJavaMajor}...", 48, $"{p:0}%")),
                    ct).ConfigureAwait(false);
            }

            EmitLauncherLog($"Профиль загрузчика готов: {versionMeta.Id} (MainClass: {versionMeta.MainClass}).");
        }

        var effectiveVersionDir = Path.Combine(_pathService.VersionsDirectory, versionMeta.Id);
        Directory.CreateDirectory(effectiveVersionDir);

        // Evaluate merged libraries + download missing JARs + extract legacy Windows natives
        Report("Проверка библиотек...", 52, null, indeterminate: true);
        var classpathEntries = new List<string>();
        var classpathSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var libraryDownloads = new List<DownloadTaskItem>();
        var nativeJarsToExtract = new List<(string JarPath, IReadOnlyList<string> Excludes)>();

        foreach (var lib in versionMeta.Libraries)
        {
            if (!lib.IsClientRequired)
                continue;

            if (!EvaluateRules(lib.Rules, hasCustomResolution: false, hasQuickPlayMultiplayer: false))
                continue;

            if (lib.Artifact is not null)
            {
                var dest = Path.Combine(_pathService.LibrariesDirectory, lib.Artifact.Path.Replace('/', Path.DirectorySeparatorChar));
                if (!string.IsNullOrWhiteSpace(lib.Artifact.Url))
                {
                    libraryDownloads.Add(new DownloadTaskItem
                    {
                        Title = Path.GetFileName(dest),
                        Url = lib.Artifact.Url,
                        DestinationPath = dest,
                        ExpectedSha1 = lib.Artifact.Sha1,
                        TotalBytes = lib.Artifact.Size
                    });
                }

                if (classpathSeen.Add(dest))
                    classpathEntries.Add(dest);
            }

            if (lib.WindowsNativeArtifact is not null)
            {
                var dest = Path.Combine(_pathService.LibrariesDirectory, lib.WindowsNativeArtifact.Path.Replace('/', Path.DirectorySeparatorChar));
                if (!string.IsNullOrWhiteSpace(lib.WindowsNativeArtifact.Url))
                {
                    libraryDownloads.Add(new DownloadTaskItem
                    {
                        Title = Path.GetFileName(dest),
                        Url = lib.WindowsNativeArtifact.Url,
                        DestinationPath = dest,
                        ExpectedSha1 = lib.WindowsNativeArtifact.Sha1,
                        TotalBytes = lib.WindowsNativeArtifact.Size
                    });
                }

                nativeJarsToExtract.Add((dest, lib.ExtractExcludes));
            }
        }

        if (libraryDownloads.Count > 0)
        {
            var missingLibs = libraryDownloads.Where(t => !File.Exists(t.DestinationPath)).ToList();
            if (missingLibs.Count > 0)
            {
                var seededLibs = await Task.Run(() => TrySeedBatchFromExternalCaches(missingLibs, _pathService.LibrariesDirectory, isAssets: false), ct).ConfigureAwait(false);
                if (seededLibs > 0)
                    EmitLauncherLog($"Повторно использовано библиотек из локального кэша других лаунчеров: {seededLibs}.");
            }

            await _downloadManager.DownloadBatchAsync(
                $"Библиотеки {versionMeta.Id}",
                libraryDownloads,
                new Progress<DownloadBatchProgress>(bp =>
                    Report("Загрузка библиотек...", 52 + bp.Percentage * 0.18, $"{bp.CompletedFiles}/{bp.TotalFiles}")),
                ct).ConfigureAwait(false);
        }

        var nativesDir = Path.Combine(effectiveVersionDir, "natives");
        Directory.CreateDirectory(nativesDir);
        if (nativeJarsToExtract.Count > 0)
        {
            Report("Распаковка нативных библиотек...", 71, $"{nativeJarsToExtract.Count} архивов");
            await Task.Run(() => ExtractNatives(nativeJarsToExtract, nativesDir), ct).ConfigureAwait(false);
        }

        // Modern Forge (1.17+ BootstrapLauncher / ForgeBootstrap / ModLauncher) & NeoForge load patched client from libraries;
        // placing raw vanilla client.jar on -cp causes duplicate module errors. Vanilla, Fabric, and legacy Forge DO need it on -cp.
        if (RequiresVanillaClientJarOnClasspath(versionMeta) && classpathSeen.Add(clientJarPath))
            classpathEntries.Add(clientJarPath);

        // Download asset index & missing asset objects
        var gameAssetsPath = _pathService.AssetsDirectory;
        if (versionMeta.AssetIndex is not null)
        {
            Report("Проверка индекса ассетов...", 73, versionMeta.AssetIndex.Id);
            var indexPath = Path.Combine(_pathService.AssetsDirectory, "indexes", $"{versionMeta.AssetIndex.Id}.json");
            await _downloadManager.DownloadFileAsync(new DownloadTaskItem
            {
                Title = $"Asset Index {versionMeta.AssetIndex.Id}",
                Url = versionMeta.AssetIndex.Url,
                DestinationPath = indexPath,
                ExpectedSha1 = versionMeta.AssetIndex.Sha1,
                TotalBytes = versionMeta.AssetIndex.Size
            }, null, ct).ConfigureAwait(false);

            var indexText = await File.ReadAllTextAsync(indexPath, ct).ConfigureAwait(false);
            var (assetTasks, isVirtual, mapToResources, assetMap) = await Task.Run(
                () => ParseAssetIndex(indexText, _pathService.AssetsDirectory), ct).ConfigureAwait(false);

            if (assetTasks.Count > 0)
            {
                var seededAssets = await Task.Run(() =>
                {
                    var missing = new ConcurrentBag<DownloadTaskItem>();
                    Parallel.ForEach(assetTasks, t =>
                    {
                        if (!File.Exists(t.DestinationPath))
                            missing.Add(t);
                    });
                    return missing.IsEmpty
                        ? 0
                        : TrySeedBatchFromExternalCaches(missing.ToList(), _pathService.AssetsDirectory, isAssets: true);
                }, ct).ConfigureAwait(false);
                if (seededAssets > 0)
                    EmitLauncherLog($"Повторно использовано ассетов из локального кэша других лаунчеров: {seededAssets}.");

                await _downloadManager.DownloadBatchAsync(
                    $"Ассеты Minecraft {baseMeta.Id}",
                    assetTasks,
                    new Progress<DownloadBatchProgress>(bp =>
                        Report("Проверка и загрузка ассетов...", 75 + bp.Percentage * 0.20, $"{bp.CompletedFiles}/{bp.TotalFiles}")),
                    ct).ConfigureAwait(false);
            }

            if (isVirtual || mapToResources)
            {
                var targetAssetDir = mapToResources
                    ? Path.Combine(gameDir, "resources")
                    : Path.Combine(_pathService.AssetsDirectory, "virtual", versionMeta.AssetIndex.Id);
                await Task.Run(() => MaterializeLegacyAssets(_pathService.AssetsDirectory, targetAssetDir, assetMap), ct).ConfigureAwait(false);
                gameAssetsPath = targetAssetDir;
            }
        }

        // Run optional Pre-Launch command
        var settings = _settingsStore.Current;
        var preCmd = !string.IsNullOrWhiteSpace(instance.Overrides.PreLaunchCommand)
            ? instance.Overrides.PreLaunchCommand
            : settings.DefaultPreLaunchCommand;
        if (!string.IsNullOrWhiteSpace(preCmd))
        {
            Report("Выполнение команды до запуска...", 96);
            await RunHookCommandAsync(preCmd, gameDir, "Pre-Launch", ct).ConfigureAwait(false);
        }

        // Await parallel auth session preparation & build JVM + Game arguments
        Report("Авторизация и подготовка запуска...", 97, account.Username);
        var authSession = await authSessionTask.ConfigureAwait(false);

        Report("Запуск Minecraft...", 98, versionMeta.Id);
        var requestedRamMb = Math.Max(512, instance.Overrides.AllocatedRamMb ?? settings.DefaultRamMb);
        var ramMb = ClampRamToSystemLimits(requestedRamMb);
        var winW = instance.Overrides.WindowWidth ?? settings.DefaultWindowWidth;
        var winH = instance.Overrides.WindowHeight ?? settings.DefaultWindowHeight;
        var extraJvmArgs = !string.IsNullOrWhiteSpace(instance.Overrides.AdditionalJvmArgs)
            ? instance.Overrides.AdditionalJvmArgs
            : settings.DefaultJvmArgs;

        var quickPlayTarget = !string.IsNullOrWhiteSpace(options.QuickPlayServerAddress)
            ? (options.QuickPlayServerPort is > 0 && options.QuickPlayServerPort != 25565
                ? $"{options.QuickPlayServerAddress}:{options.QuickPlayServerPort}"
                : $"{options.QuickPlayServerAddress}:25565")
            : null;

        var authSessionToken = string.IsNullOrWhiteSpace(authSession.AccessToken) || authSession.AccessToken == "0"
            ? "0"
            : $"token:{authSession.AccessToken}:{authSession.Uuid}";

        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["${auth_player_name}"] = authSession.Username,
            ["${auth_session}"] = authSessionToken,
            ["${version_name}"] = versionMeta.Id,
            ["${game_directory}"] = gameDir,
            ["${assets_root}"] = _pathService.AssetsDirectory,
            ["${game_assets}"] = gameAssetsPath,
            ["${assets_index_name}"] = versionMeta.AssetIndex?.Id ?? "legacy",
            ["${auth_uuid}"] = authSession.Uuid,
            ["${auth_access_token}"] = authSession.AccessToken,
            ["${clientid}"] = "0",
            ["${auth_xuid}"] = authSession.Xuid,
            ["${user_type}"] = authSession.UserType,
            ["${user_properties}"] = "{}",
            ["${version_type}"] = "Wyden",
            ["${natives_directory}"] = nativesDir,
            ["${launcher_name}"] = "Wyden",
            ["${launcher_version}"] = ResolveAssemblyVersion(),
            ["${classpath}"] = string.Join(Path.PathSeparator, classpathEntries),
            ["${classpath_separator}"] = Path.PathSeparator.ToString(),
            ["${library_directory}"] = _pathService.LibrariesDirectory,
            ["${resolution_width}"] = winW.ToString(),
            ["${resolution_height}"] = winH.ToString(),
            ["${quickPlayMultiplayer}"] = quickPlayTarget ?? string.Empty
        };

        var startInfo = new ProcessStartInfo
        {
            FileName = javaExePath,
            WorkingDirectory = gameDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // Memory + authlib-injector (-javaagent MUST come before -cp) + user JVM flags
        var xms = Math.Min(512, Math.Max(256, ramMb / 2));
        startInfo.ArgumentList.Add($"-Xms{xms}M");
        startInfo.ArgumentList.Add($"-Xmx{ramMb}M");
        startInfo.ArgumentList.Add("-Dfile.encoding=UTF-8");

        if (!string.IsNullOrWhiteSpace(authSession.AuthlibInjectorJarPath) &&
            !string.IsNullOrWhiteSpace(authSession.AuthlibApiUrl))
        {
            startInfo.ArgumentList.Add($"-javaagent:{authSession.AuthlibInjectorJarPath}={authSession.AuthlibApiUrl}");
            if (!string.IsNullOrWhiteSpace(authSession.AuthlibPrefetchedBase64))
                startInfo.ArgumentList.Add($"-Dauthlibinjector.yggdrasil.prefetched={authSession.AuthlibPrefetchedBase64}");
            EmitLauncherLog($"Подключён authlib-injector для {authSession.AuthlibApiUrl}.");
        }

        foreach (var customArg in SplitCommandLineArgs(extraJvmArgs))
            startInfo.ArgumentList.Add(customArg);

        // Version JVM arguments (1.13+ or legacy fallback)
        var hasQuickPlay = quickPlayTarget is not null;
        if (versionMeta.JvmArgs.Count > 0)
        {
            foreach (var arg in ExpandArguments(versionMeta.JvmArgs, tokens, hasCustomResolution: true, hasQuickPlayMultiplayer: hasQuickPlay))
                startInfo.ArgumentList.Add(arg);
        }
        else
        {
            startInfo.ArgumentList.Add($"-Djava.library.path={nativesDir}");
            startInfo.ArgumentList.Add("-cp");
            startInfo.ArgumentList.Add(tokens["${classpath}"]);
        }

        // Main class
        startInfo.ArgumentList.Add(versionMeta.MainClass);

        // Game arguments
        var expandedGameArgs = versionMeta.GameArgs.Count > 0
            ? ExpandArguments(versionMeta.GameArgs, tokens, hasCustomResolution: !settings.StartFullscreen, hasQuickPlayMultiplayer: hasQuickPlay)
            : SplitCommandLineArgs(versionMeta.LegacyMinecraftArguments ?? string.Empty)
                .Select(a => SubstituteTokens(a, tokens))
                .ToList();

        foreach (var arg in expandedGameArgs)
            startInfo.ArgumentList.Add(arg);

        var isPre16LaunchWrapper = string.Equals(versionMeta.MainClass, "net.minecraft.launchwrapper.Launch", StringComparison.Ordinal) &&
            !IsVersionAtLeast(baseMeta.Id, 1, 6);

        if (settings.StartFullscreen && !isPre16LaunchWrapper && !expandedGameArgs.Contains("--fullscreen"))
            startInfo.ArgumentList.Add("--fullscreen");

        // Ensure quick-join server arguments work both on 1.20+ and 1.6-1.19.4
        if (!string.IsNullOrWhiteSpace(options.QuickPlayServerAddress) && !isPre16LaunchWrapper)
        {
            var alreadyHasQuickPlay = expandedGameArgs.Contains("--quickPlayMultiplayer");
            if (!alreadyHasQuickPlay)
            {
                if (IsVersionAtLeast(baseMeta.Id, 1, 20))
                {
                    startInfo.ArgumentList.Add("--quickPlayMultiplayer");
                    startInfo.ArgumentList.Add(quickPlayTarget!);
                }
                else
                {
                    startInfo.ArgumentList.Add("--server");
                    startInfo.ArgumentList.Add(options.QuickPlayServerAddress);
                    startInfo.ArgumentList.Add("--port");
                    startInfo.ArgumentList.Add((options.QuickPlayServerPort is > 0 ? options.QuickPlayServerPort.Value : 25565).ToString());
                }
            }
        }

        if (settings.DevVerboseLaunchLogging)
        {
            var sanitizedArgs = startInfo.ArgumentList.Select(a =>
            {
                var safe = authSession.AccessToken != "0" && a.Contains(authSession.AccessToken, StringComparison.Ordinal)
                    ? "***REDACTED_TOKEN***"
                    : a;
                return safe.Contains(' ') ? $"\"{safe}\"" : safe;
            });
            EmitLauncherLog($"[JVM] {javaExePath} {string.Join(' ', sanitizedArgs)}");
        }

        // Apply shared settings sync (safe line-by-line options.txt merge + servers.dat) before starting the process
        // Wait for any in-flight post-exit pull from a recently closed instance so we never read stale MasterOptions.
        await WaitForPendingPostExitSyncAsync(ct).ConfigureAwait(false);
        if (instance.SyncSettingsEnabled)
        {
            try
            {
                var syncProfile = await _settingsStore.LoadSyncProfileAsync(ct).ConfigureAwait(false);
                await _settingsSync.ApplyToInstanceAsync(instance, syncProfile, ct).ConfigureAwait(false);
                EmitLauncherLog($"Синхронизация настроек применена (ключей в профиле: {syncProfile.MasterOptions.Count}).");
            }
            catch (Exception ex)
            {
                EmitLauncherLog($"Предупреждение синхронизации настроек: {ex.Message}", GameLogLevel.Warn);
            }
        }

        // Pre-1.6 (1.1-1.5.2) StringTranslate opens /lang/<lang>.lang from client.jar with no null check.
        // Lowercase (ru_ru from 1.11+) or missing language codes crash on startup with NullPointerException.
        if (string.Equals(baseMeta.AssetIndex?.Id, "pre-1.6", StringComparison.OrdinalIgnoreCase) ||
            !IsVersionAtLeast(baseMeta.Id, 1, 6))
        {
            try
            {
                var langFix = SanitizePre16OptionsLanguage(gameDir, clientJarPath);
                if (langFix is not null)
                    EmitLauncherLog($"Исправлен язык в options.txt для Minecraft {baseMeta.Id}: {langFix.Value.OldLang} -> {langFix.Value.NewLang}.");
            }
            catch (Exception ex)
            {
                EmitLauncherLog($"Не удалось проверить язык в options.txt: {ex.Message}", GameLogLevel.Warn);
            }
        }

        // Pre-1.6 (1.0-1.5.2, beta, alpha) calls Minecraft.getAppDir("minecraft") via %APPDATA%\.minecraft
        // BEFORE LaunchWrapper's VanillaTweakInjector redirects gameDir, causing 1.2-1.5.2 to read
        // modern %APPDATA%\.minecraft\options.txt (e.g. lang:ru_ru) and crash with NullPointerException.
        if (isPre16LaunchWrapper)
        {
            var isolatedAppData = PreparePre16IsolatedAppData(instance.Id, gameDir);
            startInfo.Environment["APPDATA"] = isolatedAppData;
        }

        // Start Minecraft process and wire live stdout/stderr streaming
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
            throw new InvalidOperationException("Не удалось запустить процесс javaw.exe.");

        var startedAt = DateTimeOffset.UtcNow;
        _userKilledInstances.TryRemove(instance.Id, out _);
        _runningProcesses[instance.Id] = process;
        if (WindowsProcessJob.TryAttach(process) is { } procJob)
            _runningJobs[instance.Id] = procJob;
        launchPrepSw.Stop();
        EmitLauncherLog($"Подготовка завершена за {launchPrepSw.Elapsed.TotalSeconds:0.00} с — процесс Minecraft запущен (PID {process.Id}).");
        Report("Игра запущена", 100, $"PID {process.Id}");

        // Persist LastPlayedAt, instance.json manifest, presence & LaunchHistory row
        instance.LastPlayedAt = startedAt;
        _ = _instanceRepository.UpsertInstanceAsync(instance);
        _ = _manifestService.SaveAsync(instance);
        _ = _presenceService.UpdatePresenceAsync(new PresenceState(
            string.IsNullOrWhiteSpace(options.QuickPlayServerAddress) ? PresenceActivityKind.PlayingInstance : PresenceActivityKind.PlayingServer,
            instance.Name,
            instance.MinecraftVersion,
            options.QuickPlayServerAddress));
        var historyId = await InsertLaunchHistoryAsync(instance.Id, account.Id, startedAt).ConfigureAwait(false);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                EmitGameLog("STDOUT", e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                EmitGameLog("STDERR", e.Data);
        };

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var postCmd = !string.IsNullOrWhiteSpace(instance.Overrides.PostExitCommand)
            ? instance.Overrides.PostExitCommand
            : settings.DefaultPostExitCommand;

        process.Exited += (_, _) =>
        {
            var wasKilledByUser = _userKilledInstances.TryRemove(instance.Id, out _);
            var exitCode = 0;
            try { exitCode = process.ExitCode; } catch { /* ignore */ }
            var endedAt = DateTimeOffset.UtcNow;
            var duration = endedAt - startedAt;
            var isCrash = DetectRealCrash(gameDir, startedAt, exitCode, wasKilledByUser);

            var level = isCrash ? GameLogLevel.Error : GameLogLevel.Launcher;
            var suffix = wasKilledByUser
                ? " (остановлено пользователем)"
                : (!isCrash && exitCode != 0 ? " (окно закрыто)" : string.Empty);
            EmitLauncherLog($"Процесс Minecraft завершился с кодом {exitCode}{suffix} (сессия: {(int)duration.TotalMinutes} мин {duration.Seconds} сек).", level);

            var postExitTask = Task.Run(async () =>
            {
                try
                {
                    if (instance.SyncSettingsEnabled)
                    {
                        if (isCrash)
                        {
                            EmitLauncherLog("Синхронизация настроек пропущена из-за аварийного завершения игры.", GameLogLevel.Warn);
                        }
                        else
                        {
                            try
                            {
                                var syncProfile = await _settingsStore.LoadSyncProfileAsync(CancellationToken.None).ConfigureAwait(false);
                                await _settingsSync.PullFromInstanceAsync(instance, syncProfile, CancellationToken.None).ConfigureAwait(false);
                                EmitLauncherLog($"Настройки игры сохранены в общий профиль синхронизации (ключей: {syncProfile.MasterOptions.Count}).");
                            }
                            catch (Exception syncEx)
                            {
                                EmitLauncherLog($"Предупреждение сохранения синхронизации: {syncEx.Message}", GameLogLevel.Warn);
                            }
                        }
                    }

                    await _presenceService.UpdatePresenceAsync(new PresenceState(PresenceActivityKind.InLauncher)).ConfigureAwait(false);
                    instance.TotalPlaySeconds += Math.Max(0, (long)duration.TotalSeconds);
                    await _instanceRepository.UpsertInstanceAsync(instance).ConfigureAwait(false);
                    await _manifestService.SaveAsync(instance).ConfigureAwait(false);
                    if (historyId > 0)
                        await UpdateLaunchHistoryExitAsync(historyId, endedAt, exitCode, isCrash).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(postCmd))
                        await RunHookCommandAsync(postCmd, gameDir, "Post-Exit", CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore post-exit persistence errors
                }
            });

            // Register post-exit sync BEFORE removing from _runningProcesses so immediate relaunch waits for sync
            TrackPostExitSyncTask(postExitTask);

            _runningProcesses.TryRemove(new KeyValuePair<string, Process>(instance.Id, process));
            if (_runningJobs.TryRemove(instance.Id, out var exitedJob))
                exitedJob.TerminateRemainingChildrenAndDispose();

            process.Dispose();
            GameExited?.Invoke(this, new GameExitedEventArgs(instance.Id, exitCode, duration, wasKilledByUser, isCrash));
        };
    }

    private async Task<string> ResolveJavaExecutableAsync(
        Instance instance,
        int requiredMajor,
        IProgress<double> downloadProgress,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(instance.Overrides.JavaExecutablePath) && File.Exists(instance.Overrides.JavaExecutablePath))
            return instance.Overrides.JavaExecutablePath;

        if (!string.IsNullOrWhiteSpace(_settingsStore.Current.CustomJavaPath) && File.Exists(_settingsStore.Current.CustomJavaPath))
            return _settingsStore.Current.CustomJavaPath;

        var runtime = await _javaManager.EnsureJavaMajorVersionAsync(requiredMajor, downloadProgress, ct).ConfigureAwait(false);
        return runtime.ExecutablePath;
    }

    private async Task RunHookCommandAsync(string commandLine, string workingDir, string label, CancellationToken ct)
    {
        try
        {
            EmitLauncherLog($"[{label}] {commandLine}");
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c {commandLine}",
                    WorkingDirectory = workingDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            if (proc.Start())
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            EmitLauncherLog($"[{label}] Ошибка выполнения команды: {ex.Message}", GameLogLevel.Warn);
        }
    }

    private void ValidateFreeDiskSpace(string targetPath)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(targetPath));
            if (string.IsNullOrWhiteSpace(root))
                return;

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return;

            var freeMb = drive.AvailableFreeSpace / (1024L * 1024L);
            if (freeMb < 150)
            {
                throw new InvalidOperationException(
                    $"Недостаточно свободного места на диске {drive.Name} (осталось {freeMb} МБ). Освободите минимум 500 МБ перед запуском Minecraft.");
            }

            if (freeMb < 1024)
            {
                EmitLauncherLog(
                    $"Внимание: на диске {drive.Name} осталось мало свободного места ({freeMb} МБ).",
                    GameLogLevel.Warn);
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            // Ignore DriveInfo errors on virtual/network paths
        }
    }

    private int ClampRamToSystemLimits(int requestedRamMb)
    {
        var totalMb = SystemMemoryHelper.TotalSystemRamMb;
        var safeMaxMb = SystemMemoryHelper.MaxAllocatableRamMb;
        if (requestedRamMb > safeMaxMb)
        {
            EmitLauncherLog(
                $"Выделено {requestedRamMb} МБ ОЗУ при {totalMb} МБ на ПК — автоматически ограничено до {safeMaxMb} МБ для стабильного запуска.",
                GameLogLevel.Warn);
            return safeMaxMb;
        }

        return Math.Max(512, requestedRamMb);
    }

    private void EmitLauncherLog(string message, GameLogLevel level = GameLogLevel.Launcher)
    {
        var line = new GameLogLine(DateTimeOffset.Now, "WYDEN", $"[Wyden] {message}", level);
        AppendAndBroadcast(line);
    }

    private void EmitGameLog(string stream, string rawLine)
    {
        var level = ClassifyLogLevel(stream, rawLine);
        var line = new GameLogLine(DateTimeOffset.Now, stream, rawLine, level);
        AppendAndBroadcast(line);
    }

    private void AppendAndBroadcast(GameLogLine line)
    {
        lock (_logsLock)
        {
            _recentLogs.Add(line);
            if (_recentLogs.Count > MaxBufferedLogs)
                _recentLogs.RemoveRange(0, _recentLogs.Count - MaxBufferedLogs);
        }

        LogReceived?.Invoke(this, line);
    }

    private static GameLogLevel ClassifyLogLevel(string stream, string line)
    {
        if (stream == "STDERR" ||
            line.Contains("/ERROR]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("/FATAL]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Exception", StringComparison.Ordinal) ||
            line.Contains("Error:", StringComparison.OrdinalIgnoreCase))
            return GameLogLevel.Error;

        if (line.Contains("/WARN]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("WARNING", StringComparison.OrdinalIgnoreCase))
            return GameLogLevel.Warn;

        return GameLogLevel.Info;
    }

    private async Task<long> InsertLaunchHistoryAsync(string instanceId, string accountId, DateTimeOffset startedAt)
    {
        try
        {
            await using var conn = new SqliteConnection(_database.ConnectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO launch_history(instance_id, account_id, started_at, crashed)
                VALUES ($inst, $acc, $started, 0);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$inst", instanceId);
            cmd.Parameters.AddWithValue("$acc", accountId);
            cmd.Parameters.AddWithValue("$started", startedAt.ToString("O"));
            var res = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
            return Convert.ToInt64(res);
        }
        catch
        {
            return 0;
        }
    }

    private async Task UpdateLaunchHistoryExitAsync(long historyId, DateTimeOffset endedAt, int exitCode, bool isCrash)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE launch_history
            SET ended_at = $ended, exit_code = $code, crashed = $crashed
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$ended", endedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$code", exitCode);
        cmd.Parameters.AddWithValue("$crashed", isCrash ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", historyId);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private bool DetectRealCrash(string gameDir, DateTimeOffset startedAt, int exitCode, bool wasKilledByUser)
    {
        if (wasKilledByUser || exitCode == 0)
            return false;

        var hasShutdownWatchdogReport = false;
        try
        {
            var crashDir = Path.Combine(gameDir, "crash-reports");
            if (Directory.Exists(crashDir))
            {
                var threshold = startedAt.UtcDateTime.AddSeconds(-2);
                foreach (var file in Directory.EnumerateFiles(crashDir, "crash-*.txt"))
                {
                    if (File.GetLastWriteTimeUtc(file) >= threshold)
                    {
                        var head = string.Join('\n', File.ReadLines(file).Take(16));
                        if (head.Contains("ClientShutdownWatchdog", StringComparison.OrdinalIgnoreCase) ||
                            head.Contains("Client shutdown from post-main", StringComparison.OrdinalIgnoreCase))
                        {
                            hasShutdownWatchdogReport = true;
                            continue;
                        }
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Ignore IO probe issues
        }

        if (hasShutdownWatchdogReport)
            return false;

        var tailLines = new List<string>(80);
        lock (_logsLock)
        {
            var startIdx = Math.Max(0, _recentLogs.Count - 80);
            for (var i = startIdx; i < _recentLogs.Count; i++)
            {
                if (_recentLogs[i].Stream is "STDOUT" or "STDERR")
                    tailLines.Add(_recentLogs[i].Line);
            }
        }

        if (tailLines.Count == 0)
        {
            try
            {
                var latestLog = Path.Combine(gameDir, "logs", "latest.log");
                if (File.Exists(latestLog))
                    tailLines.AddRange(File.ReadLines(latestLog).TakeLast(80));
            }
            catch
            {
                // Ignore
            }
        }

        var hasShutdownWatchdogLog = tailLines.Any(line =>
            line.Contains("ClientShutdownWatchdog", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Client shutdown from post-main", StringComparison.OrdinalIgnoreCase));
        if (hasShutdownWatchdogLog)
            return false;

        var hasFatalMarker = tailLines.Any(line =>
            line.Contains("---- Minecraft Crash Report ----", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Game crashed!", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("OutOfMemoryError", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("MixinApplyError", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("ModResolutionException", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("UnsatisfiedLinkError", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("EXCEPTION_ACCESS_VIOLATION", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("A fatal error has been detected by the Java Runtime Environment", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Incompatible mods found!", StringComparison.OrdinalIgnoreCase));

        if (hasFatalMarker)
            return true;

        var hasCleanShutdown = tailLines.TakeLast(25).Any(line =>
            line.Contains("Stopping!", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Stopping server", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Sound engine shutting down", StringComparison.OrdinalIgnoreCase));

        if (hasCleanShutdown)
            return false;

        // -1 (0xFFFFFFFF), -1073741510 (0xC000013A STATUS_CONTROL_C_EXIT), -805306369 (0xCFFFFFFF), 130 (SIGINT), 143 (SIGTERM), 255.
        if (exitCode is -1 or -1073741510 or -805306369 or 130 or 143 or 255)
            return false;

        return true;
    }

    private static void ExtractNatives(List<(string JarPath, IReadOnlyList<string> Excludes)> nativeJars, string nativesDir)
    {
        var stampPath = Path.Combine(nativesDir, ".wyden-natives.stamp");
        var sb = new StringBuilder();
        foreach (var (jarPath, _) in nativeJars)
        {
            if (!File.Exists(jarPath)) continue;
            var fi = new FileInfo(jarPath);
            sb.Append(Path.GetFileName(jarPath)).Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append('\n');
        }
        var currentStamp = sb.ToString();

        try
        {
            if (currentStamp.Length > 0 &&
                File.Exists(stampPath) &&
                string.Equals(File.ReadAllText(stampPath), currentStamp, StringComparison.Ordinal) &&
                Directory.EnumerateFiles(nativesDir, "*.dll", SearchOption.AllDirectories).Any())
            {
                return;
            }
        }
        catch
        {
            // Fall through and extract
        }

        foreach (var (jarPath, excludes) in nativeJars)
        {
            if (!File.Exists(jarPath)) continue;
            try
            {
                using var zip = ZipFile.OpenRead(jarPath);
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue;

                    var normalized = entry.FullName.Replace('\\', '/');
                    if (normalized.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (excludes.Any(ex => normalized.StartsWith(ex, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var targetPath = Storage.ZipSlipGuard.GetSafeExtractPath(nativesDir, entry.FullName);
                    var parent = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrWhiteSpace(parent))
                        Directory.CreateDirectory(parent);

                    if (!File.Exists(targetPath) || new FileInfo(targetPath).Length != entry.Length)
                        entry.ExtractToFile(targetPath, overwrite: true);
                }
            }
            catch
            {
                // Ignore non-critical locked native dlls already extracted
            }
        }

        try
        {
            if (currentStamp.Length > 0)
                File.WriteAllText(stampPath, currentStamp);
        }
        catch { /* ignore stamp write errors */ }
    }

    private static (List<DownloadTaskItem> Tasks, bool IsVirtual, bool MapToResources, Dictionary<string, string> KeyToHash) ParseAssetIndex(
        string json,
        string assetsDir)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var isVirtual = root.TryGetProperty("virtual", out var vp) && vp.ValueKind == JsonValueKind.True;
        var mapToResources = root.TryGetProperty("map_to_resources", out var mp) && mp.ValueKind == JsonValueKind.True;

        var tasks = new List<DownloadTaskItem>();
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keyToHash = new Dictionary<string, string>(StringComparer.Ordinal);

        if (root.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in objects.EnumerateObject())
            {
                var hash = prop.Value.GetProperty("hash").GetString();
                var size = prop.Value.TryGetProperty("size", out var sp) ? sp.GetInt64() : 0;
                if (string.IsNullOrWhiteSpace(hash) || hash.Length < 2)
                    continue;

                keyToHash[prop.Name] = hash;
                if (!seenHashes.Add(hash))
                    continue;

                var prefix = hash[..2];
                var destPath = Path.Combine(assetsDir, "objects", prefix, hash);
                tasks.Add(new DownloadTaskItem
                {
                    Title = prop.Name,
                    Url = $"{ResourcesBaseUrl}/{prefix}/{hash}",
                    DestinationPath = destPath,
                    ExpectedSha1 = hash,
                    TotalBytes = size
                });
            }
        }

        return (tasks, isVirtual, mapToResources, keyToHash);
    }

    private static IReadOnlyList<string> GetExternalMinecraftSharedRoots()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            Path.Combine(appData, ".minecraft"),
            Path.Combine(appData, "ModrinthApp", "meta"),
            Path.Combine(appData, "PrismLauncher"),
            Path.Combine(userProfile, "curseforge", "minecraft", "Install"),
            Path.Combine(appData, "ATLauncher")
        };

        return candidates.Where(Directory.Exists).ToList();
    }

    private void TrySeedClientJarFromExternalCaches(string versionId, string destClientJarPath, long expectedSize)
    {
        if (File.Exists(destClientJarPath))
            return;

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            Path.Combine(appData, ".minecraft", "versions", versionId, $"{versionId}.jar"),
            Path.Combine(appData, "ModrinthApp", "meta", "versions", versionId, $"{versionId}.jar"),
            Path.Combine(appData, "PrismLauncher", "libraries", "com", "mojang", "minecraft", versionId, $"minecraft-{versionId}-client.jar"),
            Path.Combine(userProfile, "curseforge", "minecraft", "Install", "versions", versionId, $"{versionId}.jar")
        };

        foreach (var src in candidates)
        {
            if (!File.Exists(src)) continue;
            try
            {
                var fi = new FileInfo(src);
                if (fi.Length == 0 || (expectedSize > 0 && fi.Length != expectedSize))
                    continue;
                _fileLinkService.LinkOrCopy(src, destClientJarPath);
                EmitLauncherLog($"Повторно использован client.jar {versionId} из локального кэша ({src}).");
                return;
            }
            catch
            {
                // Fall back to standard download
            }
        }
    }

    private int TrySeedBatchFromExternalCaches(IReadOnlyList<DownloadTaskItem> tasks, string localRoot, bool isAssets)
    {
        var externalRoots = GetExternalMinecraftSharedRoots();
        if (externalRoots.Count == 0)
            return 0;

        var subFolder = isAssets ? "assets" : "libraries";
        var externalSubDirs = externalRoots
            .Select(r => Path.Combine(r, subFolder))
            .Where(Directory.Exists)
            .ToList();

        if (externalSubDirs.Count == 0)
            return 0;

        var seeded = 0;
        var normalizedLocalRoot = Path.GetFullPath(localRoot);

        foreach (var task in tasks)
        {
            if (File.Exists(task.DestinationPath))
                continue;

            var rel = Path.GetRelativePath(normalizedLocalRoot, Path.GetFullPath(task.DestinationPath));
            if (string.IsNullOrWhiteSpace(rel) || rel.StartsWith("..", StringComparison.Ordinal))
                continue;

            foreach (var extDir in externalSubDirs)
            {
                var src = Path.Combine(extDir, rel);
                if (!File.Exists(src))
                    continue;

                try
                {
                    var fi = new FileInfo(src);
                    if (fi.Length == 0 || (task.TotalBytes > 0 && fi.Length != task.TotalBytes))
                        continue;

                    _fileLinkService.LinkOrCopy(src, task.DestinationPath);
                    seeded++;
                    break;
                }
                catch
                {
                    // Skip and let DownloadManager download normally
                }
            }
        }

        return seeded;
    }

    private static void MaterializeLegacyAssets(string assetsDir, string targetDir, Dictionary<string, string> keyToHash)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var (key, hash) in keyToHash)
        {
            var src = Path.Combine(assetsDir, "objects", hash[..2], hash);
            if (!File.Exists(src)) continue;

            var dst = Path.Combine(targetDir, key.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(dst)) continue;

            var parent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);

            File.Copy(src, dst, overwrite: false);
        }
    }

    // Mojang / Mod Loader JSON parsing, inheritsFrom merging, and rule evaluation

    private sealed record ArtifactInfo(string Path, string Url, string? Sha1, long Size);
    private sealed record AssetIndexInfo(string Id, string Url, string? Sha1, long Size);
    private sealed record RuleInfo(string Action, string? OsName, string? OsArch, string? OsVersion, Dictionary<string, bool>? Features);
    private sealed record ArgEntry(IReadOnlyList<string> Values, IReadOnlyList<RuleInfo> Rules);
    private sealed record LibraryInfo(
        string? MavenName,
        ArtifactInfo? Artifact,
        ArtifactInfo? WindowsNativeArtifact,
        IReadOnlyList<RuleInfo> Rules,
        IReadOnlyList<string> ExtractExcludes,
        bool IsClientRequired);

    private sealed record VersionMetadata(
        string Id,
        string MainClass,
        int RequiredJavaMajor,
        bool HasExplicitJavaVersion,
        string? ClientJarUrl,
        string? ClientJarSha1,
        long ClientJarSize,
        AssetIndexInfo? AssetIndex,
        IReadOnlyList<LibraryInfo> Libraries,
        IReadOnlyList<ArgEntry> JvmArgs,
        IReadOnlyList<ArgEntry> GameArgs,
        string? LegacyMinecraftArguments);

    private static VersionMetadata MergeWithParent(VersionMetadata parent, VersionMetadata child)
    {
        // Child libraries take precedence over parent libraries with the same group:artifact[:classifier]
        // (needed for Fabric's newer ASM and Forge/NeoForge's overridden libs).
        // Evaluate OS rules before deduplicating so a non-Windows entry never shadows a Windows entry.
        var mergedLibs = new List<LibraryInfo>();
        var seenArtifactKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddLibrary(LibraryInfo lib)
        {
            if (!EvaluateRules(lib.Rules, hasCustomResolution: false, hasQuickPlayMultiplayer: false))
                return;

            if (lib.Artifact is not null && lib.WindowsNativeArtifact is null && !string.IsNullOrWhiteSpace(lib.MavenName))
            {
                var dedupKey = MavenArtifactHelper.GetDeduplicationKey(lib.MavenName);
                if (!string.IsNullOrWhiteSpace(dedupKey) && !seenArtifactKeys.Add(dedupKey))
                    return;
            }

            mergedLibs.Add(lib);
        }

        foreach (var lib in child.Libraries) AddLibrary(lib);
        foreach (var lib in parent.Libraries) AddLibrary(lib);

        var mergedJvm = new List<ArgEntry>();
        if (parent.JvmArgs.Count > 0 || child.JvmArgs.Count > 0)
        {
            if (parent.JvmArgs.Count > 0)
            {
                mergedJvm.AddRange(parent.JvmArgs);
            }
            else
            {
                // Base version was legacy (no arguments.jvm), but child added JVM args:
                // synthesize standard natives and classpath args so JVM can still launch.
                mergedJvm.Add(new ArgEntry(["-Djava.library.path=${natives_directory}"], []));
                mergedJvm.Add(new ArgEntry(["-cp", "${classpath}"], []));
            }

            mergedJvm.AddRange(child.JvmArgs);
        }

        var mergedGame = new List<ArgEntry>();
        if (parent.GameArgs.Count > 0 || child.GameArgs.Count > 0)
        {
            mergedGame.AddRange(parent.GameArgs);
            mergedGame.AddRange(child.GameArgs);
        }

        var mergedLegacy = !string.IsNullOrWhiteSpace(child.LegacyMinecraftArguments)
            ? child.LegacyMinecraftArguments
            : parent.LegacyMinecraftArguments;

        var javaMajor = child.HasExplicitJavaVersion
            ? Math.Max(parent.RequiredJavaMajor, child.RequiredJavaMajor)
            : parent.RequiredJavaMajor;

        return new VersionMetadata(
            Id: string.IsNullOrWhiteSpace(child.Id) ? parent.Id : child.Id,
            MainClass: string.IsNullOrWhiteSpace(child.MainClass) ? parent.MainClass : child.MainClass,
            RequiredJavaMajor: javaMajor,
            HasExplicitJavaVersion: parent.HasExplicitJavaVersion || child.HasExplicitJavaVersion,
            ClientJarUrl: child.ClientJarUrl ?? parent.ClientJarUrl,
            ClientJarSha1: child.ClientJarSha1 ?? parent.ClientJarSha1,
            ClientJarSize: child.ClientJarSize > 0 ? child.ClientJarSize : parent.ClientJarSize,
            AssetIndex: child.AssetIndex ?? parent.AssetIndex,
            Libraries: mergedLibs,
            JvmArgs: mergedJvm,
            GameArgs: mergedGame,
            LegacyMinecraftArguments: mergedLegacy);
    }

    private static bool RequiresVanillaClientJarOnClasspath(VersionMetadata meta)
    {
        // Modern Forge (1.13+ ModLauncher / 1.17+ BootstrapLauncher / 1.21+ ForgeBootstrap)
        // and NeoForge load the processor-patched Minecraft client JAR from libraries/.
        // Adding vanilla client.jar to -cp causes duplicate module / SecureJarHandler failures.
        if (meta.MainClass.Equals("cpw.mods.bootstraplauncher.BootstrapLauncher", StringComparison.Ordinal) ||
            meta.MainClass.Equals("net.minecraftforge.bootstrap.ForgeBootstrap", StringComparison.Ordinal) ||
            meta.MainClass.Equals("cpw.mods.modlauncher.Launcher", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static VersionMetadata ParseVersionMetadata(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "unknown" : "unknown";
        var mainClass = root.TryGetProperty("mainClass", out var mcProp)
            ? mcProp.GetString() ?? "net.minecraft.client.main.Main"
            : string.Empty;

        var javaMajor = 8;
        var hasExplicitJava = false;
        if (root.TryGetProperty("javaVersion", out var jv) && jv.TryGetProperty("majorVersion", out var mv))
        {
            javaMajor = mv.GetInt32();
            hasExplicitJava = true;
        }

        string? clientUrl = null;
        string? clientSha1 = null;
        long clientSize = 0;
        if (root.TryGetProperty("downloads", out var dl) && dl.TryGetProperty("client", out var clientDl))
        {
            clientUrl = clientDl.TryGetProperty("url", out var u) ? u.GetString() : null;
            clientSha1 = clientDl.TryGetProperty("sha1", out var s) ? s.GetString() : null;
            clientSize = clientDl.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
        }

        AssetIndexInfo? assetIndex = null;
        if (root.TryGetProperty("assetIndex", out var ai))
        {
            assetIndex = new AssetIndexInfo(
                ai.GetProperty("id").GetString() ?? "legacy",
                ai.GetProperty("url").GetString() ?? string.Empty,
                ai.TryGetProperty("sha1", out var s) ? s.GetString() : null,
                ai.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0);
        }

        var libraries = new List<LibraryInfo>();
        if (root.TryGetProperty("libraries", out var libs) && libs.ValueKind == JsonValueKind.Array)
        {
            foreach (var libEl in libs.EnumerateArray())
            {
                var rules = ParseRules(libEl);
                var mavenName = libEl.TryGetProperty("name", out var mavenNameProp) ? mavenNameProp.GetString() : null;
                var isClientRequired = !libEl.TryGetProperty("clientreq", out var crProp) || crProp.ValueKind != JsonValueKind.False;

                ArtifactInfo? artifact = null;
                ArtifactInfo? winNative = null;

                if (libEl.TryGetProperty("downloads", out var libDl))
                {
                    if (libDl.TryGetProperty("artifact", out var artEl))
                        artifact = ParseArtifact(artEl);

                    if (libEl.TryGetProperty("natives", out var natMap) &&
                        natMap.TryGetProperty("windows", out var winKeyProp))
                    {
                        var winKey = (winKeyProp.GetString() ?? string.Empty).Replace("${arch}", "64");
                        if (libDl.TryGetProperty("classifiers", out var classifiers) &&
                            classifiers.TryGetProperty(winKey, out var natArtEl))
                        {
                            winNative = ParseArtifact(natArtEl);
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(mavenName))
                {
                    // Fabric profile JSON & legacy Forge versionInfo put name + url + sha1 + size at top level
                    var relPath = MavenArtifactHelper.ToRelativePath(mavenName);
                    var baseUrl = libEl.TryGetProperty("url", out var urlProp) ? urlProp.GetString() : null;
                    var sha1 = libEl.TryGetProperty("sha1", out var shaProp) ? shaProp.GetString() : null;
                    var size = libEl.TryGetProperty("size", out var sizeProp) && sizeProp.ValueKind == JsonValueKind.Number
                        ? sizeProp.GetInt64()
                        : 0;

                    if (!string.IsNullOrWhiteSpace(relPath))
                    {
                        var fullUrl = MavenArtifactHelper.NormalizeMavenUrl(baseUrl, relPath);
                        artifact = new ArtifactInfo(relPath, fullUrl, sha1, size);
                    }
                }

                var excludes = new List<string>();
                if (libEl.TryGetProperty("extract", out var extEl) &&
                    extEl.TryGetProperty("exclude", out var excEl) &&
                    excEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ex in excEl.EnumerateArray())
                    {
                        var val = ex.GetString();
                        if (!string.IsNullOrWhiteSpace(val)) excludes.Add(val);
                    }
                }

                libraries.Add(new LibraryInfo(mavenName, artifact, winNative, rules, excludes, isClientRequired));
            }
        }

        var jvmArgs = new List<ArgEntry>();
        var gameArgs = new List<ArgEntry>();
        if (root.TryGetProperty("arguments", out var argsEl))
        {
            if (argsEl.TryGetProperty("jvm", out var jvmEl) && jvmEl.ValueKind == JsonValueKind.Array)
                jvmArgs.AddRange(ParseArgArray(jvmEl));
            if (argsEl.TryGetProperty("game", out var gameEl) && gameEl.ValueKind == JsonValueKind.Array)
                gameArgs.AddRange(ParseArgArray(gameEl));
        }

        var legacyArgs = root.TryGetProperty("minecraftArguments", out var legacyProp)
            ? legacyProp.GetString()
            : null;

        return new VersionMetadata(
            id,
            mainClass,
            javaMajor,
            hasExplicitJava,
            clientUrl,
            clientSha1,
            clientSize,
            assetIndex,
            libraries,
            jvmArgs,
            gameArgs,
            legacyArgs);
    }

    private static ArtifactInfo? ParseArtifact(JsonElement el)
    {
        var path = el.TryGetProperty("path", out var p) ? p.GetString() : null;
        var url = el.TryGetProperty("url", out var u) ? u.GetString() : null;
        if (string.IsNullOrWhiteSpace(path)) return null;
        var sha1 = el.TryGetProperty("sha1", out var s) ? s.GetString() : null;
        var size = el.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
        return new ArtifactInfo(path, url ?? string.Empty, sha1, size);
    }

    private static List<ArgEntry> ParseArgArray(JsonElement array)
    {
        var result = new List<ArgEntry>();
        foreach (var el in array.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    result.Add(new ArgEntry([s], []));
            }
            else if (el.ValueKind == JsonValueKind.Object)
            {
                var rules = ParseRules(el);
                var vals = new List<string>();
                if (el.TryGetProperty("value", out var valProp))
                {
                    if (valProp.ValueKind == JsonValueKind.String)
                    {
                        var s = valProp.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) vals.Add(s);
                    }
                    else if (valProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in valProp.EnumerateArray())
                        {
                            var s = item.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) vals.Add(s);
                        }
                    }
                }

                if (vals.Count > 0)
                    result.Add(new ArgEntry(vals, rules));
            }
        }

        return result;
    }

    private static List<RuleInfo> ParseRules(JsonElement parent)
    {
        var rules = new List<RuleInfo>();
        if (!parent.TryGetProperty("rules", out var rulesEl) || rulesEl.ValueKind != JsonValueKind.Array)
            return rules;

        foreach (var r in rulesEl.EnumerateArray())
        {
            var action = r.TryGetProperty("action", out var actProp) ? actProp.GetString() ?? "allow" : "allow";
            string? osName = null;
            string? osArch = null;
            string? osVer = null;

            if (r.TryGetProperty("os", out var osEl) && osEl.ValueKind == JsonValueKind.Object)
            {
                osName = osEl.TryGetProperty("name", out var n) ? n.GetString() : null;
                osArch = osEl.TryGetProperty("arch", out var a) ? a.GetString() : null;
                osVer = osEl.TryGetProperty("version", out var v) ? v.GetString() : null;
            }

            Dictionary<string, bool>? features = null;
            if (r.TryGetProperty("features", out var featEl) && featEl.ValueKind == JsonValueKind.Object)
            {
                features = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in featEl.EnumerateObject())
                    features[prop.Name] = prop.Value.ValueKind == JsonValueKind.True;
            }

            rules.Add(new RuleInfo(action, osName, osArch, osVer, features));
        }

        return rules;
    }

    private static bool EvaluateRules(IReadOnlyList<RuleInfo> rules, bool hasCustomResolution, bool hasQuickPlayMultiplayer)
    {
        if (rules.Count == 0)
            return true;

        var allowed = false;
        var winVersion = Environment.OSVersion.Version.ToString();

        foreach (var rule in rules)
        {
            var matches = true;

            if (!string.IsNullOrWhiteSpace(rule.OsName) &&
                !string.Equals(rule.OsName, "windows", StringComparison.OrdinalIgnoreCase))
                matches = false;

            if (matches && !string.IsNullOrWhiteSpace(rule.OsArch) &&
                !string.Equals(rule.OsArch, "x64", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(rule.OsArch, "amd64", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(rule.OsArch, "x86_64", StringComparison.OrdinalIgnoreCase))
                matches = false;

            if (matches && !string.IsNullOrWhiteSpace(rule.OsVersion))
            {
                try
                {
                    if (!Regex.IsMatch(winVersion, rule.OsVersion))
                        matches = false;
                }
                catch
                {
                    // Ignore malformed regex
                }
            }

            if (matches && rule.Features is not null)
            {
                foreach (var (feat, expected) in rule.Features)
                {
                    var actual = feat.ToLowerInvariant() switch
                    {
                        "has_custom_resolution" => hasCustomResolution,
                        "is_quick_play_multiplayer" => hasQuickPlayMultiplayer,
                        _ => false
                    };
                    if (actual != expected)
                    {
                        matches = false;
                        break;
                    }
                }
            }

            if (matches)
                allowed = string.Equals(rule.Action, "allow", StringComparison.OrdinalIgnoreCase);
        }

        return allowed;
    }

    private static List<string> ExpandArguments(
        IReadOnlyList<ArgEntry> entries,
        Dictionary<string, string> tokens,
        bool hasCustomResolution,
        bool hasQuickPlayMultiplayer)
    {
        var result = new List<string>();
        foreach (var entry in entries)
        {
            if (!EvaluateRules(entry.Rules, hasCustomResolution, hasQuickPlayMultiplayer))
                continue;

            foreach (var raw in entry.Values)
            {
                var replaced = SubstituteTokens(raw, tokens);
                result.Add(replaced);
            }
        }

        return result;
    }

    private static string SubstituteTokens(string input, Dictionary<string, string> tokens)
    {
        var output = input;
        foreach (var (key, val) in tokens)
        {
            if (output.Contains(key, StringComparison.Ordinal))
                output = output.Replace(key, val, StringComparison.Ordinal);
        }

        return output;
    }

    private static List<string> SplitCommandLineArgs(string input)
    {
        var args = new List<string>();
        if (string.IsNullOrWhiteSpace(input))
            return args;

        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var ch in input)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    args.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
            args.Add(current.ToString());

        return args;
    }

    private string PreparePre16IsolatedAppData(string instanceId, string gameDir)
    {
        var safeId = string.Concat(instanceId.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        if (string.IsNullOrWhiteSpace(safeId))
            safeId = "legacy";

        var legacyAppData = Path.Combine(Path.GetTempPath(), "Wyden", "legacy-appdata", safeId);
        Directory.CreateDirectory(legacyAppData);

        var dotMinecraftLink = Path.Combine(legacyAppData, ".minecraft");
        var normalizedTarget = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        try
        {
            if (Directory.Exists(dotMinecraftLink))
            {
                var attrs = File.GetAttributes(dotMinecraftLink);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    var existingTarget = new DirectoryInfo(dotMinecraftLink).LinkTarget;
                    if (!string.IsNullOrWhiteSpace(existingTarget) &&
                        string.Equals(
                            Path.GetFullPath(existingTarget).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                            normalizedTarget,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return legacyAppData;
                    }

                    // Safe: deleting a junction removes only the link, never the target folder contents
                    Directory.Delete(dotMinecraftLink, recursive: false);
                }
                else
                {
                    // Fallback plain directory from a non-NTFS run; keep options.txt synced inside it
                    SyncFallbackLegacyOptions(gameDir, dotMinecraftLink);
                    return legacyAppData;
                }
            }

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{dotMinecraftLink}\" \"{normalizedTarget}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            proc?.WaitForExit(3000);

            if (Directory.Exists(dotMinecraftLink))
                return legacyAppData;
        }
        catch
        {
            // Fall through to plain directory fallback (e.g. non-NTFS drive)
        }

        Directory.CreateDirectory(dotMinecraftLink);
        SyncFallbackLegacyOptions(gameDir, dotMinecraftLink);
        return legacyAppData;
    }

    private static void SyncFallbackLegacyOptions(string gameDir, string dotMinecraftDir)
    {
        try
        {
            var src = Path.Combine(gameDir, "options.txt");
            var dst = Path.Combine(dotMinecraftDir, "options.txt");
            if (File.Exists(src))
                File.Copy(src, dst, overwrite: true);
        }
        catch
        {
            // Best effort
        }
    }

    public static (string OldLang, string NewLang)? SanitizePre16OptionsLanguage(string gameDir, string clientJarPath)
    {
        var optionsPath = Path.Combine(gameDir, "options.txt");
        if (!File.Exists(optionsPath) || !File.Exists(clientJarPath))
            return null;

        var lines = File.ReadAllLines(optionsPath, Encoding.UTF8);
        var langLineIdx = -1;
        string? currentLang = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("lang:", StringComparison.Ordinal))
            {
                langLineIdx = i;
                currentLang = line[5..].Trim();
                break;
            }
        }

        if (langLineIdx < 0 || string.IsNullOrWhiteSpace(currentLang))
            return null;

        var availableLangs = new HashSet<string>(StringComparer.Ordinal);
        using (var zip = ZipFile.OpenRead(clientJarPath))
        {
            foreach (var entry in zip.Entries)
            {
                var full = entry.FullName.Replace('\\', '/');
                if (full.StartsWith("lang/", StringComparison.Ordinal) &&
                    full.EndsWith(".lang", StringComparison.Ordinal) &&
                    full.Length > 10 &&
                    full.IndexOf('/', 5) < 0)
                {
                    var code = full[5..^5];
                    if (!string.Equals(code, "stats_US", StringComparison.OrdinalIgnoreCase))
                        availableLangs.Add(code);
                }
            }
        }

        // Versions like b1.7.3 / 1.0 have no localized lang switch table
        if (availableLangs.Count == 0 || availableLangs.Contains(currentLang))
            return null;

        var resolved = availableLangs.FirstOrDefault(c => string.Equals(c, currentLang, StringComparison.OrdinalIgnoreCase));
        if (resolved is null)
            resolved = availableLangs.Contains("en_US") ? "en_US" : availableLangs.First();

        lines[langLineIdx] = $"lang:{resolved}";
        var tempPath = $"{optionsPath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllLines(tempPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tempPath, optionsPath, overwrite: true);
        return (currentLang, resolved);
    }

    public static bool IsVersionAtLeast(string versionId, int targetMajor, int targetMinor)
    {
        if (string.IsNullOrWhiteSpace(versionId))
            return false;

        var trimmed = versionId.Trim();
        var parts = trimmed.Split(['.', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && int.TryParse(parts[0], out var maj) && int.TryParse(parts[1], out var min))
            return maj > targetMajor || (maj == targetMajor && min >= targetMinor);

        // Snapshots like 24w09a -> compare snapshot year/week against release timeline
        if (trimmed.Length >= 5 &&
            char.IsDigit(trimmed[0]) &&
            char.IsDigit(trimmed[1]) &&
            (trimmed[2] == 'w' || trimmed[2] == 'W') &&
            char.IsDigit(trimmed[3]) &&
            char.IsDigit(trimmed[4]) &&
            int.TryParse(trimmed[..2], out var snapYear) &&
            int.TryParse(trimmed.Substring(3, 2), out var snapWeek))
        {
            if (targetMajor == 1 && targetMinor >= 20)
                return snapYear >= 23;
            if (targetMajor == 1 && targetMinor >= 6)
                return snapYear > 13 || (snapYear == 13 && snapWeek >= 16);
            return true;
        }

        return false;
    }

    private void TrackPostExitSyncTask(Task task)
    {
        lock (_postExitSyncLock)
        {
            var prev = _pendingPostExitSyncTask;
            _pendingPostExitSyncTask = prev.IsCompleted ? task : Task.WhenAll(prev, task);
        }
    }

    private async Task WaitForPendingPostExitSyncAsync(CancellationToken ct)
    {
        Task pending;
        lock (_postExitSyncLock)
            pending = _pendingPostExitSyncTask;

        if (!pending.IsCompleted)
            await pending.WaitAsync(ct).ConfigureAwait(false);
    }

    private static string ResolveAssemblyVersion()
    {
        var infoVer = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+');
            return plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
        }

        return "0.2.0-beta";
    }
}
