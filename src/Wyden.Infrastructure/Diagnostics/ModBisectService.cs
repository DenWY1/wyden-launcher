using System.Text;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Mods;

namespace Wyden.Infrastructure.Diagnostics;

public sealed class ModBisectService : IModBisectService
{
    private const string SessionFileName = ".wyden-bisect.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static readonly HashSet<string> CoreLibraryModIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "fabric-api",
        "fabric",
        "quilted_fabric_api",
        "qsl",
        "quilt_base",
        "qkl",
        "fabric-language-kotlin",
        "fabric-language-scala",
        "cloth-config",
        "cloth-config2",
        "yet_another_config_lib_v3",
        "yacl",
        "architectury",
        "geckolib",
        "geckolib3",
        "citadel",
        "curios",
        "moonlight",
        "balm",
        "puzzleslib",
        "kotlinforforge",
        "kffmod",
        "placeholder-api",
        "collective",
        "flib",
        "resourcefullib",
        "resourcefulconfig",
        "owo",
        "owolib",
        "trinkets",
        "cardinal-components",
        "cardinal-components-base",
        "iceberg",
        "bookshelf",
        "supermartijn642corelib",
        "supermartijn642configlib",
        "forgeconfigapiport",
        "azurelib",
        "creativecore",
        "cupboard",
        "framework",
        "octolib",
        "fzzy_config",
        "cicada"
    };

    private static readonly string[] CoreLibraryFilePrefixes =
    [
        "fabric-api",
        "qfapi",
        "quilted-fabric-api",
        "qsl",
        "quilt-standard-libraries",
        "fabric-language-kotlin",
        "cloth-config",
        "yet_another_config_lib",
        "yet-another-config-lib",
        "yacl",
        "architectury",
        "geckolib",
        "citadel",
        "curios",
        "moonlight",
        "balm",
        "puzzleslib",
        "kotlinforforge",
        "collective",
        "resourcefullib",
        "resourcefulconfig",
        "owo-lib",
        "trinkets",
        "cardinal-components",
        "bookshelf",
        "forgeconfigapiport",
        "creativecore",
        "fzzy_config"
    ];

    private readonly IPathService _pathService;
    private readonly IModRepository _modRepository;
    private readonly IModManagementService _modManagementService;
    private readonly IInstanceSnapshotService _snapshotService;
    private readonly IInstanceManifestService _manifestService;

    public ModBisectService(
        IPathService pathService,
        IModRepository modRepository,
        IModManagementService modManagementService,
        IInstanceSnapshotService snapshotService,
        IInstanceManifestService manifestService)
    {
        _pathService = pathService;
        _modRepository = modRepository;
        _modManagementService = modManagementService;
        _snapshotService = snapshotService;
        _manifestService = manifestService;
    }

    public async Task<ModBisectSession?> GetActiveSessionAsync(Instance instance, CancellationToken ct = default)
    {
        var path = GetSessionFilePath(instance);
        if (!File.Exists(path))
            return null;

        try
        {
            var json = await File.ReadAllTextAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<ModBisectSession>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public async Task<ModBisectSession> StartAsync(
        Instance instance,
        IReadOnlyList<string>? extraPinnedFiles = null,
        CancellationToken ct = default)
    {
        var existing = await GetActiveSessionAsync(instance, ct).ConfigureAwait(false);
        if (existing is not null)
            throw new InvalidOperationException("Завершите или отмените текущую сессию Mod Bisect перед запуском новой.");

        var modsDir = _pathService.GetInstanceModsDirectory(instance.EffectiveFolderKey);
        if (!Directory.Exists(modsDir))
            throw new InvalidOperationException("В сборке нет папки mods.");

        var enabledJars = Directory.EnumerateFiles(modsDir, "*.jar")
            .Where(f => !f.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (enabledJars.Count < 2)
            throw new InvalidOperationException("Для Mod Bisect нужно минимум 2 включённых мода.");

        var baselineSnapshot = await _snapshotService.CreateSnapshotAsync(
            instance,
            "Mod Bisect (baseline)",
            note: $"Auto baseline before bisecting {enabledJars.Count} mods",
            isAuto: true,
            includeConfigs: false,
            ct: ct).ConfigureAwait(false);

        var extraPinned = new HashSet<string>(
            (extraPinnedFiles ?? []).Select(NormalizeBaseFileName),
            StringComparer.OrdinalIgnoreCase);

        var pinned = new List<string>();
        var suspects = new List<string>();

        await Task.Run(() =>
        {
            foreach (var fullPath in enabledJars)
            {
                ct.ThrowIfCancellationRequested();
                var fileName = Path.GetFileName(fullPath);
                if (extraPinned.Contains(fileName) || IsCoreLibraryMod(fullPath, fileName))
                    pinned.Add(fileName);
                else
                    suspects.Add(fileName);
            }
        }, ct).ConfigureAwait(false);

        // If pinning left fewer than 2 suspects (e.g. tiny pack with mostly libraries), bisect all enabled mods
        if (suspects.Count < 2)
        {
            suspects = enabledJars.Select(Path.GetFileName).OfType<string>().ToList();
            pinned.Clear();
        }

        var mid = suspects.Count / 2;
        var activeHalf = suspects.Take(mid).ToList();
        var inactiveHalf = suspects.Skip(mid).ToList();

        var session = new ModBisectSession
        {
            InstanceId = instance.Id,
            BaselineSnapshotId = baselineSnapshot.Id,
            StartedAt = DateTimeOffset.UtcNow,
            StepNumber = 1,
            EstimatedTotalSteps = Math.Max(1, (int)Math.Ceiling(Math.Log2(suspects.Count))),
            State = ModBisectState.Running,
            PinnedLibraryFiles = pinned,
            SuspectFiles = suspects,
            ActiveHalfFiles = activeHalf,
            InactiveHalfFiles = inactiveHalf,
            AllInitialSuspectFiles = suspects.ToList(),
            History = []
        };

        await SaveSessionAtomicAsync(instance, session, ct).ConfigureAwait(false);
        await ApplyStepModStatesAsync(instance, session, ct).ConfigureAwait(false);
        return session;
    }

    public async Task<ModBisectSession> ReportStepResultAsync(
        Instance instance,
        bool issueReproduced,
        CancellationToken ct = default)
    {
        var session = await GetActiveSessionAsync(instance, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Активная сессия Mod Bisect не найдена.");

        if (session.State != ModBisectState.Running)
            return session;

        var nextSuspects = (issueReproduced ? session.ActiveHalfFiles : session.InactiveHalfFiles)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        session.History.Add(new ModBisectStepRecord
        {
            StepNumber = session.StepNumber,
            TestedCount = session.ActiveHalfFiles.Count,
            IssueReproduced = issueReproduced,
            RemainingSuspectsCount = nextSuspects.Count
        });

        if (nextSuspects.Count == 1)
        {
            // If this single candidate came from the inactive half (never tested on its own yet),
            // run one final verification step with ONLY this candidate enabled so a healthy pack
            // or a 2-mod conflict does not blame an innocent single mod.
            if (!issueReproduced)
            {
                session.SuspectFiles = nextSuspects;
                session.ActiveHalfFiles = nextSuspects;
                session.InactiveHalfFiles = [];
                session.StepNumber++;

                await SaveSessionAtomicAsync(instance, session, ct).ConfigureAwait(false);
                await ApplyStepModStatesAsync(instance, session, ct).ConfigureAwait(false);
                return session;
            }

            var culpritFile = nextSuspects[0];
            session.SuspectFiles = nextSuspects;
            session.ActiveHalfFiles = nextSuspects;
            session.InactiveHalfFiles = [];
            session.CulpritFileName = culpritFile;
            session.CulpritDisplayName = await ResolveModDisplayNameAsync(instance, culpritFile, ct).ConfigureAwait(false);
            session.State = ModBisectState.FoundCulprit;

            await SaveSessionAtomicAsync(instance, session, ct).ConfigureAwait(false);
            return session;
        }

        if (nextSuspects.Count == 0)
        {
            session.SuspectFiles = [];
            session.ActiveHalfFiles = [];
            session.InactiveHalfFiles = [];
            session.State = ModBisectState.NoCulpritFound;

            await SaveSessionAtomicAsync(instance, session, ct).ConfigureAwait(false);
            return session;
        }

        var mid = nextSuspects.Count / 2;
        session.SuspectFiles = nextSuspects;
        session.ActiveHalfFiles = nextSuspects.Take(mid).ToList();
        session.InactiveHalfFiles = nextSuspects.Skip(mid).ToList();
        session.StepNumber++;

        await SaveSessionAtomicAsync(instance, session, ct).ConfigureAwait(false);
        await ApplyStepModStatesAsync(instance, session, ct).ConfigureAwait(false);
        return session;
    }

    public async Task<ModBisectFinishResult> FinishAndRestoreAsync(
        Instance instance,
        ModBisectFinishAction action,
        CancellationToken ct = default)
    {
        var session = await GetActiveSessionAsync(instance, ct).ConfigureAwait(false);
        if (session is null)
        {
            return new ModBisectFinishResult(
                RestoredBaseline: false,
                CulpritFileName: null,
                ActionTaken: action,
                Message: "No active Mod Bisect session.");
        }

        var restoredBaseline = false;
        var modsDir = _pathService.GetInstanceModsDirectory(instance.EffectiveFolderKey);
        if (!string.IsNullOrWhiteSpace(session.BaselineSnapshotId))
        {
            try
            {
                await _snapshotService.RestoreSnapshotAsync(instance, session.BaselineSnapshotId, ct).ConfigureAwait(false);
                restoredBaseline = true;
            }
            catch (FileNotFoundException)
            {
                // Baseline snapshot was manually deleted: re-enable all tracked mods so the session can still finish cleanly.
                var allTracked = session.PinnedLibraryFiles
                    .Concat(session.AllInitialSuspectFiles)
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var baseName in allTracked)
                {
                    var enabledPath = Path.Combine(modsDir, baseName);
                    var disabledPath = Path.Combine(modsDir, baseName + ".disabled");
                    if (!File.Exists(enabledPath) && File.Exists(disabledPath))
                    {
                        File.Move(disabledPath, enabledPath, overwrite: true);
                        await _modRepository.UpdateFileAndEnabledAsync(instance.Id, baseName + ".disabled", baseName, true, ct).ConfigureAwait(false);
                    }
                }
                await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
            }
        }

        var culpritFile = session.CulpritFileName;
        var culpritLabel = session.CulpritDisplayName ?? culpritFile;

        if (!string.IsNullOrWhiteSpace(culpritFile))
        {
            var baseName = NormalizeBaseFileName(culpritFile);
            var enabledPath = Path.Combine(modsDir, baseName);
            var disabledPath = Path.Combine(modsDir, baseName + ".disabled");

            if (action == ModBisectFinishAction.KeepCulpritDisabled)
            {
                if (File.Exists(enabledPath))
                {
                    File.Move(enabledPath, disabledPath, overwrite: true);
                    await _modRepository.UpdateFileAndEnabledAsync(instance.Id, baseName, baseName + ".disabled", false, ct).ConfigureAwait(false);
                    await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
                }
            }
            else if (action == ModBisectFinishAction.DeleteCulpritToRecycleBin)
            {
                var pathToDelete = File.Exists(enabledPath)
                    ? enabledPath
                    : File.Exists(disabledPath)
                        ? disabledPath
                        : null;

                if (pathToDelete is not null)
                {
                    var actualName = Path.GetFileName(pathToDelete);
                    await _modManagementService.DeletePathAsync(pathToDelete, moveToRecycleBin: true, ct).ConfigureAwait(false);
                    await _modRepository.DeleteByFileNameAsync(instance.Id, actualName, ct).ConfigureAwait(false);
                    await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
                }
            }
        }

        var sessionPath = GetSessionFilePath(instance);
        if (File.Exists(sessionPath))
            File.Delete(sessionPath);

        var message = action switch
        {
            ModBisectFinishAction.KeepCulpritDisabled when !string.IsNullOrWhiteSpace(culpritLabel) =>
                $"Restored baseline and disabled {culpritLabel}.",
            ModBisectFinishAction.DeleteCulpritToRecycleBin when !string.IsNullOrWhiteSpace(culpritLabel) =>
                $"Restored baseline and moved {culpritLabel} to Recycle Bin.",
            _ => "Restored instance to pre-bisect baseline."
        };

        return new ModBisectFinishResult(restoredBaseline, culpritFile, action, message);
    }

    private async Task ApplyStepModStatesAsync(Instance instance, ModBisectSession session, CancellationToken ct)
    {
        var modsDir = _pathService.GetInstanceModsDirectory(instance.EffectiveFolderKey);
        var shouldBeEnabled = new HashSet<string>(session.PinnedLibraryFiles, StringComparer.OrdinalIgnoreCase);
        foreach (var active in session.ActiveHalfFiles)
            shouldBeEnabled.Add(active);

        var trackedFiles = new HashSet<string>(session.PinnedLibraryFiles, StringComparer.OrdinalIgnoreCase);
        foreach (var suspect in session.AllInitialSuspectFiles)
            trackedFiles.Add(suspect);

        foreach (var baseName in trackedFiles)
        {
            ct.ThrowIfCancellationRequested();
            var enable = shouldBeEnabled.Contains(baseName);
            var enabledPath = Path.Combine(modsDir, baseName);
            var disabledPath = Path.Combine(modsDir, baseName + ".disabled");

            if (enable)
            {
                if (!File.Exists(enabledPath) && File.Exists(disabledPath))
                {
                    File.Move(disabledPath, enabledPath, overwrite: true);
                    await _modRepository.UpdateFileAndEnabledAsync(instance.Id, baseName + ".disabled", baseName, true, ct).ConfigureAwait(false);
                }
            }
            else
            {
                if (File.Exists(enabledPath))
                {
                    File.Move(enabledPath, disabledPath, overwrite: true);
                    await _modRepository.UpdateFileAndEnabledAsync(instance.Id, baseName, baseName + ".disabled", false, ct).ConfigureAwait(false);
                }
            }
        }

        await _manifestService.SaveAsync(instance, null, ct).ConfigureAwait(false);
    }

    private async Task<string> ResolveModDisplayNameAsync(Instance instance, string baseFileName, CancellationToken ct)
    {
        var modsDir = _pathService.GetInstanceModsDirectory(instance.EffectiveFolderKey);
        var enabledPath = Path.Combine(modsDir, baseFileName);
        var disabledPath = Path.Combine(modsDir, baseFileName + ".disabled");
        var existingPath = File.Exists(enabledPath) ? enabledPath : (File.Exists(disabledPath) ? disabledPath : null);

        if (existingPath is not null)
        {
            var parsed = await Task.Run(() => ModJarInspector.Inspect(existingPath), ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(parsed.DisplayName))
                return parsed.DisplayName;
        }

        var dbMods = await _modRepository.GetByInstanceAsync(instance.Id, ct).ConfigureAwait(false);
        var match = dbMods.FirstOrDefault(m =>
            string.Equals(NormalizeBaseFileName(m.FileName), baseFileName, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(match?.DisplayName))
            return match.DisplayName;

        return baseFileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
            ? baseFileName[..^4]
            : baseFileName;
    }

    private static bool IsCoreLibraryMod(string fullPath, string fileName)
    {
        var parsed = ModJarInspector.Inspect(fullPath);
        if (!string.IsNullOrWhiteSpace(parsed.ModId) && CoreLibraryModIds.Contains(parsed.ModId))
            return true;

        var lower = fileName.ToLowerInvariant();
        foreach (var prefix in CoreLibraryFilePrefixes)
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private async Task SaveSessionAtomicAsync(Instance instance, ModBisectSession session, CancellationToken ct)
    {
        var path = GetSessionFilePath(instance);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(session, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
        File.Move(tempPath, path, overwrite: true);
    }

    private string GetSessionFilePath(Instance instance) =>
        Path.Combine(_pathService.GetInstanceDirectory(instance.EffectiveFolderKey), SessionFileName);

    private static string NormalizeBaseFileName(string fileName) =>
        fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^9]
            : fileName;
}
