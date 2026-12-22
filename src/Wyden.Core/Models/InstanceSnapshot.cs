namespace Wyden.Core.Models;

public sealed class InstanceSnapshotModEntry
{
    public string FileName { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public string DisplayName { get; set; } = string.Empty;
    public string? VersionNumber { get; set; }
    public ModPlatform Platform { get; set; } = ModPlatform.Local;
    public string? ProjectId { get; set; }
    public string? VersionId { get; set; }
    public string? IconUrl { get; set; }
    public string Sha512 { get; set; } = string.Empty;
    public string? Sha1 { get; set; }
    public uint? Murmur2 { get; set; }
}

public sealed class InstanceSnapshot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string InstanceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Note { get; set; }
    public bool IsAuto { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string MinecraftVersion { get; set; } = string.Empty;
    public ModLoaderType LoaderType { get; set; }
    public string? LoaderVersion { get; set; }
    public bool HasConfigArchive { get; set; }
    public List<InstanceSnapshotModEntry> Mods { get; set; } = [];

    public int TotalModsCount => Mods.Count;
    public int EnabledModsCount => Mods.Count(m => m.IsEnabled);
}

public sealed record InstanceSnapshotDiff(
    IReadOnlyList<string> AddedSinceSnapshot,
    IReadOnlyList<string> RemovedSinceSnapshot,
    IReadOnlyList<string> ChangedStateOrVersion,
    bool MinecraftVersionChanged,
    bool LoaderChanged)
{
    public bool HasChanges =>
        AddedSinceSnapshot.Count > 0 ||
        RemovedSinceSnapshot.Count > 0 ||
        ChangedStateOrVersion.Count > 0 ||
        MinecraftVersionChanged ||
        LoaderChanged;
}

public sealed record SnapshotRestoreResult(
    int RestoredModsCount,
    int RemovedExtraModsCount,
    bool RestoredConfigs,
    IReadOnlyList<string> MissingPoolFiles);

public enum ModBisectState
{
    Running = 0,
    FoundCulprit = 1,
    NoCulpritFound = 2
}

public enum ModBisectFinishAction
{
    CancelRestoreAll = 0,
    KeepCulpritDisabled = 1,
    DeleteCulpritToRecycleBin = 2
}

public sealed class ModBisectStepRecord
{
    public int StepNumber { get; set; }
    public int TestedCount { get; set; }
    public bool IssueReproduced { get; set; }
    public int RemainingSuspectsCount { get; set; }
}

public sealed class ModBisectSession
{
    public string InstanceId { get; set; } = string.Empty;
    public string BaselineSnapshotId { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public int StepNumber { get; set; } = 1;
    public int EstimatedTotalSteps { get; set; } = 1;
    public ModBisectState State { get; set; } = ModBisectState.Running;

    /// <summary>Core library mods kept enabled during bisection to avoid false missing-dependency crashes.</summary>
    public List<string> PinnedLibraryFiles { get; set; } = [];

    /// <summary>Base filenames (without .disabled) still under suspicion.</summary>
    public List<string> SuspectFiles { get; set; } = [];

    /// <summary>Suspect base filenames currently enabled in this step.</summary>
    public List<string> ActiveHalfFiles { get; set; } = [];

    /// <summary>Suspect base filenames currently disabled in this step.</summary>
    public List<string> InactiveHalfFiles { get; set; } = [];

    /// <summary>All suspect base filenames from the initial start (so non-suspects stay disabled during steps).</summary>
    public List<string> AllInitialSuspectFiles { get; set; } = [];

    public string? CulpritFileName { get; set; }
    public string? CulpritDisplayName { get; set; }
    public List<ModBisectStepRecord> History { get; set; } = [];
}

public sealed record ModBisectFinishResult(
    bool RestoredBaseline,
    string? CulpritFileName,
    ModBisectFinishAction ActionTaken,
    string Message);
