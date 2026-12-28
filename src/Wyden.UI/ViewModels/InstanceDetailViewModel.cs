using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Helpers;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Mods;
using Wyden.UI.Rendering;
using Wyden.UI.Services;

namespace Wyden.UI.ViewModels;

public sealed partial class LocalContentFileItem : ViewModelBase
{
    public LocalContentFileItem(
        string fullPath,
        string fileName,
        long sizeBytes,
        bool isEnabled,
        DateTimeOffset modifiedAt,
        string? iconUrl = null,
        ModContentType contentType = ModContentType.ResourcePack)
    {
        FullPath = fullPath;
        _fileName = fileName;
        SizeBytes = sizeBytes;
        _isEnabled = isEnabled;
        ModifiedAt = modifiedAt;
        IconUrl = iconUrl;
        ContentType = contentType;
        IsDirectory = Directory.Exists(fullPath);
    }

    public string FullPath { get; set; }
    public bool IsDirectory { get; }
    public ModContentType ContentType { get; set; }
    public ModPlatform Platform { get; set; } = ModPlatform.Local;
    public string? ProjectId { get; set; }
    public string? VersionId { get; set; }
    public string? VersionNumber { get; set; }
    public string? DisplayNameOverride { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    [NotifyPropertyChangedFor(nameof(EffectiveDisplayName))]
    private string _fileName;

    public long SizeBytes { get; }
    public DateTimeOffset ModifiedAt { get; }
    public string? IconUrl { get; set; }

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private Bitmap? _iconBitmap;

    public bool CanSwitchVersion => !IsDirectory;
    public string EffectiveDisplayName => !string.IsNullOrWhiteSpace(DisplayNameOverride) ? DisplayNameOverride : DisplayName;
    public string VersionTag => !string.IsNullOrWhiteSpace(VersionNumber)
        ? (VersionNumber!.StartsWith('v') ? VersionNumber : $"v{VersionNumber}")
        : L("Версия", "Version");

    public void ApplyCatalogMetadata(ModItem db)
    {
        Platform = db.Platform;
        ProjectId = db.ProjectId;
        VersionId = db.VersionId;
        VersionNumber = db.VersionNumber;
        if (!string.IsNullOrWhiteSpace(db.DisplayName))
            DisplayNameOverride = db.DisplayName;
        if (!string.IsNullOrWhiteSpace(db.IconUrl))
            IconUrl = db.IconUrl;
        OnPropertyChanged(nameof(EffectiveDisplayName));
        OnPropertyChanged(nameof(VersionTag));
    }

    public string DisplayName =>
        FileName.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)
            ? FileName[..^13]
            : FileName.EndsWith(".zip.disabled", StringComparison.OrdinalIgnoreCase)
                ? FileName[..^13]
                : FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                    ? FileName[..^4]
                    : FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                        ? FileName[..^4]
                        : FileName;

    public string SizeLabel =>
        SizeBytes >= 1024 * 1024
            ? L($"{SizeBytes / (1024.0 * 1024.0):0.0} МБ", $"{SizeBytes / (1024.0 * 1024.0):0.0} MB")
            : L($"{Math.Max(1, SizeBytes / 1024)} КБ", $"{Math.Max(1, SizeBytes / 1024)} KB");

    public string ModifiedLabel => ModifiedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
}

public sealed partial class InstalledModRowViewModel : ViewModelBase
{
    private readonly Action _onSelectionChanged;

    public InstalledModRowViewModel(InstalledModEntry entry, Action onSelectionChanged)
    {
        Entry = entry;
        _onSelectionChanged = onSelectionChanged;
        _isEnabled = entry.IsEnabled;
    }

    public InstalledModEntry Entry { get; private set; }

    public string DisplayName => Entry.DisplayName;
    public string FileName => Entry.FileName;
    public string? ModId => Entry.ModId;
    public bool HasModId => !string.IsNullOrWhiteSpace(Entry.ModId);
    public string? VersionNumber => Entry.VersionNumber;
    public bool HasVersion => !string.IsNullOrWhiteSpace(Entry.VersionNumber);
    public string VersionTag => HasVersion ? (Entry.VersionNumber!.StartsWith('v') ? Entry.VersionNumber : $"v{Entry.VersionNumber}") : L("Версия", "Version");
    public string PlatformTag => Entry.Platform switch
    {
        ModPlatform.Modrinth => "Modrinth",
        ModPlatform.CurseForge => "CurseForge",
        _ => string.Empty
    };

    public string SubtitleLine => HasModId
        ? $"{Entry.ModId}  ·  {Entry.FileName}"
        : Entry.FileName;

    public string SizeLabel =>
        Entry.SizeBytes >= 1024 * 1024
            ? L($"{Entry.SizeBytes / (1024.0 * 1024.0):0.0} МБ", $"{Entry.SizeBytes / (1024.0 * 1024.0):0.0} MB")
            : L($"{Math.Max(1, Entry.SizeBytes / 1024)} КБ", $"{Math.Max(1, Entry.SizeBytes / 1024)} KB");

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private Bitmap? _iconBitmap;

    [ObservableProperty]
    private ModUpdateCandidate? _availableUpdate;

    public bool HasAvailableUpdate => AvailableUpdate is not null;
    public string UpdateVersionLabel => AvailableUpdate is null ? string.Empty : AvailableUpdate.LatestVersion.VersionNumber;
    public string UpdateTooltip => AvailableUpdate is null ? string.Empty : L($"Обновить до {AvailableUpdate.LatestVersion.VersionNumber}", $"Update to {AvailableUpdate.LatestVersion.VersionNumber}");

    partial void OnIsSelectedChanged(bool value) => _onSelectionChanged();

    partial void OnAvailableUpdateChanged(ModUpdateCandidate? value)
    {
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(UpdateVersionLabel));
        OnPropertyChanged(nameof(UpdateTooltip));
    }

    public void UpdateEntry(InstalledModEntry updated)
    {
        Entry = updated;
        IsEnabled = updated.IsEnabled;
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(SubtitleLine));
    }
}

public sealed record ModDependencyWarningRow(string SummaryText);

public sealed class ModVersionSwitchOptionViewModel : ViewModelBase
{
    public ModVersionSwitchOptionViewModel(ModVersionFile version, bool isCurrent)
    {
        Version = version;
        IsCurrent = isCurrent;
        GameVersionsSummary = string.Join(", ", version.GameVersions.Take(3));
        LoadersSummary = string.Join(", ", version.Loaders.Select(l => l.ToString()));
    }

    public ModVersionFile Version { get; }
    public bool IsCurrent { get; }
    public string DisplayName => Version.DisplayName;
    public string VersionNumber => Version.VersionNumber;
    public string FileName => Version.FileName;
    public string GameVersionsSummary { get; }
    public string LoadersSummary { get; }
    public string DateLabel => Version.PublishedAt.ToLocalTime().ToString("dd.MM.yyyy");
    public bool IsBlockedDistribution => !Version.AllowDistribution || string.IsNullOrWhiteSpace(Version.DownloadUrl);
    public bool CanInstall => !IsCurrent && !IsBlockedDistribution;

    public bool IsPreRelease =>
        string.Equals(Version.VersionType, "beta", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Version.VersionType, "alpha", StringComparison.OrdinalIgnoreCase);

    public string ChannelBadge => Version.VersionType?.ToLowerInvariant() switch
    {
        "beta" => "Beta",
        "alpha" => "Alpha",
        _ => string.Empty
    };

    public string SizeLabel => Version.FileSize >= 1024 * 1024
        ? L($"{Version.FileSize / (1024.0 * 1024.0):0.0} МБ", $"{Version.FileSize / (1024.0 * 1024.0):0.0} MB")
        : L($"{Math.Max(1, Version.FileSize / 1024)} КБ", $"{Math.Max(1, Version.FileSize / 1024)} KB");

    public string MetaLine
    {
        get
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(GameVersionsSummary))
                parts.Add(GameVersionsSummary);
            parts.Add(DateLabel);
            parts.Add(SizeLabel);
            return string.Join("  ·  ", parts);
        }
    }
}

public sealed class InstanceUpgradeRowViewModel : ViewModelBase
{
    public InstanceUpgradeRowViewModel(InstanceUpgradePlanItem item)
    {
        Item = item;
    }

    public InstanceUpgradePlanItem Item { get; }
    public string DisplayName => Item.DisplayName;
    public string Reason => Item.Reason;
    public bool IsUpgrade => Item.Action == InstanceUpgradeItemAction.Upgrade;
    public bool IsDependency => Item.Action == InstanceUpgradeItemAction.InstallDependency;
    public bool IsDisable => Item.Action == InstanceUpgradeItemAction.DisableIncompatible;
    public bool IsBlocked => Item.Action == InstanceUpgradeItemAction.ManualBlocked;
    public bool IsKeep => Item.Action is InstanceUpgradeItemAction.KeepCompatible or InstanceUpgradeItemAction.KeepLocalUnknown;

    public string VersionTransition => Item.Action switch
    {
        InstanceUpgradeItemAction.Upgrade when !string.IsNullOrWhiteSpace(Item.CurrentVersionNumber) && Item.TargetVersion is not null =>
            $"{Item.CurrentVersionNumber} → {Item.TargetVersion.VersionNumber}",
        InstanceUpgradeItemAction.Upgrade when Item.TargetVersion is not null =>
            $"→ {Item.TargetVersion.VersionNumber}",
        InstanceUpgradeItemAction.InstallDependency when Item.TargetVersion is not null =>
            $"+ {Item.TargetVersion.VersionNumber}",
        InstanceUpgradeItemAction.ManualBlocked when Item.TargetVersion is not null =>
            $"→ {Item.TargetVersion.VersionNumber}",
        _ => Item.CurrentVersionNumber ?? Item.InstalledFileName
    };

    public string ActionBadge => Item.Action switch
    {
        InstanceUpgradeItemAction.Upgrade => L("Обновится", "Upgrade"),
        InstanceUpgradeItemAction.InstallDependency => L("Зависимость", "Dependency"),
        InstanceUpgradeItemAction.DisableIncompatible => L("Отключится", "Disable"),
        InstanceUpgradeItemAction.ManualBlocked => L("Вручную", "Manual"),
        InstanceUpgradeItemAction.KeepLocalUnknown => L("Локальный", "Local"),
        _ => L("Совместим", "Compatible")
    };

    public string ContentTypeTag => Item.ContentType switch
    {
        ModContentType.ResourcePack => L("Ресурспак", "Resource pack"),
        ModContentType.ShaderPack => L("Шейдер", "Shader"),
        ModContentType.DataPack => L("Датапак", "Datapack"),
        _ => L("Мод", "Mod")
    };
}

internal sealed record ContentVersionSwitchTarget(
    ModContentType ContentType,
    ModPlatform Platform,
    string? ProjectId,
    string? VersionId,
    string? VersionNumber,
    string DisplayName,
    string FileName,
    string FullPath,
    string? IconUrl,
    InstalledModRowViewModel? ModRow = null,
    LocalContentFileItem? ContentItem = null);

public sealed record WorldBackupRowViewModel(
    string FileName,
    string FullPath,
    string WorldName,
    long SizeBytes,
    DateTimeOffset CreatedAt)
{
    public string SizeLabel =>
        SizeBytes >= 1024 * 1024
            ? $"{SizeBytes / (1024.0 * 1024.0):0.0} МБ"
            : $"{Math.Max(1, SizeBytes / 1024)} КБ";

    public string CreatedLabel => CreatedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
}

public sealed partial class InstanceSnapshotRowViewModel : ViewModelBase
{
    public InstanceSnapshotRowViewModel(InstanceSnapshot snapshot)
    {
        Snapshot = snapshot;
    }

    public InstanceSnapshot Snapshot { get; }
    public string Id => Snapshot.Id;
    public string Name => Snapshot.Name;
    public string? Note => Snapshot.Note;
    public bool HasNote => !string.IsNullOrWhiteSpace(Snapshot.Note);
    public bool IsAuto => Snapshot.IsAuto;
    public bool HasConfigArchive => Snapshot.HasConfigArchive;
    public string CreatedLabel => Snapshot.CreatedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm");

    public string MetaLine
    {
        get
        {
            var loaderText = Snapshot.LoaderType == ModLoaderType.Vanilla
                ? "Vanilla"
                : string.IsNullOrWhiteSpace(Snapshot.LoaderVersion)
                    ? Snapshot.LoaderType.ToString()
                    : $"{Snapshot.LoaderType} {Snapshot.LoaderVersion}";
            var modsPart = L(
                $"модов: {Snapshot.TotalModsCount} (вкл: {Snapshot.EnabledModsCount})",
                $"mods: {Snapshot.TotalModsCount} (on: {Snapshot.EnabledModsCount})");
            return $"{CreatedLabel}  ·  MC {Snapshot.MinecraftVersion}  ·  {loaderText}  ·  {modsPart}";
        }
    }

    [ObservableProperty] private bool _isDiffExpanded;
    [ObservableProperty] private bool _isLoadingDiff;
    [ObservableProperty] private string _diffSummaryText = string.Empty;

    public void SetDiff(InstanceSnapshotDiff diff)
    {
        if (!diff.HasChanges)
        {
            DiffSummaryText = L(
                "Изменений нет — сборка полностью совпадает с этим снапшотом.",
                "No differences — this instance matches the snapshot.");
            return;
        }

        var lines = new List<string>();
        if (diff.MinecraftVersionChanged || diff.LoaderChanged)
        {
            lines.Add(L(
                $"Версия в снапшоте: MC {Snapshot.MinecraftVersion} ({Snapshot.LoaderType} {Snapshot.LoaderVersion})",
                $"Snapshot version: MC {Snapshot.MinecraftVersion} ({Snapshot.LoaderType} {Snapshot.LoaderVersion})"));
        }

        if (diff.AddedSinceSnapshot.Count > 0)
        {
            var preview = string.Join(", ", diff.AddedSinceSnapshot.Take(6));
            var tail = diff.AddedSinceSnapshot.Count > 6 ? $" (+{diff.AddedSinceSnapshot.Count - 6})" : string.Empty;
            lines.Add(L(
                $"Новые после снапшота ({diff.AddedSinceSnapshot.Count}): {preview}{tail}",
                $"Added since snapshot ({diff.AddedSinceSnapshot.Count}): {preview}{tail}"));
        }

        if (diff.RemovedSinceSnapshot.Count > 0)
        {
            var preview = string.Join(", ", diff.RemovedSinceSnapshot.Take(6));
            var tail = diff.RemovedSinceSnapshot.Count > 6 ? $" (+{diff.RemovedSinceSnapshot.Count - 6})" : string.Empty;
            lines.Add(L(
                $"Удалены после снапшота ({diff.RemovedSinceSnapshot.Count}): {preview}{tail}",
                $"Removed since snapshot ({diff.RemovedSinceSnapshot.Count}): {preview}{tail}"));
        }

        if (diff.ChangedStateOrVersion.Count > 0)
        {
            var preview = string.Join(", ", diff.ChangedStateOrVersion.Take(6));
            var tail = diff.ChangedStateOrVersion.Count > 6 ? $" (+{diff.ChangedStateOrVersion.Count - 6})" : string.Empty;
            lines.Add(L(
                $"Изменены (версия или статус, {diff.ChangedStateOrVersion.Count}): {preview}{tail}",
                $"Changed (version or state, {diff.ChangedStateOrVersion.Count}): {preview}{tail}"));
        }

        DiffSummaryText = string.Join(Environment.NewLine, lines);
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(MetaLine));
    }
}

public sealed partial class InstanceDetailViewModel : ViewModelBase
{
    private readonly IInstanceRepository _instanceRepository;
    private readonly IPathService _pathService;
    private readonly IPlatformDialogService _dialogService;
    private readonly IMinecraftVersionCatalog _versionCatalog;
    private readonly IModLoaderService _modLoaderService;
    private readonly IModManagementService _modManagementService;
    private readonly IContentCatalogService _catalogService;
    private readonly IModRepository _modRepository;
    private readonly IInstanceManifestService _manifestService;
    private readonly ISettingsStore _settingsStore;
    private readonly IBackupService _backupService;
    private readonly IInstanceSnapshotService _snapshotService;
    private readonly IModBisectService _modBisectService;
    private readonly IconEditorViewModel _iconEditor;
    private readonly Action _onGoBack;
    private readonly Action<Instance> _onPlayInstance;
    private readonly Action<string> _onCancelOrStopInstance;
    private readonly Action<Instance, ModContentType> _onOpenCatalogForInstance;
    private readonly Action<string> _onAnalyzeCrash;
    private readonly Func<Task> _onLibraryChanged;

    private Instance? _model;
    private Dictionary<string, string?> _lastDbIconByFile = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, ModItem> _lastDbItemsByBaseFile = new(StringComparer.OrdinalIgnoreCase);
    private List<InstalledModRowViewModel> _allMods = [];
    private List<ModUpdateCandidate> _availableModUpdates = [];
    private List<InstalledModEntry> _pendingDeleteMods = [];
    private LocalContentFileItem? _pendingDeleteContentItem;
    private bool _suppressSelectionCallbacks;
    private bool _suppressLoaderReload;
    private bool _mojangVersionsLoaded;
    private CancellationTokenSource? _editLoaderVersionsCts;
    private CancellationTokenSource? _upgradeLoaderVersionsCts;
    private CancellationTokenSource? _upgradePlanCts;
    private CancellationTokenSource? _iconLoadCts;
    private CancellationTokenSource? _modVersionLoadCts;
    private InstanceUpgradePlan? _currentUpgradePlan;

    public InstanceDetailViewModel(
        IInstanceRepository instanceRepository,
        IPathService pathService,
        IPlatformDialogService dialogService,
        IMinecraftVersionCatalog versionCatalog,
        IModLoaderService modLoaderService,
        IModManagementService modManagementService,
        IContentCatalogService catalogService,
        IModRepository modRepository,
        IInstanceManifestService manifestService,
        ISettingsStore settingsStore,
        IBackupService backupService,
        IInstanceSnapshotService snapshotService,
        IModBisectService modBisectService,
        IconEditorViewModel iconEditor,
        Action onGoBack,
        Action<Instance> onPlayInstance,
        Action<string> onCancelOrStopInstance,
        Action<Instance, ModContentType> onOpenCatalogForInstance,
        Action<string> onAnalyzeCrash,
        Func<Task> onLibraryChanged)
    {
        _instanceRepository = instanceRepository;
        _pathService = pathService;
        _dialogService = dialogService;
        _versionCatalog = versionCatalog;
        _modLoaderService = modLoaderService;
        _modManagementService = modManagementService;
        _catalogService = catalogService;
        _modRepository = modRepository;
        _manifestService = manifestService;
        _settingsStore = settingsStore;
        _backupService = backupService;
        _snapshotService = snapshotService;
        _modBisectService = modBisectService;
        _iconEditor = iconEditor;
        _onGoBack = onGoBack;
        _onPlayInstance = onPlayInstance;
        _onCancelOrStopInstance = onCancelOrStopInstance;
        _onOpenCatalogForInstance = onOpenCatalogForInstance;
        _onAnalyzeCrash = onAnalyzeCrash;
        _onLibraryChanged = onLibraryChanged;

        _iconImage = IsometricVoxelIconEngine.GetComposedIcon("blue", "beacon");
        _loaderEmblem = IsometricVoxelIconEngine.GetLoaderEmblem(ModLoaderType.Fabric);

        foreach (var v in new[] { "1.21.4", "1.21.3", "1.21.1", "1.20.6", "1.20.4", "1.20.1", "1.19.4", "1.18.2", "1.16.5", "1.12.2" })
            AvailableMinecraftVersions.Add(v);
    }

    public IconEditorViewModel IconEditor => _iconEditor;

    public ObservableCollection<InstalledModRowViewModel> FilteredMods { get; } = [];
    public ObservableCollection<LocalContentFileItem> ResourcePacks { get; } = [];
    public ObservableCollection<LocalContentFileItem> ShaderPacks { get; } = [];
    public ObservableCollection<DatapackTargetOption> DatapackTargets { get; } = [];
    public ObservableCollection<LocalContentFileItem> DataPacks { get; } = [];
    public ObservableCollection<LocalContentFileItem> Worlds { get; } = [];
    public ObservableCollection<WorldBackupRowViewModel> WorldBackups { get; } = [];
    public ObservableCollection<InstanceSnapshotRowViewModel> Snapshots { get; } = [];
    public ObservableCollection<InstanceGroup> AvailableGroups { get; } = [];
    public ObservableCollection<string> AvailableMinecraftVersions { get; } = [];
    public ObservableCollection<ModLoaderVersionInfo> AvailableEditLoaderVersions { get; } = [];

    // Delete confirmation modal lists
    public ObservableCollection<string> PendingDeleteModNames { get; } = [];
    public ObservableCollection<ModDependencyWarningRow> ReverseDependencyWarnings { get; } = [];

    public IReadOnlyList<ModLoaderType> AvailableLoaders { get; } =
        [ModLoaderType.Vanilla, ModLoaderType.Fabric, ModLoaderType.Quilt, ModLoaderType.Forge, ModLoaderType.NeoForge];

    // Active content tab: 0=Mods, 1=ResourcePacks, 2=Shaders, 3=Worlds, 4=Logs, 6=DataPacks, 7=Snapshots (5 is reserved sentinel for Settings popup)
    [ObservableProperty] private int _activeTabIndex;
    public bool IsTabMods => ActiveTabIndex == 0;
    public bool IsTabResourcePacks => ActiveTabIndex == 1;
    public bool IsTabShaders => ActiveTabIndex == 2;
    public bool IsTabWorlds => ActiveTabIndex == 3;
    public bool IsTabLogs => ActiveTabIndex == 4;
    public bool IsTabDataPacks => ActiveTabIndex == 6;
    public bool IsTabSnapshots => ActiveTabIndex == 7;

    // Snapshots tab state
    [ObservableProperty] private string _createSnapshotName = string.Empty;
    [ObservableProperty] private bool _createSnapshotIncludeConfigs;
    [ObservableProperty] private bool _isSnapshotBusy;
    [ObservableProperty] private string? _snapshotsStatusMessage;
    [ObservableProperty] private bool _snapshotsStatusIsError;

    partial void OnSnapshotsStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !SnapshotsStatusIsError && !IsSnapshotBusy)
            ScheduleAutoClear("snapshots-status", () => SnapshotsStatusMessage = null, 4500);
        else
            CancelAutoClear("snapshots-status");
    }

    // Mod Bisect state
    [ObservableProperty] private ModBisectSession? _activeBisectSession;
    [ObservableProperty] private bool _isBisectBusy;
    [ObservableProperty] private bool _isBisectConfirmOpen;

    public bool HasActiveBisect => ActiveBisectSession is not null;
    public bool IsBisectRunning => ActiveBisectSession?.State == ModBisectState.Running;
    public bool IsBisectFoundCulprit => ActiveBisectSession?.State == ModBisectState.FoundCulprit;
    public bool IsBisectNoCulprit => ActiveBisectSession?.State == ModBisectState.NoCulpritFound;
    public bool CanStartModBisect => !HasActiveBisect && !IsBisectConfirmOpen && !IsBisectBusy && _allMods.Count(m => m.IsEnabled) >= 2;
    public string BisectCulpritName => ActiveBisectSession?.CulpritDisplayName ?? ActiveBisectSession?.CulpritFileName ?? string.Empty;
    public string BisectCulpritFile => ActiveBisectSession?.CulpritFileName ?? string.Empty;

    public string BisectStepHeader => ActiveBisectSession is null
        ? string.Empty
        : L(
            $"Mod Bisect · Шаг {ActiveBisectSession.StepNumber} из ~{ActiveBisectSession.EstimatedTotalSteps}",
            $"Mod Bisect · Step {ActiveBisectSession.StepNumber} of ~{ActiveBisectSession.EstimatedTotalSteps}");

    public string BisectStepBody
    {
        get
        {
            var s = ActiveBisectSession;
            if (s is null)
                return string.Empty;

            var pinnedNote = s.PinnedLibraryFiles.Count > 0
                ? L($" (+ {s.PinnedLibraryFiles.Count} базовых библ. закреплены)", $" (+ {s.PinnedLibraryFiles.Count} core libs pinned)")
                : string.Empty;

            return L(
                $"Сейчас активна тестовая половина: {s.ActiveHalfFiles.Count} из {s.SuspectFiles.Count} подозреваемых модов{pinnedNote}. Запустите Minecraft и отметьте результат.",
                $"Testing active half: {s.ActiveHalfFiles.Count} of {s.SuspectFiles.Count} suspect mods{pinnedNote}. Launch Minecraft and report whether the issue still happens.");
        }
    }

    partial void OnActiveBisectSessionChanged(ModBisectSession? value)
    {
        OnPropertyChanged(nameof(HasActiveBisect));
        OnPropertyChanged(nameof(IsBisectRunning));
        OnPropertyChanged(nameof(IsBisectFoundCulprit));
        OnPropertyChanged(nameof(IsBisectNoCulprit));
        OnPropertyChanged(nameof(CanStartModBisect));
        OnPropertyChanged(nameof(BisectStepHeader));
        OnPropertyChanged(nameof(BisectStepBody));
        OnPropertyChanged(nameof(BisectCulpritName));
        OnPropertyChanged(nameof(BisectCulpritFile));
    }

    partial void OnIsBisectBusyChanged(bool value) => OnPropertyChanged(nameof(CanStartModBisect));
    partial void OnIsBisectConfirmOpenChanged(bool value) => OnPropertyChanged(nameof(CanStartModBisect));

    [ObservableProperty] private DatapackTargetOption? _selectedDatapackTarget;
    [ObservableProperty] private string? _datapacksStatusMessage;
    [ObservableProperty] private string? _resourcePacksStatusMessage;
    [ObservableProperty] private string? _shaderPacksStatusMessage;

    partial void OnResourcePacksStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("rp-status", () => ResourcePacksStatusMessage = null, 4000);
        else
            CancelAutoClear("rp-status");
    }

    partial void OnShaderPacksStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("shader-status", () => ShaderPacksStatusMessage = null, 4000);
        else
            CancelAutoClear("shader-status");
    }

    partial void OnDatapacksStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("datapacks-status", () => DatapacksStatusMessage = null, 4000);
        else
            CancelAutoClear("datapacks-status");
    }

    partial void OnSelectedDatapackTargetChanged(DatapackTargetOption? value)
    {
        ReloadSelectedTargetDataPacks();
    }

    // Popup Modal: Instance Settings & Selective Export
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveInstanceSettingsModal))] private bool _isInstanceSettingsModalOpen;
    public InstanceDetailViewModel? ActiveInstanceSettingsModal => IsInstanceSettingsModalOpen ? this : null;
    [ObservableProperty] private int _settingsTabIndex; // 0=General, 1=Java/RAM, 2=Export & Actions
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveExportModal))] private bool _isExportModalOpen;
    public InstanceDetailViewModel? ActiveExportModal => IsExportModalOpen ? this : null;
    [ObservableProperty] private bool _isExporting;
    [ObservableProperty] private string? _exportStatusMessage;
    [ObservableProperty] private bool _exportAllMode;
    [ObservableProperty] private bool _exportIncludeMods = true;
    [ObservableProperty] private bool _exportIncludeConfigs = true;
    [ObservableProperty] private bool _exportIncludeOptions = true;
    [ObservableProperty] private bool _exportIncludeResourcePacks = true;
    [ObservableProperty] private bool _exportIncludeShaderPacks = true;
    [ObservableProperty] private bool _exportIncludeWorlds;
    [ObservableProperty] private bool _exportIncludeServers;
    [ObservableProperty] private bool _exportIncludeScreenshots;
    [ObservableProperty] private bool _isWorldBackupBusy;
    [ObservableProperty] private string? _worldsStatusMessage;

    public bool IsExportCustomMode => !ExportAllMode;
    public bool CanExportNow => !IsExporting && (ExportAllMode || ExportIncludeMods || ExportIncludeConfigs ||
        ExportIncludeOptions || ExportIncludeResourcePacks || ExportIncludeShaderPacks ||
        ExportIncludeWorlds || ExportIncludeServers || ExportIncludeScreenshots);

    partial void OnIsExportingChanged(bool value) => OnPropertyChanged(nameof(CanExportNow));
    partial void OnExportAllModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsExportCustomMode));
        OnPropertyChanged(nameof(CanExportNow));
    }
    partial void OnExportIncludeModsChanged(bool value) => OnPropertyChanged(nameof(CanExportNow));
    partial void OnExportIncludeConfigsChanged(bool value) => OnPropertyChanged(nameof(CanExportNow));
    partial void OnExportIncludeOptionsChanged(bool value) => OnPropertyChanged(nameof(CanExportNow));
    partial void OnExportIncludeResourcePacksChanged(bool value) => OnPropertyChanged(nameof(CanExportNow));
    partial void OnExportIncludeShaderPacksChanged(bool value) => OnPropertyChanged(nameof(CanExportNow));
    partial void OnExportIncludeWorldsChanged(bool value) => OnPropertyChanged(nameof(CanExportNow));
    partial void OnExportIncludeServersChanged(bool value) => OnPropertyChanged(nameof(CanExportNow));
    partial void OnExportIncludeScreenshotsChanged(bool value) => OnPropertyChanged(nameof(CanExportNow));

    [RelayCommand]
    private void SelectExportMode(string mode)
    {
        if (string.Equals(mode, "all", StringComparison.OrdinalIgnoreCase))
        {
            ExportAllMode = true;
            ExportIncludeMods = true;
            ExportIncludeConfigs = true;
            ExportIncludeOptions = true;
            ExportIncludeResourcePacks = true;
            ExportIncludeShaderPacks = true;
            ExportIncludeWorlds = true;
            ExportIncludeServers = true;
            ExportIncludeScreenshots = true;
        }
        else
        {
            ExportAllMode = false;
        }
    }

    public bool IsSettingsTabGeneral => SettingsTabIndex == 0;
    public bool IsSettingsTabJava => SettingsTabIndex == 1;
    public bool IsSettingsTabExport => SettingsTabIndex == 2;

    partial void OnSettingsTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsSettingsTabGeneral));
        OnPropertyChanged(nameof(IsSettingsTabJava));
        OnPropertyChanged(nameof(IsSettingsTabExport));
    }

    [RelayCommand]
    private void SelectSettingsTab(string tabStr)
    {
        if (int.TryParse(tabStr, out var idx))
            SettingsTabIndex = Math.Clamp(idx, 0, 2);
    }

    public int MaxAllocatableRamMb => SystemMemoryHelper.MaxAllocatableRamMb;

    // Header
    [ObservableProperty] private string _instanceName = string.Empty;
    [ObservableProperty] private string _headerMeta = string.Empty;
    [ObservableProperty] private IImage _iconImage;
    [ObservableProperty] private IImage _loaderEmblem;
    [ObservableProperty] private int _modsCount;

    // Mods search, filter, selection & feedback
    [ObservableProperty] private string _modSearchQuery = string.Empty;
    [ObservableProperty] private int _modFilterMode; // 0=All, 1=Enabled, 2=Disabled
    [ObservableProperty] private int _selectedModsCount;
    [ObservableProperty] private bool _areAllVisibleModsSelected;
    [ObservableProperty] private string? _modsStatusMessage;
    [ObservableProperty] private bool _modsStatusIsError;
    [ObservableProperty] private bool _isCheckingModUpdates;
    [ObservableProperty] private bool _isUpdatingMods;
    [ObservableProperty] private int _availableUpdatesCount;
    [ObservableProperty] private string _latestLogText = string.Empty;

    partial void OnModsStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !ModsStatusIsError && !IsCheckingModUpdates && !IsUpdatingMods)
            ScheduleAutoClear("mods-status", () => ModsStatusMessage = null, 4200);
        else
            CancelAutoClear("mods-status");
    }

    partial void OnExportStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !IsExporting)
            ScheduleAutoClear("export-status", () => ExportStatusMessage = null, 4500);
        else
            CancelAutoClear("export-status");
    }

    partial void OnWorldsStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("worlds-status", () => WorldsStatusMessage = null, 4200);
        else
            CancelAutoClear("worlds-status");
    }

    public bool HasModUpdates => AvailableUpdatesCount > 0;
    public string UpdateAllButtonLabel => L($"Обновить все ({AvailableUpdatesCount})", $"Update all ({AvailableUpdatesCount})");

    partial void OnAvailableUpdatesCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasModUpdates));
        OnPropertyChanged(nameof(UpdateAllButtonLabel));
    }

    // Safe Mod / Content Deletion Modal
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveModDeleteModal))] private bool _isModDeleteModalOpen;
    public InstanceDetailViewModel? ActiveModDeleteModal => IsModDeleteModalOpen ? this : null;
    [ObservableProperty] private bool _moveDeletedModsToRecycleBin;
    [ObservableProperty] private string? _modDeleteError;
    [ObservableProperty] private bool _isDeletingGeneralContent;

    // Delete Instance Confirmation Modal (from Instance Settings)
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveDeleteInstanceConfirmModal))] private bool _isDeleteInstanceConfirmOpen;
    public InstanceDetailViewModel? ActiveDeleteInstanceConfirmModal => IsDeleteInstanceConfirmOpen ? this : null;
    [ObservableProperty] private bool _deleteInstanceMoveFolderToRecycleBin;
    [ObservableProperty] private string? _deleteInstanceError;

    public bool HasMods => ModsCount > 0;
    public bool HasSelectedMods => SelectedModsCount > 0;
    public bool HasReverseDependencyWarnings => ReverseDependencyWarnings.Count > 0;
    public string ModsSelectionSummary => SelectedModsCount > 0
        ? L($"Выбрано: {SelectedModsCount} из {FilteredMods.Count}", $"Selected: {SelectedModsCount} of {FilteredMods.Count}")
        : L($"Установлено модов: {ModsCount}", $"Installed mods: {ModsCount}");

    // Per-instance Settings
    [ObservableProperty] private string _editName = string.Empty;
    [ObservableProperty] private InstanceGroup? _editGroup;
    [ObservableProperty] private string _editMinecraftVersion = "1.21.4";
    [ObservableProperty] private ModLoaderType _editLoaderType = ModLoaderType.Vanilla;
    [ObservableProperty] private string _editLoaderVersion = string.Empty;
    [ObservableProperty] private ModLoaderVersionInfo? _selectedEditLoaderVersionItem;
    [ObservableProperty] private bool _isLoadingEditLoaderVersions;
    [ObservableProperty] private bool _hasNoEditLoaderVersions;
    [ObservableProperty] private bool _editIsPinned;
    [ObservableProperty] private bool _editSyncEnabled;
    [ObservableProperty] private bool _overrideRam;
    [ObservableProperty] private int _overrideRamMb = 4096;
    [ObservableProperty] private bool _overrideJava;
    [ObservableProperty] private string _overrideJavaPath = string.Empty;
    [ObservableProperty] private string _overrideJvmArgs = string.Empty;
    [ObservableProperty] private string _overrideWidthText = string.Empty;
    [ObservableProperty] private string _overrideHeightText = string.Empty;
    [ObservableProperty] private string _preLaunchCommand = string.Empty;
    [ObservableProperty] private string _postExitCommand = string.Empty;
    [ObservableProperty] private string? _settingsStatusMessage;
    [ObservableProperty] private bool _settingsStatusIsError;

    partial void OnSettingsStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !SettingsStatusIsError)
            ScheduleAutoClear("inst-settings-status", () => SettingsStatusMessage = null, 3800);
        else
            CancelAutoClear("inst-settings-status");
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(UpdateAllButtonLabel));
        OnPropertyChanged(nameof(ModsSelectionSummary));
        OnPropertyChanged(nameof(OverrideRamDisplay));
        OnPropertyChanged(nameof(BisectStepHeader));
        OnPropertyChanged(nameof(BisectStepBody));
        foreach (var snap in Snapshots)
            snap.RefreshLocalization();
        if (_model is not null)
            RebuildDatapackTargets(_pathService.GetInstanceGameDirectory(_model.EffectiveFolderKey));
    }

    public bool CanSaveInstanceSettings =>
        EditLoaderType == ModLoaderType.Vanilla ||
        (!IsLoadingEditLoaderVersions && !HasNoEditLoaderVersions && AvailableEditLoaderVersions.Count > 0);

    partial void OnIsLoadingEditLoaderVersionsChanged(bool value) => OnPropertyChanged(nameof(CanSaveInstanceSettings));
    partial void OnHasNoEditLoaderVersionsChanged(bool value) => OnPropertyChanged(nameof(CanSaveInstanceSettings));

    public bool IsModFilterAll => ModFilterMode == 0;
    public bool IsModFilterEnabled => ModFilterMode == 1;
    public bool IsModFilterDisabled => ModFilterMode == 2;
    public bool IsNotVanilla => EditLoaderType != ModLoaderType.Vanilla;
    public string OverrideRamDisplay => L(
        $"{OverrideRamMb} МБ ({OverrideRamMb / 1024.0:0.#} ГБ)",
        $"{OverrideRamMb} MB ({OverrideRamMb / 1024.0:0.#} GB)");

    partial void OnActiveTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsTabMods));
        OnPropertyChanged(nameof(IsTabResourcePacks));
        OnPropertyChanged(nameof(IsTabShaders));
        OnPropertyChanged(nameof(IsTabWorlds));
        OnPropertyChanged(nameof(IsTabLogs));
        OnPropertyChanged(nameof(IsTabDataPacks));
        OnPropertyChanged(nameof(IsTabSnapshots));
    }

    partial void OnModsCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasMods));
        OnPropertyChanged(nameof(ModsSelectionSummary));
    }

    partial void OnSelectedModsCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasSelectedMods));
        OnPropertyChanged(nameof(ModsSelectionSummary));
    }

    partial void OnAreAllVisibleModsSelectedChanged(bool value)
    {
        if (_suppressSelectionCallbacks)
            return;

        _suppressSelectionCallbacks = true;
        try
        {
            foreach (var mod in FilteredMods)
                mod.IsSelected = value;
        }
        finally
        {
            _suppressSelectionCallbacks = false;
        }

        RecalculateModSelection();
    }

    partial void OnModSearchQueryChanged(string value) => ApplyModFilter();
    partial void OnModFilterModeChanged(int value)
    {
        OnPropertyChanged(nameof(IsModFilterAll));
        OnPropertyChanged(nameof(IsModFilterEnabled));
        OnPropertyChanged(nameof(IsModFilterDisabled));
        ApplyModFilter();
    }

    partial void OnEditMinecraftVersionChanged(string value)
    {
        if (!_suppressLoaderReload)
            _ = LoadEditLoaderVersionsAsync();
    }

    partial void OnEditLoaderTypeChanged(ModLoaderType value)
    {
        OnPropertyChanged(nameof(IsNotVanilla));
        OnPropertyChanged(nameof(CanSaveInstanceSettings));
        if (!_suppressLoaderReload)
            _ = LoadEditLoaderVersionsAsync();
    }

    partial void OnSelectedEditLoaderVersionItemChanged(ModLoaderVersionInfo? value)
    {
        if (value is not null)
            EditLoaderVersion = value.Version;
    }

    partial void OnOverrideRamMbChanged(int value) => OnPropertyChanged(nameof(OverrideRamDisplay));

    public async Task LoadInstanceAsync(Instance instance, IReadOnlyList<InstanceGroup> groups, int initialTab = 0)
    {
        _model = instance;
        var openSettingsPopup = initialTab == 5;
        ActiveTabIndex = openSettingsPopup ? 0 : (initialTab is 6 or 7 ? initialTab : Math.Clamp(initialTab, 0, 4));
        SettingsStatusMessage = null;
        ModsStatusMessage = null;
        SnapshotsStatusMessage = null;
        _availableModUpdates = [];
        AvailableUpdatesCount = 0;
        IsUpgradeModalOpen = false;
        IsExportModalOpen = false;
        IsModVersionModalOpen = false;
        IsBisectConfirmOpen = false;
        IsModDeleteModalOpen = false;
        IsDeleteInstanceConfirmOpen = false;
        DeleteInstanceError = null;
        IsInstanceSettingsModalOpen = openSettingsPopup;

        AvailableGroups.Clear();
        foreach (var g in groups)
            AvailableGroups.Add(g);

        SyncFromModel();
        await RefreshFilesAsync();

        if (openSettingsPopup)
        {
            if (!_mojangVersionsLoaded)
                _ = LoadMojangVersionsAsync();
            _ = LoadEditLoaderVersionsAsync();
        }
    }

    public void SyncFromModel()
    {
        if (_model is null) return;
        OnPropertyChanged(nameof(CanCheckFabricCompatibility));

        InstanceName = _model.Name;
        var loaderText = _model.LoaderType == ModLoaderType.Vanilla
            ? "Vanilla"
            : string.IsNullOrWhiteSpace(_model.LoaderVersion)
                ? _model.LoaderType.ToString()
                : $"{_model.LoaderType} {_model.LoaderVersion}";

        var parts = new List<string> { _model.MinecraftVersion, loaderText };
        var assignedGroup = AvailableGroups.FirstOrDefault(g => g.Id == _model.GroupId);
        if (assignedGroup is not null && !string.IsNullOrWhiteSpace(assignedGroup.Name))
            parts.Add(assignedGroup.Name);

        if (_model.TotalPlaySeconds >= 60)
        {
            var ts = TimeSpan.FromSeconds(_model.TotalPlaySeconds);
            var playText = (int)ts.TotalHours > 0 ? $"{(int)ts.TotalHours} ч {ts.Minutes:D2} м" : $"{ts.Minutes} мин";
            parts.Add(playText);
        }

        HeaderMeta = string.Join("  ·  ", parts);
        IconImage = IsometricVoxelIconEngine.ResolveIcon(_model.IconPath, _model.LoaderType);
        LoaderEmblem = IsometricVoxelIconEngine.GetLoaderEmblem(_model.LoaderType);

        _suppressLoaderReload = true;
        try
        {
            if (!AvailableMinecraftVersions.Contains(_model.MinecraftVersion))
                AvailableMinecraftVersions.Insert(0, _model.MinecraftVersion);

            EditName = _model.Name;
            EditGroup = AvailableGroups.FirstOrDefault(g => g.Id == _model.GroupId);
            EditMinecraftVersion = _model.MinecraftVersion;
            EditLoaderType = _model.LoaderType;
            EditLoaderVersion = _model.LoaderVersion ?? string.Empty;
            EditIsPinned = _model.IsPinned;
            EditSyncEnabled = _model.SyncSettingsEnabled;
        }
        finally
        {
            _suppressLoaderReload = false;
        }

        OverrideRam = _model.Overrides.AllocatedRamMb.HasValue;
        OverrideRamMb = SystemMemoryHelper.ClampRamMb(_model.Overrides.AllocatedRamMb ?? _settingsStore.Current.DefaultRamMb);
        OverrideJava = !string.IsNullOrWhiteSpace(_model.Overrides.JavaExecutablePath);
        OverrideJavaPath = _model.Overrides.JavaExecutablePath ?? string.Empty;
        OverrideJvmArgs = _model.Overrides.AdditionalJvmArgs ?? string.Empty;
        OverrideWidthText = _model.Overrides.WindowWidth?.ToString() ?? string.Empty;
        OverrideHeightText = _model.Overrides.WindowHeight?.ToString() ?? string.Empty;
        PreLaunchCommand = _model.Overrides.PreLaunchCommand ?? string.Empty;
        PostExitCommand = _model.Overrides.PostExitCommand ?? string.Empty;
    }

    private async Task LoadMojangVersionsAsync()
    {
        try
        {
            var manifest = await _versionCatalog.GetManifestAsync();
            var releases = manifest.Versions
                .Where(v => v.Type == "release")
                .Select(v => v.Id)
                .ToList();

            if (releases.Count == 0) return;

            var current = EditMinecraftVersion;
            _suppressLoaderReload = true;
            try
            {
                AvailableMinecraftVersions.Clear();
                if (!string.IsNullOrWhiteSpace(current) && !releases.Contains(current))
                    AvailableMinecraftVersions.Add(current);

                foreach (var ver in releases)
                    AvailableMinecraftVersions.Add(ver);

                EditMinecraftVersion = current;
                _mojangVersionsLoaded = true;
            }
            finally
            {
                _suppressLoaderReload = false;
            }
        }
        catch
        {
            // Keep fallback versions offline
        }
    }

    private async Task LoadEditLoaderVersionsAsync()
    {
        _editLoaderVersionsCts?.Cancel();
        _editLoaderVersionsCts?.Dispose();
        _editLoaderVersionsCts = null;

        AvailableEditLoaderVersions.Clear();
        SelectedEditLoaderVersionItem = null;
        HasNoEditLoaderVersions = false;

        if (EditLoaderType == ModLoaderType.Vanilla || string.IsNullOrWhiteSpace(EditMinecraftVersion))
        {
            IsLoadingEditLoaderVersions = false;
            OnPropertyChanged(nameof(CanSaveInstanceSettings));
            return;
        }

        if (!ModLoaderCompatibility.IsPlausiblySupported(EditLoaderType, EditMinecraftVersion))
        {
            IsLoadingEditLoaderVersions = false;
            HasNoEditLoaderVersions = true;
            OnPropertyChanged(nameof(CanSaveInstanceSettings));
            return;
        }

        var cts = new CancellationTokenSource();
        _editLoaderVersionsCts = cts;
        IsLoadingEditLoaderVersions = true;

        var loader = EditLoaderType;
        var mcVer = EditMinecraftVersion;

        try
        {
            var versions = await _modLoaderService.GetAvailableVersionsAsync(
                loader,
                mcVer,
                includeUnstable: true,
                cts.Token);

            if (cts.IsCancellationRequested || loader != EditLoaderType || mcVer != EditMinecraftVersion)
                return;

            AvailableEditLoaderVersions.Clear();
            foreach (var v in versions.Take(80))
                AvailableEditLoaderVersions.Add(v);

            HasNoEditLoaderVersions = AvailableEditLoaderVersions.Count == 0;

            var match = AvailableEditLoaderVersions.FirstOrDefault(v =>
                string.Equals(v.Version, EditLoaderVersion, StringComparison.OrdinalIgnoreCase));
            SelectedEditLoaderVersionItem = match ?? AvailableEditLoaderVersions.FirstOrDefault();
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded load
        }
        catch
        {
            HasNoEditLoaderVersions = !ModLoaderCompatibility.IsPlausiblySupported(loader, mcVer);
        }
        finally
        {
            if (_editLoaderVersionsCts == cts)
                IsLoadingEditLoaderVersions = false;
            OnPropertyChanged(nameof(CanSaveInstanceSettings));
        }
    }

    [RelayCommand]
    private void GoBack() => _onGoBack();

    [RelayCommand]
    private void SelectTab(string tabStr)
    {
        if (int.TryParse(tabStr, out var idx))
            ActiveTabIndex = idx is 6 or 7 ? idx : Math.Clamp(idx, 0, 4);
    }

    [RelayCommand]
    private void OpenInstanceSettingsModal()
    {
        SettingsStatusMessage = null;
        SyncFromModel();
        IsInstanceSettingsModalOpen = true;
        if (!_mojangVersionsLoaded)
            _ = LoadMojangVersionsAsync();
        SettingsTabIndex = 0;
        ExportStatusMessage = null;
        _ = LoadEditLoaderVersionsAsync();
    }

    [RelayCommand]
    private void CloseInstanceSettingsModal() => IsInstanceSettingsModalOpen = false;

    [RelayCommand]
    private void SetModFilter(string modeStr)
    {
        if (int.TryParse(modeStr, out var m))
            ModFilterMode = Math.Clamp(m, 0, 2);
    }

    // Live launch & running state for the currently opened instance
    [ObservableProperty] private bool _isLaunchingThisInstance;
    [ObservableProperty] private bool _isRunningThisInstance;
    [ObservableProperty] private bool _isAnotherInstanceLaunching;
    [ObservableProperty] private string _launchStatusText = string.Empty;
    [ObservableProperty] private double _launchProgressPercent;
    [ObservableProperty] private bool _isLaunchProgressIndeterminate;

    public bool IsIdleThisInstance => !IsLaunchingThisInstance && !IsRunningThisInstance;
    public bool CanPlayThisInstance => IsIdleThisInstance && !IsAnotherInstanceLaunching;

    partial void OnIsLaunchingThisInstanceChanged(bool value)
    {
        OnPropertyChanged(nameof(IsIdleThisInstance));
        OnPropertyChanged(nameof(CanPlayThisInstance));
    }

    partial void OnIsRunningThisInstanceChanged(bool value)
    {
        OnPropertyChanged(nameof(IsIdleThisInstance));
        OnPropertyChanged(nameof(CanPlayThisInstance));
    }

    partial void OnIsAnotherInstanceLaunchingChanged(bool value) =>
        OnPropertyChanged(nameof(CanPlayThisInstance));

    public void UpdateLaunchState(
        string? launchingInstanceId,
        IReadOnlyCollection<string> runningInstanceIds,
        string? statusText,
        double progressPercent,
        bool isIndeterminate)
    {
        var currentId = _model?.Id;
        var launchingThis = !string.IsNullOrWhiteSpace(currentId) &&
                            string.Equals(launchingInstanceId, currentId, StringComparison.OrdinalIgnoreCase);
        var runningThis = !string.IsNullOrWhiteSpace(currentId) &&
                          runningInstanceIds.Any(id => string.Equals(id, currentId, StringComparison.OrdinalIgnoreCase));
        var launchingOther = !string.IsNullOrWhiteSpace(launchingInstanceId) && !launchingThis;

        IsLaunchingThisInstance = launchingThis;
        IsRunningThisInstance = runningThis && !launchingThis;
        IsAnotherInstanceLaunching = launchingOther;
        if (launchingThis)
        {
            LaunchStatusText = statusText ?? string.Empty;
            LaunchProgressPercent = progressPercent;
            IsLaunchProgressIndeterminate = isIndeterminate;
        }
        else
        {
            LaunchStatusText = string.Empty;
            LaunchProgressPercent = 0;
            IsLaunchProgressIndeterminate = false;
        }
    }

    [RelayCommand]
    private void Play()
    {
        if (_model is not null && CanPlayThisInstance)
            _onPlayInstance(_model);
    }

    [RelayCommand]
    private void CancelOrStop()
    {
        if (_model is not null)
            _onCancelOrStopInstance(_model.Id);
    }

    [RelayCommand]
    private void AddContent(string? contentTypeName)
    {
        if (_model is null)
            return;

        ModContentType contentType;
        if (!string.IsNullOrWhiteSpace(contentTypeName) &&
            Enum.TryParse<ModContentType>(contentTypeName, true, out var parsed))
        {
            contentType = parsed;
        }
        else
        {
            contentType = ActiveTabIndex switch
            {
                1 => ModContentType.ResourcePack,
                2 => ModContentType.ShaderPack,
                6 => ModContentType.DataPack,
                _ => ModContentType.Mod
            };
        }

        _onOpenCatalogForInstance(_model, contentType);
    }

    [RelayCommand]
    private void AnalyzeInstanceCrash()
    {
        if (_model is not null)
            _onAnalyzeCrash(_model.Id);
    }

    [RelayCommand]
    private void OpenInstanceFolder()
    {
        if (_model is null) return;
        _dialogService.OpenFolderInExplorer(_pathService.GetInstanceGameDirectory(_model.EffectiveFolderKey));
    }

    [RelayCommand]
    private void OpenSubFolder(string subFolder)
    {
        if (_model is null) return;
        var path = Path.Combine(_pathService.GetInstanceGameDirectory(_model.EffectiveFolderKey), subFolder);
        _dialogService.OpenFolderInExplorer(path);
    }

    [RelayCommand]
    private void OpenIconEditor()
    {
        if (_model is null) return;
        _iconEditor.Open(
            $"Иконка для «{_model.Name}»",
            _model.IconPath,
            _model.LoaderType,
            async newIconKey =>
            {
                _model.IconPath = newIconKey;
                await _instanceRepository.UpsertInstanceAsync(_model);
                IconImage = IsometricVoxelIconEngine.ResolveIcon(_model.IconPath, _model.LoaderType);
                await _onLibraryChanged();
            },
            _model.Id);
    }

    [RelayCommand]
    private async Task CloneInstanceAsync()
    {
        if (_model is null) return;
        SettingsStatusIsError = false;
        SettingsStatusMessage = "Клонирование сборки и файлов...";

        var sourceModel = _model;
        var cloneName = $"{sourceModel.Name} (копия)";
        var clone = new Instance
        {
            Name = cloneName,
            FolderName = _pathService.ResolveUniqueInstanceFolderName(cloneName),
            GroupId = sourceModel.GroupId,
            MinecraftVersion = sourceModel.MinecraftVersion,
            LoaderType = sourceModel.LoaderType,
            LoaderVersion = sourceModel.LoaderVersion,
            IconPath = sourceModel.IconPath,
            SyncSettingsEnabled = sourceModel.SyncSettingsEnabled,
            Overrides = new InstanceSettingsOverride
            {
                AllocatedRamMb = sourceModel.Overrides.AllocatedRamMb,
                JavaExecutablePath = sourceModel.Overrides.JavaExecutablePath,
                AdditionalJvmArgs = sourceModel.Overrides.AdditionalJvmArgs,
                WindowWidth = sourceModel.Overrides.WindowWidth,
                WindowHeight = sourceModel.Overrides.WindowHeight,
                PreLaunchCommand = sourceModel.Overrides.PreLaunchCommand,
                PostExitCommand = sourceModel.Overrides.PostExitCommand
            },
            CreatedAt = DateTimeOffset.UtcNow
        };

        var srcDir = _pathService.GetInstanceGameDirectory(sourceModel.EffectiveFolderKey);
        var dstDir = _pathService.GetInstanceGameDirectory(clone.EffectiveFolderKey);

        try
        {
            await Task.Run(() => CopyInstanceDirectoryForClone(srcDir, dstDir));
            await _instanceRepository.UpsertInstanceAsync(clone);

            var existingMods = await _modRepository.GetByInstanceAsync(sourceModel.Id);
            foreach (var m in existingMods)
            {
                await _modRepository.UpsertAsync(new ModItem
                {
                    InstanceId = clone.Id,
                    Platform = m.Platform,
                    ContentType = m.ContentType,
                    ProjectId = m.ProjectId,
                    VersionId = m.VersionId,
                    VersionNumber = m.VersionNumber,
                    DisplayName = m.DisplayName,
                    FileName = m.FileName,
                    Sha1 = m.Sha1,
                    Sha512 = m.Sha512,
                    Murmur2 = m.Murmur2,
                    IsEnabled = m.IsEnabled,
                    IconUrl = m.IconUrl,
                    Dependencies = m.Dependencies.Select(d => new ModDependencyRef
                    {
                        ProjectId = d.ProjectId,
                        VersionId = d.VersionId,
                        DependencyType = d.DependencyType
                    }).ToList(),
                    InstalledAt = DateTimeOffset.UtcNow
                });
            }

            await _manifestService.SaveAsync(clone);
            await _onLibraryChanged();
            SettingsStatusIsError = false;
            SettingsStatusMessage = $"Создана полная копия «{clone.Name}».";
        }
        catch (Exception ex)
        {
            SettingsStatusIsError = true;
            SettingsStatusMessage = $"Ошибка клонирования: {ex.Message}";
        }
    }

    private static void CopyInstanceDirectoryForClone(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        string[] subDirs = ["mods", "config", "resourcepacks", "shaderpacks"];
        foreach (var sub in subDirs)
        {
            var s = Path.Combine(srcDir, sub);
            var d = Path.Combine(dstDir, sub);
            Directory.CreateDirectory(d);
            if (Directory.Exists(s))
                CopyDirectoryRecursive(s, d);
        }

        Directory.CreateDirectory(Path.Combine(dstDir, "saves"));
        Directory.CreateDirectory(Path.Combine(dstDir, "logs"));

        string[] rootFiles = ["options.txt", "optionsof.txt", "servers.dat"];
        foreach (var file in rootFiles)
        {
            var s = Path.Combine(srcDir, file);
            if (File.Exists(s))
                File.Copy(s, Path.Combine(dstDir, file), overwrite: true);
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(targetDir, name), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectoryRecursive(dir, Path.Combine(targetDir, Path.GetFileName(dir)));
        }
    }

    [RelayCommand]
    private void DeleteInstance()
    {
        if (_model is null) return;
        DeleteInstanceMoveFolderToRecycleBin = false;
        DeleteInstanceError = null;
        IsDeleteInstanceConfirmOpen = true;
    }

    [RelayCommand]
    private void CancelDeleteInstance()
    {
        IsDeleteInstanceConfirmOpen = false;
        DeleteInstanceError = null;
    }

    [RelayCommand]
    private async Task ConfirmDeleteInstanceAsync()
    {
        if (_model is null) return;
        DeleteInstanceError = null;

        try
        {
            var instanceDir = _pathService.GetInstanceDirectory(_model.EffectiveFolderKey);
            if (Directory.Exists(instanceDir))
                await _modManagementService.DeletePathAsync(instanceDir, moveToRecycleBin: DeleteInstanceMoveFolderToRecycleBin);

            await _instanceRepository.DeleteInstanceAsync(_model.Id);
            IsDeleteInstanceConfirmOpen = false;
            IsInstanceSettingsModalOpen = false;
            await _onLibraryChanged();
            _onGoBack();
        }
        catch (Exception ex)
        {
            DeleteInstanceError = ex.Message;
        }
    }

    [RelayCommand]
    private async Task RefreshFilesAsync()
    {
        if (_model is null) return;
        var gameDir = _pathService.GetInstanceGameDirectory(_model.EffectiveFolderKey);

        var scannedMods = await _modManagementService.ScanInstanceModsAsync(_model);
        var updateLookup = _availableModUpdates.ToDictionary(u => u.InstalledFileName, StringComparer.OrdinalIgnoreCase);

        var oldMods = _allMods;
        _allMods = scannedMods
            .Select(entry =>
            {
                var row = new InstalledModRowViewModel(entry, RecalculateModSelection);
                if (updateLookup.TryGetValue(entry.FileName, out var upd))
                    row.AvailableUpdate = upd;
                return row;
            })
            .ToList();

        ModsCount = _allMods.Count;
        ApplyModFilter();
        DisposeModRowIcons(oldMods);

        var dbAll = await _modRepository.GetByInstanceAsync(_model.Id);
        var dbIconByFile = dbAll
            .Where(m => !string.IsNullOrWhiteSpace(m.IconUrl))
            .GroupBy(m => m.FileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().IconUrl, StringComparer.OrdinalIgnoreCase);
        _lastDbIconByFile = dbIconByFile;

        var dbByBase = new Dictionary<string, ModItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in dbAll)
        {
            var baseName = item.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                ? item.FileName[..^9]
                : item.FileName;
            if (!dbByBase.ContainsKey(baseName) || item.Platform != ModPlatform.Local)
                dbByBase[baseName] = item;
        }
        _lastDbItemsByBaseFile = dbByBase;

        var rps = ScanFilesAndFolders(Path.Combine(gameDir, "resourcepacks"), [".zip"]);
        foreach (var rp in rps)
        {
            rp.ContentType = ModContentType.ResourcePack;
            var baseName = rp.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? rp.FileName[..^9] : rp.FileName;
            if (dbByBase.TryGetValue(baseName, out var dbItem)) rp.ApplyCatalogMetadata(dbItem);
            if (dbIconByFile.TryGetValue(rp.FileName, out var url)) rp.IconUrl = url;
        }
        var oldRps = ResourcePacks.ToList();
        LoadCollection(ResourcePacks, rps);
        DisposeContentIcons(oldRps);

        var shaders = ScanFilesAndFolders(Path.Combine(gameDir, "shaderpacks"), [".zip"]);
        foreach (var sh in shaders)
        {
            sh.ContentType = ModContentType.ShaderPack;
            var baseName = sh.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? sh.FileName[..^9] : sh.FileName;
            if (dbByBase.TryGetValue(baseName, out var dbItem)) sh.ApplyCatalogMetadata(dbItem);
            if (dbIconByFile.TryGetValue(sh.FileName, out var url)) sh.IconUrl = url;
        }
        var oldShaders = ShaderPacks.ToList();
        LoadCollection(ShaderPacks, shaders);
        DisposeContentIcons(oldShaders);

        LoadCollection(Worlds, ScanDirectories(Path.Combine(gameDir, "saves")));
        RebuildDatapackTargets(gameDir);
        await RefreshWorldBackupsAsync();
        await RefreshSnapshotsAsync();
        await RefreshBisectStateAsync();
        OnPropertyChanged(nameof(CanStartModBisect));

        _ = LoadContentIconsAsync(_allMods.ToList(), rps, shaders);

        // If any installed mods/packs/shaders still lack an icon URL from Modrinth/CurseForge, enrich silently in background
        var needsEnrich = _allMods.Any(m => string.IsNullOrWhiteSpace(m.Entry.IconUrl))
                          || rps.Any(r => string.IsNullOrWhiteSpace(r.IconUrl))
                          || shaders.Any(s => string.IsNullOrWhiteSpace(s.IconUrl));
        if (needsEnrich && !IsCheckingModUpdates)
            _ = CheckUpdatesInternalAsync(silent: true);

        var logPath = Path.Combine(gameDir, "logs", "latest.log");
        if (File.Exists(logPath))
        {
            try
            {
                LatestLogText = await Task.Run(() => ReadTailLines(logPath, maxBytes: 96 * 1024, maxLines: 250));
            }
            catch (Exception ex)
            {
                LatestLogText = $"Не удалось прочитать latest.log: {ex.Message}";
            }
        }
        else
        {
            LatestLogText = "Файл logs/latest.log пока отсутствует (сборка ещё не запускалась).";
        }
    }

    private void RebuildDatapackTargets(string gameDir)
    {
        var previousSubDir = SelectedDatapackTarget?.RelativeSubDir;
        DatapackTargets.Clear();

        var savesDir = Path.Combine(gameDir, "saves");
        if (Directory.Exists(savesDir))
        {
            var worldDirs = Directory.EnumerateDirectories(savesDir)
                .Select(d => new DirectoryInfo(d))
                .OrderByDescending(d => d.LastWriteTimeUtc);

            foreach (var world in worldDirs)
            {
                DatapackTargets.Add(new DatapackTargetOption(
                    Path.Combine("saves", world.Name, "datapacks"),
                    L($"Мир: {world.Name}", $"World: {world.Name}"),
                    IsWorld: true));
            }
        }

        DatapackTargets.Add(new DatapackTargetOption(
            "datapacks",
            L("Общая папка сборки (datapacks/)", "Instance folder (datapacks/)"),
            IsWorld: false));

        SelectedDatapackTarget = !string.IsNullOrWhiteSpace(previousSubDir)
            ? DatapackTargets.FirstOrDefault(t => string.Equals(t.RelativeSubDir, previousSubDir, StringComparison.OrdinalIgnoreCase)) ?? DatapackTargets.FirstOrDefault()
            : DatapackTargets.FirstOrDefault();

        ReloadSelectedTargetDataPacks();
    }

    private void ReloadSelectedTargetDataPacks()
    {
        if (_model is null || SelectedDatapackTarget is null)
        {
            var prev = DataPacks.ToList();
            DataPacks.Clear();
            DisposeContentIcons(prev);
            return;
        }

        var gameDir = _pathService.GetInstanceGameDirectory(_model.EffectiveFolderKey);
        var dir = Path.Combine(gameDir, SelectedDatapackTarget.RelativeSubDir);
        var packs = ScanFilesAndFolders(dir, [".zip", ".zip.disabled"]);
        foreach (var dp in packs)
        {
            dp.ContentType = ModContentType.DataPack;
            var lookupName = dp.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                ? dp.FileName[..^9]
                : dp.FileName;
            if (_lastDbItemsByBaseFile.TryGetValue(lookupName, out var dbItem))
                dp.ApplyCatalogMetadata(dbItem);
            if (_lastDbIconByFile.TryGetValue(lookupName, out var url) || _lastDbIconByFile.TryGetValue(dp.FileName, out url))
                dp.IconUrl = url;
        }

        var oldPacks = DataPacks.ToList();
        LoadCollection(DataPacks, packs);
        DisposeContentIcons(oldPacks);
        _ = LoadDataPackIconsAsync(packs);
    }

    private CancellationTokenSource? _datapackIconCts;

    private async Task LoadDataPackIconsAsync(List<LocalContentFileItem> packs)
    {
        _datapackIconCts?.Cancel();
        _datapackIconCts?.Dispose();
        var cts = new CancellationTokenSource();
        _datapackIconCts = cts;
        var token = cts.Token;

        using var gate = new SemaphoreSlim(4, 4);
        var tasks = packs.Select(item => LoadSingleContentItemIconAsync(item, gate, token)).ToList();
        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            // Ignore cancellation
        }
    }

    [RelayCommand]
    private void OpenWorldDataPacks(LocalContentFileItem world)
    {
        if (_model is null)
            return;

        var targetSubDir = Path.Combine("saves", world.FileName, "datapacks");
        var match = DatapackTargets.FirstOrDefault(t => string.Equals(t.RelativeSubDir, targetSubDir, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            SelectedDatapackTarget = match;
        ActiveTabIndex = 6;
    }

    [RelayCommand]
    private void OpenSelectedDataPacksFolder()
    {
        if (_model is null || SelectedDatapackTarget is null)
            return;

        var dir = Path.Combine(_pathService.GetInstanceGameDirectory(_model.EffectiveFolderKey), SelectedDatapackTarget.RelativeSubDir);
        Directory.CreateDirectory(dir);
        _dialogService.OpenFolderInExplorer(dir);
    }

    [RelayCommand]
    private async Task ImportDataPackFilesAsync()
    {
        if (_model is null || SelectedDatapackTarget is null)
            return;

        var files = await _dialogService.PickZipFilesAsync(L("Выберите архивы датапаков (.zip)", "Select datapack archives (.zip)"));
        if (files.Count == 0)
            return;

        var targetDir = Path.Combine(_pathService.GetInstanceGameDirectory(_model.EffectiveFolderKey), SelectedDatapackTarget.RelativeSubDir);
        Directory.CreateDirectory(targetDir);

        var imported = 0;
        foreach (var src in files)
        {
            if (!File.Exists(src)) continue;
            var name = Path.GetFileName(src);
            File.Copy(src, Path.Combine(targetDir, name), overwrite: true);
            imported++;
        }

        ReloadSelectedTargetDataPacks();
        DatapacksStatusMessage = L($"Импортировано датапаков: {imported}.", $"Imported datapacks: {imported}.");
    }

    [RelayCommand]
    private void ToggleDataPackEnabled(LocalContentFileItem item)
    {
        if (!File.Exists(item.FullPath))
            return;

        var dir = Path.GetDirectoryName(item.FullPath);
        if (string.IsNullOrWhiteSpace(dir))
            return;

        var isCurrentlyDisabled = item.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
        var targetName = isCurrentlyDisabled
            ? item.FileName[..^9]
            : item.FileName + ".disabled";
        var targetPath = Path.Combine(dir, targetName);

        try
        {
            File.Move(item.FullPath, targetPath, overwrite: true);
            item.FullPath = targetPath;
            item.FileName = targetName;
            item.IsEnabled = isCurrentlyDisabled;
        }
        catch (Exception ex)
        {
            DatapacksStatusMessage = L($"Не удалось переключить датапак: {ex.Message}", $"Failed to toggle datapack: {ex.Message}");
        }
    }

    private static string ReadTailLines(string path, int maxBytes, int maxLines)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, fs.Length - maxBytes);
        fs.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        if (start > 0)
            reader.ReadLine(); // discard partial first line

        var tail = new Queue<string>(maxLines + 1);
        while (reader.ReadLine() is { } line)
        {
            if (tail.Count >= maxLines)
                tail.Dequeue();
            tail.Enqueue(line);
        }

        return string.Join(Environment.NewLine, tail);
    }

    private async Task LoadContentIconsAsync(
        List<InstalledModRowViewModel> mods,
        List<LocalContentFileItem> rps,
        List<LocalContentFileItem> shaders)
    {
        _iconLoadCts?.Cancel();
        _iconLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _iconLoadCts = cts;
        var token = cts.Token;

        try
        {
            using var gate = new SemaphoreSlim(6, 6);
            var tasks = new List<Task>(mods.Count + rps.Count + shaders.Count);

            foreach (var mod in mods)
            {
                tasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(token);
                    try
                    {
                        if (token.IsCancellationRequested) return;

                        string? path = null;
                        if (!string.IsNullOrWhiteSpace(mod.Entry.IconUrl))
                        {
                            path = await _catalogService.GetCachedContentIconPathAsync(
                                mod.Entry.IconUrl,
                                mod.Entry.ProjectId ?? mod.FileName,
                                token);
                        }

                        // Fallback for manually installed / offline mods: extract embedded icon directly from the .jar
                        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                            path = LocalArchiveIconExtractor.TryExtractIconToCache(mod.Entry.FullPath, _pathService.CacheDirectory);

                        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || token.IsCancellationRequested)
                            return;

                        await using var fs = File.OpenRead(path);
                        var bmp = Bitmap.DecodeToWidth(fs, 64);
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (token.IsCancellationRequested)
                            {
                                try { bmp.Dispose(); } catch { /* ignore */ }
                                return;
                            }

                            var prev = mod.IconBitmap;
                            mod.IconBitmap = bmp;
                            if (prev is not null && !ReferenceEquals(prev, bmp))
                            {
                                try { prev.Dispose(); } catch { /* ignore */ }
                            }
                        });
                    }
                    catch { /* ignore */ }
                    finally
                    {
                        gate.Release();
                    }
                }, token));
            }

            foreach (var item in rps.Concat(shaders))
                tasks.Add(LoadSingleContentItemIconAsync(item, gate, token));

            await Task.WhenAll(tasks);
        }
        catch
        {
            // Ignore cancellation
        }
    }

    private Task LoadSingleContentItemIconAsync(LocalContentFileItem item, SemaphoreSlim gate, CancellationToken token) =>
        Task.Run(async () =>
        {
            await gate.WaitAsync(token);
            try
            {
                if (token.IsCancellationRequested) return;

                string? path = null;
                if (!string.IsNullOrWhiteSpace(item.IconUrl))
                    path = await _catalogService.GetCachedContentIconPathAsync(item.IconUrl, item.FileName, token);

                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    path = LocalArchiveIconExtractor.TryExtractIconToCache(item.FullPath, _pathService.CacheDirectory);

                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || token.IsCancellationRequested)
                    return;

                await using var fs = File.OpenRead(path);
                var bmp = Bitmap.DecodeToWidth(fs, 64);
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested)
                    {
                        try { bmp.Dispose(); } catch { /* ignore */ }
                        return;
                    }

                    var prev = item.IconBitmap;
                    item.IconBitmap = bmp;
                    if (prev is not null && !ReferenceEquals(prev, bmp))
                    {
                        try { prev.Dispose(); } catch { /* ignore */ }
                    }
                });
            }
            catch { /* ignore */ }
            finally
            {
                gate.Release();
            }
        }, token);

    public void TrimTransientMemory()
    {
        _iconLoadCts?.Cancel();
        _datapackIconCts?.Cancel();
        DisposeModRowIcons(_allMods);
        DisposeContentIcons(ResourcePacks);
        DisposeContentIcons(ShaderPacks);
        DisposeContentIcons(DataPacks);
        LatestLogText = string.Empty;
    }

    private static void DisposeModRowIcons(IEnumerable<InstalledModRowViewModel> rows)
    {
        foreach (var m in rows)
        {
            var bmp = m.IconBitmap;
            m.IconBitmap = null;
            if (bmp is not null)
            {
                try { bmp.Dispose(); } catch { /* ignore */ }
            }
        }
    }

    private static void DisposeContentIcons(IEnumerable<LocalContentFileItem> items)
    {
        foreach (var item in items)
        {
            var bmp = item.IconBitmap;
            item.IconBitmap = null;
            if (bmp is not null)
            {
                try { bmp.Dispose(); } catch { /* ignore */ }
            }
        }
    }

    [ObservableProperty] private bool _isCheckingCompatibility;

    public bool CanCheckFabricCompatibility => _model is not null && _model.LoaderType != ModLoaderType.Vanilla;

    [RelayCommand]
    private async Task CheckAndFixCompatibilityAsync()
    {
        if (_model is null || IsCheckingCompatibility || IsCheckingModUpdates || IsUpdatingMods)
            return;

        var targetInstance = _model;
        IsCheckingCompatibility = true;
        ModsStatusIsError = false;
        ModsStatusMessage = L(
            "Проверка совместимости метаданных всех установленных модов...",
            "Checking mod metadata compatibility across all installed mods...");

        try
        {
            var progress = new Progress<string>(msg => ModsStatusMessage = msg);
            var res = await _catalogService.VerifyAndFixModCompatibilityAsync(targetInstance, autoDisableUnresolvable: true, progress);
            if (_model?.Id != targetInstance.Id)
                return;

            await RefreshFilesAsync();
            SyncFromModel();
            if (res.FixedModsCount > 0 || res.DisabledModsCount > 0 || res.LoaderVersionAdjusted)
                await _onLibraryChanged();

            if (res.IssuesFound == 0)
            {
                ModsStatusIsError = false;
                ModsStatusMessage = L(
                    "Конфликтов совместимости не найдено — все моды готовы к запуску.",
                    "No compatibility conflicts found — all mods are ready to launch.");
            }
            else if (res.RemainingWarnings.Count == 0)
            {
                ModsStatusIsError = false;
                var details = res.Changes.Count > 0 ? $" ({string.Join(" ", res.Changes.Take(2))})" : string.Empty;
                ModsStatusMessage = L(
                    $"Совместимость восстановлена: выровнено версий — {res.FixedModsCount}, отключено — {res.DisabledModsCount}.{details}",
                    $"Compatibility restored: aligned {res.FixedModsCount}, disabled {res.DisabledModsCount}.{details}");
            }
            else
            {
                ModsStatusIsError = true;
                ModsStatusMessage = string.Join(" ", res.RemainingWarnings.Take(2));
            }
        }
        catch (Exception ex)
        {
            ModsStatusIsError = true;
            ModsStatusMessage = L(
                $"Ошибка проверки совместимости: {ex.Message}",
                $"Compatibility check failed: {ex.Message}");
        }
        finally
        {
            IsCheckingCompatibility = false;
        }
    }

    [RelayCommand]
    private Task CheckModUpdatesAsync() => CheckUpdatesInternalAsync(silent: false);

    private async Task CheckUpdatesInternalAsync(bool silent)
    {
        if (_model is null || IsCheckingModUpdates || IsUpdatingMods)
            return;

        var targetInstance = _model;
        IsCheckingModUpdates = true;
        if (!silent)
        {
            ModsStatusIsError = false;
            ModsStatusMessage = "Проверка обновлений и загрузка иконок с Modrinth / CurseForge...";
        }

        try
        {
            var updates = await _catalogService.CheckUpdatesAndEnrichIconsAsync(targetInstance);
            if (_model?.Id != targetInstance.Id)
                return;

            _availableModUpdates = updates.ToList();
            AvailableUpdatesCount = _availableModUpdates.Count;

            // Reload DB-enriched icon URLs and apply update badges
            var refreshedMods = await _modManagementService.ScanInstanceModsAsync(targetInstance);
            var updateLookup = _availableModUpdates.ToDictionary(u => u.InstalledFileName, StringComparer.OrdinalIgnoreCase);

            var oldMods = _allMods;
            _allMods = refreshedMods
                .Select(entry =>
                {
                    var row = new InstalledModRowViewModel(entry, RecalculateModSelection);
                    if (updateLookup.TryGetValue(entry.FileName, out var upd))
                        row.AvailableUpdate = upd;
                    return row;
                })
                .ToList();

            ModsCount = _allMods.Count;
            ApplyModFilter();
            DisposeModRowIcons(oldMods);

            var dbAll = await _modRepository.GetByInstanceAsync(targetInstance.Id);
            var dbIconByFile = dbAll
                .Where(m => !string.IsNullOrWhiteSpace(m.IconUrl))
                .GroupBy(m => m.FileName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().IconUrl, StringComparer.OrdinalIgnoreCase);

            foreach (var rp in ResourcePacks)
                if (dbIconByFile.TryGetValue(rp.FileName, out var url)) rp.IconUrl = url;
            foreach (var sh in ShaderPacks)
                if (dbIconByFile.TryGetValue(sh.FileName, out var url)) sh.IconUrl = url;

            _ = LoadContentIconsAsync(_allMods.ToList(), ResourcePacks.ToList(), ShaderPacks.ToList());

            if (!silent)
            {
                ModsStatusIsError = false;
                ModsStatusMessage = _availableModUpdates.Count > 0
                    ? $"Найдено обновлений модов: {_availableModUpdates.Count}."
                    : "Все распознанные моды актуальны.";
            }
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                ModsStatusIsError = true;
                ModsStatusMessage = $"Ошибка проверки обновлений: {ex.Message}";
            }
        }
        finally
        {
            IsCheckingModUpdates = false;
        }
    }

    [RelayCommand]
    private async Task UpdateAllModsAsync()
    {
        if (_model is null || _availableModUpdates.Count == 0 || IsUpdatingMods)
            return;

        IsUpdatingMods = true;
        ModsStatusIsError = false;

        try
        {
            ModsStatusMessage = L("Создание защитного снапшота...", "Creating safety snapshot...");
            try
            {
                await _snapshotService.CreateSnapshotAsync(
                    _model,
                    L($"Перед обновлением модов ({_availableModUpdates.Count})", $"Before updating mods ({_availableModUpdates.Count})"),
                    isAuto: true,
                    includeConfigs: false);
            }
            catch
            {
                // Safety snapshot is best-effort and should not block mod updates
            }

            var progress = new Progress<string>(msg => ModsStatusMessage = msg);
            var updated = await _catalogService.ApplyUpdatesAsync(_model, _availableModUpdates, progress);
            _availableModUpdates.Clear();
            AvailableUpdatesCount = 0;

            ModsStatusIsError = false;
            ModsStatusMessage = $"Обновлено модов: {updated}.";
            await RefreshFilesAsync();
        }
        catch (Exception ex)
        {
            ModsStatusIsError = true;
            ModsStatusMessage = $"Ошибка обновления: {ex.Message}";
        }
        finally
        {
            IsUpdatingMods = false;
        }
    }

    [RelayCommand]
    private async Task UpdateSingleModAsync(InstalledModRowViewModel mod)
    {
        if (_model is null || mod.AvailableUpdate is null || IsUpdatingMods)
            return;

        IsUpdatingMods = true;
        ModsStatusIsError = false;

        try
        {
            var targetUpd = mod.AvailableUpdate;
            var progress = new Progress<string>(msg => ModsStatusMessage = msg);
            await _catalogService.ApplyUpdatesAsync(_model, [targetUpd], progress);

            _availableModUpdates.RemoveAll(u => string.Equals(u.InstalledFileName, targetUpd.InstalledFileName, StringComparison.OrdinalIgnoreCase));
            AvailableUpdatesCount = _availableModUpdates.Count;

            ModsStatusIsError = false;
            ModsStatusMessage = $"Мод «{mod.DisplayName}» обновлён до {targetUpd.LatestVersion.VersionNumber}.";
            await RefreshFilesAsync();
        }
        catch (Exception ex)
        {
            ModsStatusIsError = true;
            ModsStatusMessage = $"Ошибка обновления «{mod.DisplayName}»: {ex.Message}";
        }
        finally
        {
            IsUpdatingMods = false;
        }
    }

    public ObservableCollection<ModVersionSwitchOptionViewModel> ModVersionOptions { get; } = [];
    private List<ModVersionSwitchOptionViewModel> _allLoadedVersionOptions = [];

    private ContentVersionSwitchTarget? _versionSwitchTarget;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveModVersionModal))] private bool _isModVersionModalOpen;
    public InstanceDetailViewModel? ActiveModVersionModal => IsModVersionModalOpen ? this : null;
    [ObservableProperty] private InstalledModRowViewModel? _versionSwitchMod;
    [ObservableProperty] private bool _isLoadingModVersions;
    [ObservableProperty] private bool _isApplyingModVersion;
    [ObservableProperty] private bool _showAllMcVersionsForMod;
    [ObservableProperty] private string _modVersionSearchQuery = string.Empty;
    [ObservableProperty] private string? _modVersionModalError;

    public string ModVersionsCountSummary => ModVersionOptions.Count > 0
        ? L($"Доступно версий: {ModVersionOptions.Count}", $"Available versions: {ModVersionOptions.Count}")
        : string.Empty;

    partial void OnModVersionSearchQueryChanged(string value) => ApplyModVersionSearchFilter();

    private void ApplyModVersionSearchFilter()
    {
        var term = ModVersionSearchQuery.Trim();
        ModVersionOptions.Clear();
        foreach (var opt in _allLoadedVersionOptions)
        {
            if (string.IsNullOrWhiteSpace(term) ||
                opt.VersionNumber.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                opt.FileName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                opt.GameVersionsSummary.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                ModVersionOptions.Add(opt);
            }
        }
        OnPropertyChanged(nameof(ModVersionsCountSummary));
    }

    public string ModVersionModalTitle => _versionSwitchTarget?.DisplayName ?? string.Empty;

    public string ModVersionModalSubtitle
    {
        get
        {
            if (_versionSwitchTarget is null || _model is null)
                return string.Empty;

            var platformLabel = _versionSwitchTarget.Platform switch
            {
                ModPlatform.Modrinth => " · Modrinth",
                ModPlatform.CurseForge => " · CurseForge",
                _ => string.Empty
            };

            return _versionSwitchTarget.ContentType == ModContentType.Mod
                ? $"{_model.MinecraftVersion} · {_model.LoaderType}{platformLabel}"
                : $"{_model.MinecraftVersion}{platformLabel}";
        }
    }

    partial void OnVersionSwitchModChanged(InstalledModRowViewModel? value)
    {
        OnPropertyChanged(nameof(ModVersionModalTitle));
        OnPropertyChanged(nameof(ModVersionModalSubtitle));
    }

    partial void OnShowAllMcVersionsForModChanged(bool value)
    {
        if (IsModVersionModalOpen && _versionSwitchTarget is not null)
            _ = LoadContentSwitchVersionsAsync(_versionSwitchTarget);
    }

    [RelayCommand]
    private async Task OpenModVersionSwitcherAsync(InstalledModRowViewModel mod)
    {
        if (_model is null || IsUpdatingMods)
            return;

        VersionSwitchMod = mod;
        var e = mod.Entry;
        _versionSwitchTarget = new ContentVersionSwitchTarget(
            ModContentType.Mod,
            e.Platform,
            e.ProjectId,
            e.VersionId,
            e.VersionNumber,
            e.DisplayName,
            e.FileName,
            e.FullPath,
            e.IconUrl,
            ModRow: mod);

        OnPropertyChanged(nameof(ModVersionModalTitle));
        OnPropertyChanged(nameof(ModVersionModalSubtitle));
        ModVersionModalError = null;
        ModVersionSearchQuery = string.Empty;
        _allLoadedVersionOptions.Clear();
        ModVersionOptions.Clear();
        OnPropertyChanged(nameof(ModVersionsCountSummary));
        ShowAllMcVersionsForMod = false;
        IsModVersionModalOpen = true;

        await LoadContentSwitchVersionsAsync(_versionSwitchTarget);
    }

    [RelayCommand]
    private async Task OpenContentVersionSwitcherAsync(LocalContentFileItem item)
    {
        if (_model is null || IsUpdatingMods || item.IsDirectory)
            return;

        VersionSwitchMod = null;
        _versionSwitchTarget = new ContentVersionSwitchTarget(
            item.ContentType,
            item.Platform,
            item.ProjectId,
            item.VersionId,
            item.VersionNumber,
            item.EffectiveDisplayName,
            item.FileName,
            item.FullPath,
            item.IconUrl,
            ContentItem: item);

        OnPropertyChanged(nameof(ModVersionModalTitle));
        OnPropertyChanged(nameof(ModVersionModalSubtitle));
        ModVersionModalError = null;
        ModVersionSearchQuery = string.Empty;
        _allLoadedVersionOptions.Clear();
        ModVersionOptions.Clear();
        OnPropertyChanged(nameof(ModVersionsCountSummary));
        ShowAllMcVersionsForMod = false;
        IsModVersionModalOpen = true;

        await LoadContentSwitchVersionsAsync(_versionSwitchTarget);
    }

    [RelayCommand]
    private void CloseModVersionModal()
    {
        _modVersionLoadCts?.Cancel();
        IsModVersionModalOpen = false;
        VersionSwitchMod = null;
        _versionSwitchTarget = null;
        ModVersionModalError = null;
        ModVersionSearchQuery = string.Empty;
        _allLoadedVersionOptions.Clear();
        ModVersionOptions.Clear();
        OnPropertyChanged(nameof(ModVersionsCountSummary));
    }

    private async Task LoadContentSwitchVersionsAsync(ContentVersionSwitchTarget target)
    {
        if (_model is null)
            return;

        _modVersionLoadCts?.Cancel();
        _modVersionLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _modVersionLoadCts = cts;

        IsLoadingModVersions = true;
        ModVersionModalError = null;
        ModVersionOptions.Clear();

        try
        {
            var platform = target.Platform;
            var projectId = target.ProjectId;
            var currentVersionId = target.VersionId;
            var displayName = target.DisplayName;
            var iconUrl = target.IconUrl;

            // If file was added manually without catalog metadata yet, identify it once via SHA-512 / MurmurHash2
            if (string.IsNullOrWhiteSpace(projectId) || platform == ModPlatform.Local)
            {
                await _catalogService.CheckUpdatesAndEnrichIconsAsync(_model, cts.Token);
                var dbMods = await _modRepository.GetByInstanceAsync(_model.Id, cts.Token);
                var baseName = target.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                    ? target.FileName[..^9]
                    : target.FileName;
                var matched = dbMods.FirstOrDefault(m =>
                    string.Equals(m.FileName, target.FileName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(
                        m.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? m.FileName[..^9] : m.FileName,
                        baseName,
                        StringComparison.OrdinalIgnoreCase));

                if (matched is not null && !string.IsNullOrWhiteSpace(matched.ProjectId) && matched.Platform != ModPlatform.Local)
                {
                    platform = matched.Platform;
                    projectId = matched.ProjectId;
                    currentVersionId = matched.VersionId;
                    if (!string.IsNullOrWhiteSpace(matched.DisplayName))
                        displayName = matched.DisplayName;
                    iconUrl = matched.IconUrl ?? iconUrl;

                    _versionSwitchTarget = target with
                    {
                        Platform = platform,
                        ProjectId = projectId,
                        VersionId = currentVersionId,
                        VersionNumber = matched.VersionNumber ?? target.VersionNumber,
                        DisplayName = displayName,
                        IconUrl = iconUrl
                    };

                    if (target.ModRow is not null)
                    {
                        target.ModRow.UpdateEntry(target.ModRow.Entry with
                        {
                            Platform = matched.Platform,
                            ProjectId = matched.ProjectId,
                            VersionId = matched.VersionId,
                            IconUrl = matched.IconUrl ?? target.ModRow.Entry.IconUrl
                        });
                    }
                    else if (target.ContentItem is not null)
                    {
                        target.ContentItem.ApplyCatalogMetadata(matched);
                    }

                    OnPropertyChanged(nameof(ModVersionModalTitle));
                    OnPropertyChanged(nameof(ModVersionModalSubtitle));
                }
            }

            if (string.IsNullOrWhiteSpace(projectId) || platform == ModPlatform.Local)
            {
                ModVersionModalError = L(
                    "Этот файл не найден на Modrinth или CurseForge — смена версии доступна для контента из каталога.",
                    "This file was not found on Modrinth or CurseForge — version switching is available for catalog items.");
                return;
            }

            var mcFilter = ShowAllMcVersionsForMod ? null : _model.MinecraftVersion;
            var loaderFilter = target.ContentType == ModContentType.Mod && _model.LoaderType != ModLoaderType.Vanilla
                ? (ModLoaderType?)_model.LoaderType
                : null;
            var versions = await _catalogService.GetVersionsAsync(
                platform,
                projectId,
                mcFilter,
                loaderFilter,
                target.ContentType,
                cts.Token);

            if (cts.IsCancellationRequested)
                return;

            var currentBaseFile = target.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                ? target.FileName[..^9]
                : target.FileName;

            _allLoadedVersionOptions.Clear();
            foreach (var v in versions.Take(60))
            {
                var isCurrent =
                    (!string.IsNullOrWhiteSpace(currentVersionId) && string.Equals(v.VersionId, currentVersionId, StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(v.FileName, currentBaseFile, StringComparison.OrdinalIgnoreCase);
                _allLoadedVersionOptions.Add(new ModVersionSwitchOptionViewModel(v, isCurrent));
            }
            ApplyModVersionSearchFilter();

            if (ModVersionOptions.Count == 0)
            {
                ModVersionModalError = ShowAllMcVersionsForMod
                    ? L("Не найдено доступных версий для этой сборки.", "No available versions found for this instance.")
                    : L(
                        $"Нет других версий для Minecraft {_model.MinecraftVersion}. Включите «Все версии MC» выше, чтобы увидеть все релизы.",
                        $"No other versions found for Minecraft {_model.MinecraftVersion}. Enable \"All MC versions\" above to see all releases.");
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer modal action
        }
        catch (Exception ex)
        {
            ModVersionModalError = L($"Не удалось загрузить список версий: {ex.Message}", $"Failed to load versions: {ex.Message}");
        }
        finally
        {
            IsLoadingModVersions = false;
        }
    }

    [RelayCommand]
    private async Task ApplyModVersionSwitchAsync(ModVersionSwitchOptionViewModel option)
    {
        if (_model is null || _versionSwitchTarget is null || IsApplyingModVersion || option.IsCurrent)
            return;

        if (option.IsBlockedDistribution)
        {
            if (!string.IsNullOrWhiteSpace(option.Version.ManualDownloadPageUrl))
                _dialogService.OpenUrlInBrowser(option.Version.ManualDownloadPageUrl);
            ModVersionModalError = L(
                "Автор запретил прямую загрузку этой версии через API CurseForge — открыта страница файла в браузере.",
                "The author disabled third-party downloads for this file on CurseForge — opened the file page in your browser.");
            return;
        }

        var target = _versionSwitchTarget;
        if (string.IsNullOrWhiteSpace(target.ProjectId) || target.Platform == ModPlatform.Local)
            return;

        IsApplyingModVersion = true;
        ModVersionModalError = null;

        try
        {
            var candidate = new ModUpdateCandidate(
                target.Platform,
                target.FileName,
                target.FullPath,
                target.ProjectId,
                target.DisplayName,
                target.VersionNumber,
                option.Version,
                target.IconUrl,
                target.ContentType);

            var progress = new Progress<string>(msg =>
            {
                if (target.ContentType == ModContentType.Mod) ModsStatusMessage = msg;
                else if (target.ContentType == ModContentType.ResourcePack) ResourcePacksStatusMessage = msg;
                else if (target.ContentType == ModContentType.ShaderPack) ShaderPacksStatusMessage = msg;
                else if (target.ContentType == ModContentType.DataPack) DatapacksStatusMessage = msg;
            });

            await _catalogService.ApplyUpdatesAsync(_model, [candidate], progress);

            if (target.ContentType == ModContentType.Mod)
            {
                _availableModUpdates.RemoveAll(u => string.Equals(u.InstalledFileName, target.FileName, StringComparison.OrdinalIgnoreCase));
                AvailableUpdatesCount = _availableModUpdates.Count;
            }

            IsModVersionModalOpen = false;
            VersionSwitchMod = null;
            _versionSwitchTarget = null;

            var doneMsg = L(
                $"Версия «{target.DisplayName}» изменена на {option.Version.VersionNumber}.",
                $"Switched \"{target.DisplayName}\" to {option.Version.VersionNumber}.");
            if (target.ContentType == ModContentType.Mod)
            {
                ModsStatusIsError = false;
                ModsStatusMessage = doneMsg;
            }
            else if (target.ContentType == ModContentType.ResourcePack)
            {
                ResourcePacksStatusMessage = doneMsg;
            }
            else if (target.ContentType == ModContentType.ShaderPack)
            {
                ShaderPacksStatusMessage = doneMsg;
            }
            else if (target.ContentType == ModContentType.DataPack)
            {
                DatapacksStatusMessage = doneMsg;
            }

            await RefreshFilesAsync();
        }
        catch (Exception ex)
        {
            ModVersionModalError = L($"Ошибка смены версии: {ex.Message}", $"Version switch failed: {ex.Message}");
        }
        finally
        {
            IsApplyingModVersion = false;
        }
    }

    public ObservableCollection<string> UpgradeMinecraftVersions { get; } = [];
    public ObservableCollection<ModLoaderVersionInfo> AvailableUpgradeLoaderVersions { get; } = [];
    public ObservableCollection<InstanceUpgradeRowViewModel> UpgradePlanRows { get; } = [];
    public ObservableCollection<string> UpgradeConflictNotes { get; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveUpgradeModal))] private bool _isUpgradeModalOpen;
    public InstanceDetailViewModel? ActiveUpgradeModal => IsUpgradeModalOpen ? this : null;
    [ObservableProperty] private string _upgradeTargetMcVersion = string.Empty;
    [ObservableProperty] private ModLoaderType _upgradeTargetLoaderType = ModLoaderType.Fabric;
    [ObservableProperty] private ModLoaderVersionInfo? _selectedUpgradeLoaderVersion;
    [ObservableProperty] private bool _isLoadingUpgradeLoaderVersions;
    [ObservableProperty] private bool _hasNoUpgradeLoaderVersions;
    [ObservableProperty] private bool _isPlanningUpgrade;
    [ObservableProperty] private bool _isApplyingUpgrade;
    [ObservableProperty] private bool _upgradeAutoDisableIncompatible = true;
    [ObservableProperty] private bool _upgradeIncludePacksAndShaders = true;
    [ObservableProperty] private string? _upgradeStatusMessage;
    [ObservableProperty] private bool _upgradeStatusIsError;
    [ObservableProperty] private string _upgradeSummaryLine = string.Empty;
    [ObservableProperty] private bool _hasUpgradePlan;

    public bool UpgradeIsNotVanilla => UpgradeTargetLoaderType != ModLoaderType.Vanilla;
    public bool HasUpgradeConflictNotes => UpgradeConflictNotes.Count > 0;
    public bool CanAnalyzeUpgrade =>
        !IsPlanningUpgrade && !IsApplyingUpgrade && !string.IsNullOrWhiteSpace(UpgradeTargetMcVersion) &&
        (UpgradeTargetLoaderType == ModLoaderType.Vanilla || (!IsLoadingUpgradeLoaderVersions && !HasNoUpgradeLoaderVersions && SelectedUpgradeLoaderVersion is not null));
    public bool CanApplyUpgrade =>
        HasUpgradePlan && _currentUpgradePlan is not null && !IsPlanningUpgrade && !IsApplyingUpgrade && CanAnalyzeUpgrade;

    partial void OnUpgradeTargetMcVersionChanged(string value)
    {
        if (!IsUpgradeModalOpen || string.IsNullOrWhiteSpace(value)) return;
        HasUpgradePlan = false;
        _currentUpgradePlan = null;
        UpgradePlanRows.Clear();
        UpgradeConflictNotes.Clear();
        OnPropertyChanged(nameof(HasUpgradeConflictNotes));
        OnPropertyChanged(nameof(CanAnalyzeUpgrade));
        OnPropertyChanged(nameof(CanApplyUpgrade));
        _ = LoadUpgradeLoaderVersionsAndPlanAsync();
    }

    partial void OnUpgradeTargetLoaderTypeChanged(ModLoaderType value)
    {
        OnPropertyChanged(nameof(UpgradeIsNotVanilla));
        if (!IsUpgradeModalOpen) return;
        HasUpgradePlan = false;
        _currentUpgradePlan = null;
        UpgradePlanRows.Clear();
        UpgradeConflictNotes.Clear();
        OnPropertyChanged(nameof(HasUpgradeConflictNotes));
        OnPropertyChanged(nameof(CanAnalyzeUpgrade));
        OnPropertyChanged(nameof(CanApplyUpgrade));
        _ = RefreshUpgradeVersionsAndLoadAsync(value, autoSelectNewest: false);
    }

    partial void OnSelectedUpgradeLoaderVersionChanged(ModLoaderVersionInfo? value)
    {
        OnPropertyChanged(nameof(CanAnalyzeUpgrade));
        OnPropertyChanged(nameof(CanApplyUpgrade));
    }

    partial void OnIsLoadingUpgradeLoaderVersionsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAnalyzeUpgrade));
        OnPropertyChanged(nameof(CanApplyUpgrade));
    }

    partial void OnHasNoUpgradeLoaderVersionsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAnalyzeUpgrade));
        OnPropertyChanged(nameof(CanApplyUpgrade));
    }

    partial void OnIsPlanningUpgradeChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAnalyzeUpgrade));
        OnPropertyChanged(nameof(CanApplyUpgrade));
    }

    partial void OnIsApplyingUpgradeChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAnalyzeUpgrade));
        OnPropertyChanged(nameof(CanApplyUpgrade));
    }

    partial void OnHasUpgradePlanChanged(bool value) => OnPropertyChanged(nameof(CanApplyUpgrade));

    partial void OnUpgradeIncludePacksAndShadersChanged(bool value)
    {
        if (IsUpgradeModalOpen && HasUpgradePlan && CanAnalyzeUpgrade)
            _ = AnalyzeUpgradePlanAsync();
    }

    [RelayCommand]
    private async Task OpenUpgradeModalAsync()
    {
        if (_model is null)
            return;

        IsInstanceSettingsModalOpen = false;
        IsExportModalOpen = false;
        IsModVersionModalOpen = false;

        UpgradeStatusMessage = null;
        UpgradeStatusIsError = false;
        UpgradeSummaryLine = string.Empty;
        UpgradePlanRows.Clear();
        UpgradeConflictNotes.Clear();
        OnPropertyChanged(nameof(HasUpgradeConflictNotes));
        _currentUpgradePlan = null;
        HasUpgradePlan = false;

        if (!_mojangVersionsLoaded)
            await LoadMojangVersionsAsync();

        IsUpgradeModalOpen = true;
        UpgradeTargetLoaderType = _model.LoaderType;
        await RefreshUpgradeVersionsAndLoadAsync(_model.LoaderType, autoSelectNewest: true);
    }

    private async Task RefreshUpgradeVersionsAndLoadAsync(ModLoaderType targetLoader, bool autoSelectNewest)
    {
        if (_model is null)
            return;

        IReadOnlySet<string>? supportedByLoader = null;
        if (targetLoader != ModLoaderType.Vanilla)
        {
            try
            {
                supportedByLoader = await _modLoaderService.GetSupportedMinecraftVersionsAsync(targetLoader);
            }
            catch
            {
                supportedByLoader = null;
            }
        }

        var prevTarget = UpgradeTargetMcVersion;
        UpgradeMinecraftVersions.Clear();
        foreach (var v in AvailableMinecraftVersions)
        {
            var isSupported = targetLoader == ModLoaderType.Vanilla ||
                              (supportedByLoader is { Count: > 0 }
                                  ? supportedByLoader.Contains(v)
                                  : ModLoaderCompatibility.IsPlausiblySupported(targetLoader, v));
            if (isSupported)
                UpgradeMinecraftVersions.Add(v);
        }

        if (!UpgradeMinecraftVersions.Contains(_model.MinecraftVersion))
            UpgradeMinecraftVersions.Insert(0, _model.MinecraftVersion);

        if (autoSelectNewest || string.IsNullOrWhiteSpace(prevTarget) || !UpgradeMinecraftVersions.Contains(prevTarget))
        {
            var newestOther = UpgradeMinecraftVersions.FirstOrDefault(v =>
                !string.Equals(v, _model.MinecraftVersion, StringComparison.OrdinalIgnoreCase) &&
                SemanticVersionComparer.Compare(v, _model.MinecraftVersion) > 0);
            UpgradeTargetMcVersion = newestOther ?? UpgradeMinecraftVersions.FirstOrDefault() ?? _model.MinecraftVersion;
        }

        await LoadUpgradeLoaderVersionsAndPlanAsync();
    }

    [RelayCommand]
    private void CloseUpgradeModal()
    {
        if (IsApplyingUpgrade)
            return;

        _upgradeLoaderVersionsCts?.Cancel();
        _upgradePlanCts?.Cancel();
        IsUpgradeModalOpen = false;
    }

    private async Task LoadUpgradeLoaderVersionsAndPlanAsync()
    {
        if (_model is null || string.IsNullOrWhiteSpace(UpgradeTargetMcVersion))
            return;

        _upgradeLoaderVersionsCts?.Cancel();
        _upgradeLoaderVersionsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _upgradeLoaderVersionsCts = cts;

        AvailableUpgradeLoaderVersions.Clear();
        SelectedUpgradeLoaderVersion = null;
        HasNoUpgradeLoaderVersions = false;

        if (UpgradeTargetLoaderType == ModLoaderType.Vanilla)
        {
            IsLoadingUpgradeLoaderVersions = false;
            await AnalyzeUpgradePlanAsync();
            return;
        }

        if (!ModLoaderCompatibility.IsPlausiblySupported(UpgradeTargetLoaderType, UpgradeTargetMcVersion))
        {
            HasNoUpgradeLoaderVersions = true;
            IsLoadingUpgradeLoaderVersions = false;
            return;
        }

        IsLoadingUpgradeLoaderVersions = true;
        try
        {
            var versions = await _modLoaderService.GetAvailableVersionsAsync(UpgradeTargetLoaderType, UpgradeTargetMcVersion, includeUnstable: true, cts.Token);
            if (cts.IsCancellationRequested)
                return;

            foreach (var v in versions.Take(25))
                AvailableUpgradeLoaderVersions.Add(v);

            HasNoUpgradeLoaderVersions = AvailableUpgradeLoaderVersions.Count == 0;
            SelectedUpgradeLoaderVersion = AvailableUpgradeLoaderVersions.FirstOrDefault(v => v.IsStable)
                ?? AvailableUpgradeLoaderVersions.FirstOrDefault();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            HasNoUpgradeLoaderVersions = true;
        }
        finally
        {
            IsLoadingUpgradeLoaderVersions = false;
        }

        if (!cts.IsCancellationRequested && !HasNoUpgradeLoaderVersions && SelectedUpgradeLoaderVersion is not null)
            await AnalyzeUpgradePlanAsync();
    }

    [RelayCommand]
    private async Task AnalyzeUpgradePlanAsync()
    {
        if (_model is null || !CanAnalyzeUpgrade)
            return;

        _upgradePlanCts?.Cancel();
        _upgradePlanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _upgradePlanCts = cts;

        IsPlanningUpgrade = true;
        UpgradeStatusIsError = false;
        UpgradeStatusMessage = L("Анализ модов и проверка совместимости...", "Analyzing mods and checking compatibility...");
        UpgradePlanRows.Clear();
        UpgradeConflictNotes.Clear();
        OnPropertyChanged(nameof(HasUpgradeConflictNotes));
        HasUpgradePlan = false;
        _currentUpgradePlan = null;

        try
        {
            var progress = new Progress<string>(msg => UpgradeStatusMessage = msg);
            var loaderVer = UpgradeTargetLoaderType == ModLoaderType.Vanilla ? null : SelectedUpgradeLoaderVersion?.Version;

            var plan = await _catalogService.PlanInstanceUpgradeAsync(
                _model,
                UpgradeTargetMcVersion,
                UpgradeTargetLoaderType,
                loaderVer,
                UpgradeIncludePacksAndShaders,
                progress,
                cts.Token);

            if (cts.IsCancellationRequested)
                return;

            _currentUpgradePlan = plan;
            foreach (var item in plan.Items)
                UpgradePlanRows.Add(new InstanceUpgradeRowViewModel(item));
            foreach (var note in plan.ConflictResolutions)
                UpgradeConflictNotes.Add(note);
            OnPropertyChanged(nameof(HasUpgradeConflictNotes));

            var upgCount = plan.Items.Count(i => i.Action == InstanceUpgradeItemAction.Upgrade);
            var depCount = plan.Items.Count(i => i.Action == InstanceUpgradeItemAction.InstallDependency);
            var disCount = plan.Items.Count(i => i.Action == InstanceUpgradeItemAction.DisableIncompatible);
            var keepCount = plan.Items.Count(i => i.Action is InstanceUpgradeItemAction.KeepCompatible or InstanceUpgradeItemAction.KeepLocalUnknown);

            UpgradeSummaryLine = L(
                $"Обновятся: {upgCount} · Новые зависимости: {depCount} · Отключатся: {disCount} · Без изменений: {keepCount}",
                $"Upgrade: {upgCount} · New dependencies: {depCount} · Disable: {disCount} · Unchanged: {keepCount}");
            UpgradeStatusMessage = plan.Items.Count == 0
                ? L("В сборке нет модов — будет обновлена только версия Minecraft и загрузчик.", "No mods installed — only Minecraft and loader versions will be updated.")
                : null;
            HasUpgradePlan = true;
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (Exception ex)
        {
            UpgradeStatusIsError = true;
            UpgradeStatusMessage = L($"Ошибка анализа обновления: {ex.Message}", $"Upgrade analysis failed: {ex.Message}");
        }
        finally
        {
            IsPlanningUpgrade = false;
        }
    }

    [RelayCommand]
    private async Task ApplyInstanceUpgradeAsync()
    {
        if (_model is null || _currentUpgradePlan is null || !CanApplyUpgrade)
            return;

        IsApplyingUpgrade = true;
        UpgradeStatusIsError = false;
        UpgradeStatusMessage = L("Запуск обновления сборки...", "Starting instance upgrade...");

        try
        {
            UpgradeStatusMessage = L("Создание защитного снапшота...", "Creating safety snapshot...");
            try
            {
                await _snapshotService.CreateSnapshotAsync(
                    _model,
                    L($"Перед обновлением до MC {_currentUpgradePlan.TargetMinecraftVersion}", $"Before upgrade to MC {_currentUpgradePlan.TargetMinecraftVersion}"),
                    note: $"{_model.MinecraftVersion} ({_model.LoaderType}) -> {_currentUpgradePlan.TargetMinecraftVersion} ({_currentUpgradePlan.TargetLoaderType})",
                    isAuto: true,
                    includeConfigs: false);
            }
            catch
            {
                // Safety snapshot is best-effort and should not block instance upgrade
            }

            var progress = new Progress<string>(msg => UpgradeStatusMessage = msg);
            var result = await _catalogService.ExecuteInstanceUpgradeAsync(
                _model,
                _currentUpgradePlan,
                UpgradeAutoDisableIncompatible,
                progress);

            _availableModUpdates.Clear();
            AvailableUpdatesCount = 0;

            SyncFromModel();
            await _onLibraryChanged();
            await RefreshFilesAsync();

            ModsStatusIsError = false;
            var summary = L(
                $"Сборка обновлена до MC {_model.MinecraftVersion} ({_model.LoaderType}): обновлено {result.UpgradedCount}, зависимостей {result.InstalledDependenciesCount}, отключено {result.DisabledCount}.",
                $"Instance upgraded to MC {_model.MinecraftVersion} ({_model.LoaderType}): upgraded {result.UpgradedCount}, dependencies {result.InstalledDependenciesCount}, disabled {result.DisabledCount}.");
            if (result.Warnings.Count > 0)
                summary += " " + string.Join(" ", result.Warnings.Take(2));

            ModsStatusMessage = summary;
            IsUpgradeModalOpen = false;
            _currentUpgradePlan = null;
            HasUpgradePlan = false;
        }
        catch (Exception ex)
        {
            UpgradeStatusIsError = true;
            UpgradeStatusMessage = L($"Ошибка обновления сборки: {ex.Message}", $"Instance upgrade failed: {ex.Message}");
        }
        finally
        {
            IsApplyingUpgrade = false;
        }
    }

    // Local mod management commands

    [RelayCommand]
    private async Task ImportModFilesAsync()
    {
        if (_model is null) return;
        var files = await _dialogService.PickModJarFilesAsync("Выберите .jar файлы модов для импорта");
        if (files.Count == 0) return;

        await ImportDroppedModFilesAsync(files);
    }

    public async Task ImportDroppedModFilesAsync(IReadOnlyList<string> filePaths)
    {
        if (_model is null || filePaths.Count == 0) return;

        try
        {
            var imported = await _modManagementService.ImportModFilesAsync(_model, filePaths);
            if (imported.Count > 0)
            {
                ModsStatusIsError = false;
                ModsStatusMessage = imported.Count == 1
                    ? $"Импортирован мод: {imported[0]}"
                    : $"Импортировано модов: {imported.Count}";
                await RefreshFilesAsync();
            }
        }
        catch (Exception ex)
        {
            ModsStatusIsError = true;
            ModsStatusMessage = $"Ошибка импорта: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ToggleModEnabledAsync(InstalledModRowViewModel mod)
    {
        if (_model is null) return;
        try
        {
            var updated = await _modManagementService.SetModEnabledAsync(_model, mod.Entry, !mod.IsEnabled);
            mod.UpdateEntry(updated);
            ModsStatusMessage = null;
            ApplyModFilter();
            OnPropertyChanged(nameof(CanStartModBisect));
        }
        catch (Exception ex)
        {
            ModsStatusIsError = true;
            ModsStatusMessage = $"Не удалось переключить мод «{mod.DisplayName}»: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task EnableSelectedModsAsync() => await SetSelectedModsEnabledAsync(true);

    [RelayCommand]
    private async Task DisableSelectedModsAsync() => await SetSelectedModsEnabledAsync(false);

    private async Task SetSelectedModsEnabledAsync(bool enabled)
    {
        if (_model is null) return;
        var selected = _allMods.Where(m => m.IsSelected).ToList();
        if (selected.Count == 0) return;

        var changed = 0;
        try
        {
            foreach (var mod in selected)
            {
                if (mod.IsEnabled == enabled) continue;
                var updated = await _modManagementService.SetModEnabledAsync(_model, mod.Entry, enabled);
                mod.UpdateEntry(updated);
                changed++;
            }

            ModsStatusIsError = false;
            ModsStatusMessage = enabled
                ? $"Включено модов: {changed}"
                : $"Отключено модов: {changed}";
            ApplyModFilter();
            OnPropertyChanged(nameof(CanStartModBisect));
        }
        catch (Exception ex)
        {
            ModsStatusIsError = true;
            ModsStatusMessage = $"Ошибка при обновлении модов: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearModSelection()
    {
        _suppressSelectionCallbacks = true;
        try
        {
            foreach (var m in _allMods)
                m.IsSelected = false;
            AreAllVisibleModsSelected = false;
        }
        finally
        {
            _suppressSelectionCallbacks = false;
        }

        RecalculateModSelection();
    }

    [RelayCommand]
    private void RequestDeleteSingleMod(InstalledModRowViewModel mod)
    {
        OpenModDeleteModal([mod.Entry]);
    }

    [RelayCommand]
    private void RequestDeleteSelectedMods()
    {
        var selected = _allMods.Where(m => m.IsSelected).Select(m => m.Entry).ToList();
        if (selected.Count == 0) return;
        OpenModDeleteModal(selected);
    }

    [RelayCommand]
    private void RequestDeleteContentItem(LocalContentFileItem item)
    {
        _pendingDeleteMods = [];
        _pendingDeleteContentItem = item;
        IsDeletingGeneralContent = true;
        ModDeleteError = null;
        MoveDeletedModsToRecycleBin = false;

        PendingDeleteModNames.Clear();
        PendingDeleteModNames.Add(item.FileName);
        ReverseDependencyWarnings.Clear();
        OnPropertyChanged(nameof(HasReverseDependencyWarnings));
        IsModDeleteModalOpen = true;
    }

    private void OpenModDeleteModal(List<InstalledModEntry> targets)
    {
        _pendingDeleteMods = targets;
        _pendingDeleteContentItem = null;
        IsDeletingGeneralContent = false;
        ModDeleteError = null;
        MoveDeletedModsToRecycleBin = false;

        PendingDeleteModNames.Clear();
        foreach (var t in targets)
            PendingDeleteModNames.Add(string.IsNullOrWhiteSpace(t.VersionNumber) ? t.DisplayName : $"{t.DisplayName} ({t.VersionNumber})");

        var warnings = _modManagementService.FindReverseDependencies(
            _allMods.Select(m => m.Entry).ToList(),
            targets);

        ReverseDependencyWarnings.Clear();
        foreach (var w in warnings)
            ReverseDependencyWarnings.Add(new ModDependencyWarningRow($"«{w.DependentModName}» требует «{w.TargetModName}» ({w.Reason})"));

        OnPropertyChanged(nameof(HasReverseDependencyWarnings));
        IsModDeleteModalOpen = true;
    }

    [RelayCommand]
    private void CancelDeleteMods()
    {
        IsModDeleteModalOpen = false;
        _pendingDeleteMods = [];
        _pendingDeleteContentItem = null;
        IsDeletingGeneralContent = false;
        ModDeleteError = null;
    }

    [RelayCommand]
    private async Task ConfirmDeleteModsAsync()
    {
        if (_model is null) return;

        if (_pendingDeleteContentItem is not null)
        {
            try
            {
                await _modManagementService.DeletePathAsync(_pendingDeleteContentItem.FullPath, MoveDeletedModsToRecycleBin);
                IsModDeleteModalOpen = false;
                _pendingDeleteContentItem = null;
                IsDeletingGeneralContent = false;
                ModDeleteError = null;
                await RefreshFilesAsync();
            }
            catch (Exception ex)
            {
                ModDeleteError = ex.Message;
            }

            return;
        }

        if (_pendingDeleteMods.Count == 0) return;

        try
        {
            var count = await _modManagementService.DeleteModsAsync(
                _model,
                _pendingDeleteMods,
                MoveDeletedModsToRecycleBin);

            IsModDeleteModalOpen = false;
            _pendingDeleteMods = [];
            ModDeleteError = null;

            ModsStatusIsError = false;
            ModsStatusMessage = MoveDeletedModsToRecycleBin
                ? $"Перемещено в корзину Windows: {count}"
                : $"Удалено навсегда: {count}";

            await RefreshFilesAsync();
        }
        catch (Exception ex)
        {
            ModDeleteError = ex.Message;
        }
    }

    private void RecalculateModSelection()
    {
        if (_suppressSelectionCallbacks)
            return;

        SelectedModsCount = _allMods.Count(m => m.IsSelected);

        _suppressSelectionCallbacks = true;
        try
        {
            AreAllVisibleModsSelected = FilteredMods.Count > 0 && FilteredMods.All(m => m.IsSelected);
        }
        finally
        {
            _suppressSelectionCallbacks = false;
        }
    }

    private async Task RefreshSnapshotsAsync()
    {
        if (_model is null)
            return;

        try
        {
            var list = await _snapshotService.ListSnapshotsAsync(_model);
            Snapshots.Clear();
            foreach (var snap in list)
                Snapshots.Add(new InstanceSnapshotRowViewModel(snap));
        }
        catch
        {
            Snapshots.Clear();
        }
    }

    private async Task RefreshBisectStateAsync()
    {
        if (_model is null)
        {
            ActiveBisectSession = null;
            return;
        }

        try
        {
            ActiveBisectSession = await _modBisectService.GetActiveSessionAsync(_model);
        }
        catch
        {
            ActiveBisectSession = null;
        }
    }

    [RelayCommand]
    private async Task CreateSnapshotAsync()
    {
        if (_model is null || IsSnapshotBusy)
            return;

        IsSnapshotBusy = true;
        SnapshotsStatusIsError = false;
        SnapshotsStatusMessage = L("Создание снапшота...", "Creating snapshot...");
        try
        {
            var name = string.IsNullOrWhiteSpace(CreateSnapshotName)
                ? L($"Снапшот {DateTime.Now:dd.MM.yyyy HH:mm}", $"Snapshot {DateTime.Now:dd.MM.yyyy HH:mm}")
                : CreateSnapshotName.Trim();

            var created = await _snapshotService.CreateSnapshotAsync(
                _model,
                name,
                note: null,
                isAuto: false,
                includeConfigs: CreateSnapshotIncludeConfigs);

            CreateSnapshotName = string.Empty;
            await RefreshSnapshotsAsync();
            SnapshotsStatusIsError = false;
            SnapshotsStatusMessage = L(
                $"Снапшот «{created.Name}» создан (модов: {created.TotalModsCount}).",
                $"Snapshot \"{created.Name}\" created ({created.TotalModsCount} mods).");
        }
        catch (Exception ex)
        {
            SnapshotsStatusIsError = true;
            SnapshotsStatusMessage = L($"Ошибка создания снапшота: {ex.Message}", $"Snapshot creation failed: {ex.Message}");
        }
        finally
        {
            IsSnapshotBusy = false;
        }
    }

    [RelayCommand]
    private async Task ToggleSnapshotDiffAsync(InstanceSnapshotRowViewModel row)
    {
        if (_model is null)
            return;

        if (row.IsDiffExpanded)
        {
            row.IsDiffExpanded = false;
            return;
        }

        row.IsLoadingDiff = true;
        row.IsDiffExpanded = true;
        try
        {
            var diff = await _snapshotService.ComputeDiffAsync(_model, row.Snapshot);
            row.SetDiff(diff);
        }
        catch (Exception ex)
        {
            row.DiffSummaryText = L($"Ошибка сравнения: {ex.Message}", $"Diff failed: {ex.Message}");
        }
        finally
        {
            row.IsLoadingDiff = false;
        }
    }

    [RelayCommand]
    private async Task RestoreSnapshotAsync(InstanceSnapshotRowViewModel row)
    {
        if (_model is null || IsSnapshotBusy || IsBisectBusy)
            return;

        IsSnapshotBusy = true;
        SnapshotsStatusIsError = false;
        SnapshotsStatusMessage = L($"Откат к снапшоту «{row.Name}»...", $"Restoring snapshot \"{row.Name}\"...");
        try
        {
            var res = await _snapshotService.RestoreSnapshotAsync(_model, row.Id);
            SyncFromModel();
            await _onLibraryChanged();
            await RefreshFilesAsync();

            if (res.MissingPoolFiles.Count > 0)
            {
                SnapshotsStatusIsError = true;
                SnapshotsStatusMessage = L(
                    $"Откат выполнен частично: восстановлено {res.RestoredModsCount}, не найдено в пуле: {res.MissingPoolFiles.Count}.",
                    $"Partially restored: {res.RestoredModsCount} mods restored, {res.MissingPoolFiles.Count} missing from asset pool.");
            }
            else
            {
                SnapshotsStatusIsError = false;
                var cfgNote = res.RestoredConfigs ? L(" Конфиги config/ также восстановлены.", " config/ folder restored.") : string.Empty;
                SnapshotsStatusMessage = L(
                    $"Сборка восстановлена к «{row.Name}» (модов: {res.RestoredModsCount}, убрано лишних: {res.RemovedExtraModsCount}).{cfgNote}",
                    $"Instance restored to \"{row.Name}\" ({res.RestoredModsCount} mods restored, {res.RemovedExtraModsCount} removed).{cfgNote}");
            }
        }
        catch (Exception ex)
        {
            SnapshotsStatusIsError = true;
            SnapshotsStatusMessage = L($"Ошибка отката: {ex.Message}", $"Restore failed: {ex.Message}");
        }
        finally
        {
            IsSnapshotBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteSnapshotAsync(InstanceSnapshotRowViewModel row)
    {
        if (_model is null || IsSnapshotBusy)
            return;

        try
        {
            await _snapshotService.DeleteSnapshotAsync(_model, row.Id);
            Snapshots.Remove(row);
            SnapshotsStatusIsError = false;
            SnapshotsStatusMessage = L($"Снапшот «{row.Name}» удалён.", $"Snapshot \"{row.Name}\" deleted.");
        }
        catch (Exception ex)
        {
            SnapshotsStatusIsError = true;
            SnapshotsStatusMessage = L($"Не удалось удалить снапшот: {ex.Message}", $"Failed to delete snapshot: {ex.Message}");
        }
    }

    [RelayCommand]
    private void RequestStartModBisect()
    {
        if (_model is null || HasActiveBisect || IsBisectBusy)
            return;

        if (_allMods.Count(m => m.IsEnabled) < 2)
        {
            ModsStatusIsError = true;
            ModsStatusMessage = L(
                "Для поиска сбойного мода нужно минимум 2 включённых мода.",
                "At least 2 enabled mods are required to run Mod Bisect.");
            return;
        }

        IsBisectConfirmOpen = true;
    }

    [RelayCommand]
    private void CancelStartModBisect() => IsBisectConfirmOpen = false;

    [RelayCommand]
    private async Task StartModBisectAsync()
    {
        if (_model is null || IsBisectBusy)
            return;

        IsBisectConfirmOpen = false;
        IsBisectBusy = true;
        ModsStatusIsError = false;
        ModsStatusMessage = L("Подготовка Mod Bisect и защитного снапшота...", "Starting Mod Bisect and creating safety snapshot...");
        try
        {
            ActiveBisectSession = await _modBisectService.StartAsync(_model);
            await RefreshFilesAsync();
            ModsStatusIsError = false;
            ModsStatusMessage = L(
                "Mod Bisect запущен: половина модов отключена. Запустите игру и проверьте проблему.",
                "Mod Bisect started: half of your mods were disabled. Launch the game and test.");
        }
        catch (Exception ex)
        {
            ModsStatusIsError = true;
            ModsStatusMessage = ex.Message;
        }
        finally
        {
            IsBisectBusy = false;
        }
    }

    [RelayCommand]
    private Task BisectReportCrashAsync() => ReportBisectStepAsync(issueReproduced: true);

    [RelayCommand]
    private Task BisectReportOkAsync() => ReportBisectStepAsync(issueReproduced: false);

    private async Task ReportBisectStepAsync(bool issueReproduced)
    {
        if (_model is null || IsBisectBusy || !IsBisectRunning)
            return;

        IsBisectBusy = true;
        try
        {
            ActiveBisectSession = await _modBisectService.ReportStepResultAsync(_model, issueReproduced);
            await RefreshFilesAsync();
        }
        catch (Exception ex)
        {
            ModsStatusIsError = true;
            ModsStatusMessage = L($"Ошибка шага Mod Bisect: {ex.Message}", $"Mod Bisect step failed: {ex.Message}");
        }
        finally
        {
            IsBisectBusy = false;
        }
    }

    [RelayCommand]
    private Task BisectFinishDisableCulpritAsync() => FinishBisectAsync(ModBisectFinishAction.KeepCulpritDisabled);

    [RelayCommand]
    private Task BisectFinishDeleteCulpritAsync() => FinishBisectAsync(ModBisectFinishAction.DeleteCulpritToRecycleBin);

    [RelayCommand]
    private Task BisectCancelRestoreAsync() => FinishBisectAsync(ModBisectFinishAction.CancelRestoreAll);

    private async Task FinishBisectAsync(ModBisectFinishAction action)
    {
        if (_model is null || IsBisectBusy)
            return;

        IsBisectBusy = true;
        ModsStatusIsError = false;
        try
        {
            var res = await _modBisectService.FinishAndRestoreAsync(_model, action);
            ActiveBisectSession = null;
            SyncFromModel();
            await _onLibraryChanged();
            await RefreshFilesAsync();

            ModsStatusIsError = false;
            ModsStatusMessage = action switch
            {
                ModBisectFinishAction.KeepCulpritDisabled => L(
                    $"Остальные моды восстановлены, проблемный мод отключён ({res.CulpritFileName}).",
                    $"Other mods restored; culprit disabled ({res.CulpritFileName})."),
                ModBisectFinishAction.DeleteCulpritToRecycleBin => L(
                    $"Остальные моды восстановлены, проблемный мод перемещён в корзину ({res.CulpritFileName}).",
                    $"Other mods restored; culprit moved to Recycle Bin ({res.CulpritFileName})."),
                _ => L(
                    "Mod Bisect завершён — сборка возвращена в исходное состояние.",
                    "Mod Bisect cancelled — instance restored to baseline.")
            };
        }
        catch (Exception ex)
        {
            ModsStatusIsError = true;
            ModsStatusMessage = L($"Ошибка завершения Mod Bisect: {ex.Message}", $"Failed to finish Mod Bisect: {ex.Message}");
        }
        finally
        {
            IsBisectBusy = false;
        }
    }

    [RelayCommand]
    private async Task BrowseJavaOverrideAsync()
    {
        var path = await _dialogService.PickExecutableFileAsync("Выберите javaw.exe для этой сборки");
        if (!string.IsNullOrWhiteSpace(path))
        {
            OverrideJava = true;
            OverrideJavaPath = path;
        }
    }

    [RelayCommand]
    private void ClearGroup() => EditGroup = null;

    [RelayCommand]
    private void OpenExportModal()
    {
        ExportStatusMessage = null;
        IsExportModalOpen = true;
    }

    [RelayCommand]
    private void CloseExportModal()
    {
        if (IsExporting) return;
        IsExportModalOpen = false;
    }

    [RelayCommand]
    private Task ExportInstanceAsMrpackAsync() => ExportInstanceInternalAsync(asMrpack: true);

    [RelayCommand]
    private Task ExportInstanceAsZipAsync() => ExportInstanceInternalAsync(asMrpack: false);

    private async Task ExportInstanceInternalAsync(bool asMrpack)
    {
        if (_model is null || IsExporting) return;

        var suggested = $"{_model.Name}.{(asMrpack ? "mrpack" : "zip")}";
        var dest = await _dialogService.SaveModpackArchiveAsync(
            asMrpack ? "Экспорт сборки в .mrpack (Modrinth)" : "Экспорт сборки в .zip",
            suggested,
            asMrpack);

        if (string.IsNullOrWhiteSpace(dest)) return;

        IsExporting = true;
        ExportStatusMessage = "Упаковка архива сборки...";
        try
        {
            var exportOpts = ExportAllMode
                ? InstanceExportOptions.All
                : new InstanceExportOptions(
                    IncludeMods: ExportIncludeMods,
                    IncludeConfigs: ExportIncludeConfigs,
                    IncludeResourcePacks: ExportIncludeResourcePacks,
                    IncludeShaderPacks: ExportIncludeShaderPacks,
                    IncludeWorlds: ExportIncludeWorlds,
                    IncludeOptions: ExportIncludeOptions,
                    IncludeServersDat: ExportIncludeServers,
                    IncludeScreenshots: ExportIncludeScreenshots);

            await _backupService.ExportInstanceAsync(_model.Id, dest, asMrpack, exportOpts);
            ExportStatusMessage = $"Экспорт завершён: {Path.GetFileName(dest)}";
        }
        catch (Exception ex)
        {
            ExportStatusMessage = $"Ошибка экспорта: {ex.Message}";
        }
        finally
        {
            IsExporting = false;
        }
    }

    private async Task RefreshWorldBackupsAsync()
    {
        if (_model is null) return;
        try
        {
            var list = await _backupService.ListWorldBackupsAsync(_model.Id);
            WorldBackups.Clear();
            foreach (var b in list)
                WorldBackups.Add(new WorldBackupRowViewModel(b.FileName, b.FullPath, b.WorldName, b.SizeBytes, b.CreatedAt));
        }
        catch
        {
            WorldBackups.Clear();
        }
    }

    [RelayCommand]
    private async Task CreateWorldBackupAsync(LocalContentFileItem world)
    {
        if (_model is null || IsWorldBackupBusy) return;
        IsWorldBackupBusy = true;
        WorldsStatusMessage = $"Создание бэкапа мира «{world.FileName}»...";
        try
        {
            var created = await _backupService.CreateWorldBackupAsync(_model.Id, world.FileName);
            await RefreshWorldBackupsAsync();
            WorldsStatusMessage = $"Бэкап создан: {created.FileName}";
        }
        catch (Exception ex)
        {
            WorldsStatusMessage = $"Ошибка бэкапа: {ex.Message}";
        }
        finally
        {
            IsWorldBackupBusy = false;
        }
    }

    [RelayCommand]
    private async Task RestoreWorldBackupAsync(WorldBackupRowViewModel backup)
    {
        if (_model is null || IsWorldBackupBusy) return;
        IsWorldBackupBusy = true;
        WorldsStatusMessage = $"Восстановление мира «{backup.WorldName}»...";
        try
        {
            await _backupService.RestoreWorldBackupAsync(_model.Id, backup.FullPath);
            await RefreshFilesAsync();
            WorldsStatusMessage = $"Мир «{backup.WorldName}» безопасно восстановлен из {backup.FileName}.";
        }
        catch (Exception ex)
        {
            WorldsStatusMessage = $"Ошибка восстановления: {ex.Message}";
        }
        finally
        {
            IsWorldBackupBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteWorldBackupAsync(WorldBackupRowViewModel backup)
    {
        if (_model is null || IsWorldBackupBusy) return;
        try
        {
            await _modManagementService.DeletePathAsync(backup.FullPath, moveToRecycleBin: true);
            await RefreshWorldBackupsAsync();
            WorldsStatusMessage = $"Бэкап «{backup.FileName}» перемещён в корзину.";
        }
        catch (Exception ex)
        {
            WorldsStatusMessage = $"Не удалось удалить бэкап: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenBackupsFolder()
    {
        if (_model is null) return;
        var dir = Path.Combine(_pathService.BackupsDirectory, _model.EffectiveFolderKey);
        _dialogService.OpenFolderInExplorer(dir);
    }

    [RelayCommand]
    private async Task SaveInstanceSettingsAsync()
    {
        if (_model is null) return;
        if (string.IsNullOrWhiteSpace(EditName))
        {
            SettingsStatusIsError = true;
            SettingsStatusMessage = "Название сборки не может быть пустым.";
            return;
        }

        if (EditLoaderType != ModLoaderType.Vanilla)
        {
            if (IsLoadingEditLoaderVersions)
            {
                SettingsStatusIsError = true;
                SettingsStatusMessage = "Дождитесь завершения проверки версий загрузчика.";
                return;
            }

            if (HasNoEditLoaderVersions || AvailableEditLoaderVersions.Count == 0 ||
                !ModLoaderCompatibility.IsPlausiblySupported(EditLoaderType, EditMinecraftVersion))
            {
                SettingsStatusIsError = true;
                SettingsStatusMessage = $"Загрузчик {EditLoaderType} не поддерживает Minecraft {EditMinecraftVersion}. Выберите совместимую версию или Vanilla.";
                return;
            }
        }

        var newName = EditName.Trim();
        var oldFolder = _model.EffectiveFolderKey;
        if (!string.Equals(_model.Name, newName, StringComparison.Ordinal))
        {
            _model.FolderName = _pathService.RenameInstanceFolder(oldFolder, newName);
        }

        _model.Name = newName;
        _model.GroupId = EditGroup?.Id;
        _model.MinecraftVersion = EditMinecraftVersion;
        _model.LoaderType = EditLoaderType;

        if (EditLoaderType == ModLoaderType.Vanilla)
        {
            _model.LoaderVersion = null;
        }
        else
        {
            var chosenLoaderVer = !string.IsNullOrWhiteSpace(SelectedEditLoaderVersionItem?.Version)
                ? SelectedEditLoaderVersionItem.Version
                : AvailableEditLoaderVersions.FirstOrDefault()?.Version;
            _model.LoaderVersion = chosenLoaderVer;
        }

        _model.IsPinned = EditIsPinned;
        _model.SyncSettingsEnabled = EditSyncEnabled;

        _model.Overrides.AllocatedRamMb = OverrideRam ? OverrideRamMb : null;
        _model.Overrides.JavaExecutablePath = OverrideJava && !string.IsNullOrWhiteSpace(OverrideJavaPath) ? OverrideJavaPath.Trim() : null;
        _model.Overrides.AdditionalJvmArgs = string.IsNullOrWhiteSpace(OverrideJvmArgs) ? null : OverrideJvmArgs.Trim();
        _model.Overrides.WindowWidth = int.TryParse(OverrideWidthText, out var w) && w >= 640 ? w : null;
        _model.Overrides.WindowHeight = int.TryParse(OverrideHeightText, out var h) && h >= 480 ? h : null;
        _model.Overrides.PreLaunchCommand = string.IsNullOrWhiteSpace(PreLaunchCommand) ? null : PreLaunchCommand.Trim();
        _model.Overrides.PostExitCommand = string.IsNullOrWhiteSpace(PostExitCommand) ? null : PostExitCommand.Trim();

        await _instanceRepository.UpsertInstanceAsync(_model);
        await _manifestService.SaveAsync(_model);
        SyncFromModel();
        await _onLibraryChanged();
        SettingsStatusIsError = false;
        SettingsStatusMessage = "Настройки сборки сохранены.";
    }

    private void ApplyModFilter()
    {
        IEnumerable<InstalledModRowViewModel> q = _allMods;
        if (ModFilterMode == 1) q = q.Where(m => m.IsEnabled);
        else if (ModFilterMode == 2) q = q.Where(m => !m.IsEnabled);

        if (!string.IsNullOrWhiteSpace(ModSearchQuery))
        {
            var term = ModSearchQuery.Trim();
            q = q.Where(m =>
                m.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                m.FileName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (m.ModId?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        FilteredMods.Clear();
        foreach (var item in q)
            FilteredMods.Add(item);

        RecalculateModSelection();
        OnPropertyChanged(nameof(ModsSelectionSummary));
    }

    private static List<LocalContentFileItem> ScanFilesAndFolders(string dir, string[] extensions)
    {
        if (!Directory.Exists(dir)) return [];

        var list = Directory.EnumerateFiles(dir)
            .Where(f => extensions.Any(ext => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            .Select(f =>
            {
                var info = new FileInfo(f);
                var enabled = !f.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                return new LocalContentFileItem(f, info.Name, info.Length, enabled, info.LastWriteTimeUtc);
            })
            .ToList();

        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var di = new DirectoryInfo(sub);
            list.Add(new LocalContentFileItem(sub, di.Name, 0, true, di.LastWriteTimeUtc));
        }

        return list.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<LocalContentFileItem> ScanDirectories(string dir)
    {
        if (!Directory.Exists(dir)) return [];

        return Directory.EnumerateDirectories(dir)
            .Select(d =>
            {
                var info = new DirectoryInfo(d);
                return new LocalContentFileItem(d, info.Name, 0, true, info.LastWriteTimeUtc);
            })
            .OrderByDescending(x => x.ModifiedAt)
            .ToList();
    }

    private static void LoadCollection(ObservableCollection<LocalContentFileItem> target, List<LocalContentFileItem> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }
}
