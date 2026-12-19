using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Rendering;
using Wyden.UI.Services;

namespace Wyden.UI.ViewModels;

public sealed partial class LocalContentFileItem : ViewModelBase
{
    public LocalContentFileItem(string fullPath, string fileName, long sizeBytes, bool isEnabled, DateTimeOffset modifiedAt, string? iconUrl = null)
    {
        FullPath = fullPath;
        _fileName = fileName;
        SizeBytes = sizeBytes;
        _isEnabled = isEnabled;
        ModifiedAt = modifiedAt;
        IconUrl = iconUrl;
    }

    public string FullPath { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string _fileName;

    public long SizeBytes { get; }
    public DateTimeOffset ModifiedAt { get; }
    public string? IconUrl { get; set; }

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private Bitmap? _iconBitmap;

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
            ? $"{SizeBytes / (1024.0 * 1024.0):0.0} МБ"
            : $"{Math.Max(1, SizeBytes / 1024)} КБ";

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

public sealed class ModVersionSwitchOptionViewModel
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

    public string SizeLabel => Version.FileSize >= 1024 * 1024
        ? $"{Version.FileSize / (1024.0 * 1024.0):0.0} МБ"
        : $"{Math.Max(1, Version.FileSize / 1024)} КБ";
}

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

/// <summary>
/// Полноценный экран управления и настройки конкретной сборки:
/// вкладки Моды (мультивыбор, импорт .jar, безопасное удаление с проверкой зависимостей),
/// Ресурспаки, Шейдеры, Миры, Логи и индивидуальные Настройки сборки (с реальными версиями загрузчиков).
/// </summary>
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
    private readonly IconEditorViewModel _iconEditor;
    private readonly Action _onGoBack;
    private readonly Action<Instance> _onPlayInstance;
    private readonly Action<Instance, ModContentType> _onOpenCatalogForInstance;
    private readonly Action<string> _onAnalyzeCrash;
    private readonly Func<Task> _onLibraryChanged;

    private Instance? _model;
    private Dictionary<string, string?> _lastDbIconByFile = new(StringComparer.OrdinalIgnoreCase);
    private List<InstalledModRowViewModel> _allMods = [];
    private List<ModUpdateCandidate> _availableModUpdates = [];
    private List<InstalledModEntry> _pendingDeleteMods = [];
    private LocalContentFileItem? _pendingDeleteContentItem;
    private bool _suppressSelectionCallbacks;
    private bool _suppressLoaderReload;
    private bool _mojangVersionsLoaded;
    private CancellationTokenSource? _editLoaderVersionsCts;
    private CancellationTokenSource? _iconLoadCts;
    private CancellationTokenSource? _modVersionLoadCts;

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
        IconEditorViewModel iconEditor,
        Action onGoBack,
        Action<Instance> onPlayInstance,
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
        _iconEditor = iconEditor;
        _onGoBack = onGoBack;
        _onPlayInstance = onPlayInstance;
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
    public ObservableCollection<InstanceGroup> AvailableGroups { get; } = [];
    public ObservableCollection<string> AvailableMinecraftVersions { get; } = [];
    public ObservableCollection<ModLoaderVersionInfo> AvailableEditLoaderVersions { get; } = [];

    // Delete confirmation modal lists
    public ObservableCollection<string> PendingDeleteModNames { get; } = [];
    public ObservableCollection<ModDependencyWarningRow> ReverseDependencyWarnings { get; } = [];

    public IReadOnlyList<ModLoaderType> AvailableLoaders { get; } =
        [ModLoaderType.Vanilla, ModLoaderType.Fabric, ModLoaderType.Forge, ModLoaderType.NeoForge];

    // Active content tab: 0=Mods, 1=ResourcePacks, 2=Shaders, 3=Worlds, 4=Logs, 6=DataPacks (5 is reserved sentinel for Settings popup)
    [ObservableProperty] private int _activeTabIndex;
    public bool IsTabMods => ActiveTabIndex == 0;
    public bool IsTabResourcePacks => ActiveTabIndex == 1;
    public bool IsTabShaders => ActiveTabIndex == 2;
    public bool IsTabWorlds => ActiveTabIndex == 3;
    public bool IsTabLogs => ActiveTabIndex == 4;
    public bool IsTabDataPacks => ActiveTabIndex == 6;

    [ObservableProperty] private DatapackTargetOption? _selectedDatapackTarget;
    [ObservableProperty] private string? _datapacksStatusMessage;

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
    [ObservableProperty] private bool _isInstanceSettingsModalOpen;
    [ObservableProperty] private int _settingsTabIndex; // 0=General, 1=Java/RAM, 2=Export & Actions
    [ObservableProperty] private bool _isExportModalOpen;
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

    [RelayCommand]
    private void ApplyRamPreset(string mbStr)
    {
        if (int.TryParse(mbStr, out var mb))
        {
            OverrideRam = true;
            OverrideRamMb = Math.Clamp(mb, 1024, 16384);
        }
    }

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
    [ObservableProperty] private bool _isModDeleteModalOpen;
    [ObservableProperty] private bool _moveDeletedModsToRecycleBin = true;
    [ObservableProperty] private string? _modDeleteError;
    [ObservableProperty] private bool _isDeletingGeneralContent;

    // Delete Instance Confirmation Modal (from Instance Settings)
    [ObservableProperty] private bool _isDeleteInstanceConfirmOpen;
    [ObservableProperty] private bool _deleteInstanceMoveFolderToRecycleBin = true;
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
        ActiveTabIndex = openSettingsPopup ? 0 : (initialTab == 6 ? 6 : Math.Clamp(initialTab, 0, 4));
        SettingsStatusMessage = null;
        ModsStatusMessage = null;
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

    private void SyncFromModel()
    {
        if (_model is null) return;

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
        OverrideRamMb = _model.Overrides.AllocatedRamMb ?? 4096;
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
            ActiveTabIndex = idx == 6 ? 6 : Math.Clamp(idx, 0, 4);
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

    [RelayCommand]
    private void Play()
    {
        if (_model is not null)
            _onPlayInstance(_model);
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
        DeleteInstanceMoveFolderToRecycleBin = true;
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
            if (DeleteInstanceMoveFolderToRecycleBin)
            {
                var instanceDir = _pathService.GetInstanceDirectory(_model.EffectiveFolderKey);
                if (Directory.Exists(instanceDir))
                    await _modManagementService.DeletePathAsync(instanceDir, moveToRecycleBin: true);
            }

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

        var dbAll = await _modRepository.GetByInstanceAsync(_model.Id);
        var dbIconByFile = dbAll
            .Where(m => !string.IsNullOrWhiteSpace(m.IconUrl))
            .GroupBy(m => m.FileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().IconUrl, StringComparer.OrdinalIgnoreCase);
        _lastDbIconByFile = dbIconByFile;

        var rps = ScanFilesAndFolders(Path.Combine(gameDir, "resourcepacks"), [".zip"]);
        foreach (var rp in rps)
            if (dbIconByFile.TryGetValue(rp.FileName, out var url)) rp.IconUrl = url;
        LoadCollection(ResourcePacks, rps);

        var shaders = ScanFilesAndFolders(Path.Combine(gameDir, "shaderpacks"), [".zip"]);
        foreach (var sh in shaders)
            if (dbIconByFile.TryGetValue(sh.FileName, out var url)) sh.IconUrl = url;
        LoadCollection(ShaderPacks, shaders);

        LoadCollection(Worlds, ScanDirectories(Path.Combine(gameDir, "saves")));
        RebuildDatapackTargets(gameDir);
        await RefreshWorldBackupsAsync();

        _ = LoadContentIconsAsync(_allMods.ToList(), rps, shaders.Concat(DataPacks).ToList());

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
            DataPacks.Clear();
            return;
        }

        var gameDir = _pathService.GetInstanceGameDirectory(_model.EffectiveFolderKey);
        var dir = Path.Combine(gameDir, SelectedDatapackTarget.RelativeSubDir);
        var packs = ScanFilesAndFolders(dir, [".zip", ".zip.disabled"]);
        foreach (var dp in packs)
        {
            var lookupName = dp.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                ? dp.FileName[..^9]
                : dp.FileName;
            if (_lastDbIconByFile.TryGetValue(lookupName, out var url) || _lastDbIconByFile.TryGetValue(dp.FileName, out url))
                dp.IconUrl = url;
        }

        LoadCollection(DataPacks, packs);
        _ = LoadContentIconsAsync([], [], packs);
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

        try
        {
            var tasks = new List<Task>();

            foreach (var mod in mods.Where(m => !string.IsNullOrWhiteSpace(m.Entry.IconUrl)))
            {
                tasks.Add(Task.Run(async () =>
                {
                    var path = await _catalogService.GetCachedContentIconPathAsync(mod.Entry.IconUrl, mod.Entry.ProjectId ?? mod.FileName, cts.Token);
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || cts.IsCancellationRequested) return;
                    try
                    {
                        await using var fs = File.OpenRead(path);
                        var bmp = Bitmap.DecodeToWidth(fs, 64);
                        Dispatcher.UIThread.Post(() => mod.IconBitmap = bmp);
                    }
                    catch { /* ignore */ }
                }, cts.Token));
            }

            foreach (var item in rps.Concat(shaders).Where(x => !string.IsNullOrWhiteSpace(x.IconUrl)))
            {
                tasks.Add(Task.Run(async () =>
                {
                    var path = await _catalogService.GetCachedContentIconPathAsync(item.IconUrl, item.FileName, cts.Token);
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || cts.IsCancellationRequested) return;
                    try
                    {
                        await using var fs = File.OpenRead(path);
                        var bmp = Bitmap.DecodeToWidth(fs, 64);
                        Dispatcher.UIThread.Post(() => item.IconBitmap = bmp);
                    }
                    catch { /* ignore */ }
                }, cts.Token));
            }

            await Task.WhenAll(tasks);
        }
        catch
        {
            // Ignore cancellation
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

            // Reload DB-enriched icon URLs and apply update badges cleanly
            var refreshedMods = await _modManagementService.ScanInstanceModsAsync(targetInstance);
            var updateLookup = _availableModUpdates.ToDictionary(u => u.InstalledFileName, StringComparer.OrdinalIgnoreCase);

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

    [ObservableProperty] private bool _isModVersionModalOpen;
    [ObservableProperty] private InstalledModRowViewModel? _versionSwitchMod;
    [ObservableProperty] private bool _isLoadingModVersions;
    [ObservableProperty] private bool _isApplyingModVersion;
    [ObservableProperty] private bool _showAllMcVersionsForMod;
    [ObservableProperty] private string? _modVersionModalError;

    public string ModVersionModalTitle => VersionSwitchMod is null
        ? string.Empty
        : VersionSwitchMod.DisplayName;

    public string ModVersionModalSubtitle => VersionSwitchMod is null || _model is null
        ? string.Empty
        : $"{_model.MinecraftVersion} · {_model.LoaderType}{(string.IsNullOrWhiteSpace(VersionSwitchMod.PlatformTag) ? string.Empty : $" · {VersionSwitchMod.PlatformTag}")}";

    partial void OnVersionSwitchModChanged(InstalledModRowViewModel? value)
    {
        OnPropertyChanged(nameof(ModVersionModalTitle));
        OnPropertyChanged(nameof(ModVersionModalSubtitle));
    }

    partial void OnShowAllMcVersionsForModChanged(bool value)
    {
        if (IsModVersionModalOpen && VersionSwitchMod is not null)
            _ = LoadModSwitchVersionsAsync(VersionSwitchMod);
    }

    [RelayCommand]
    private async Task OpenModVersionSwitcherAsync(InstalledModRowViewModel mod)
    {
        if (_model is null || IsUpdatingMods)
            return;

        VersionSwitchMod = mod;
        ModVersionModalError = null;
        ModVersionOptions.Clear();
        ShowAllMcVersionsForMod = false;
        IsModVersionModalOpen = true;

        await LoadModSwitchVersionsAsync(mod);
    }

    [RelayCommand]
    private void CloseModVersionModal()
    {
        _modVersionLoadCts?.Cancel();
        IsModVersionModalOpen = false;
        VersionSwitchMod = null;
        ModVersionModalError = null;
        ModVersionOptions.Clear();
    }

    private async Task LoadModSwitchVersionsAsync(InstalledModRowViewModel mod)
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
            var entry = mod.Entry;
            var platform = entry.Platform;
            var projectId = entry.ProjectId;
            var currentVersionId = entry.VersionId;

            // If mod was added manually without catalog metadata yet, identify it once via SHA-512 / MurmurHash2
            if (string.IsNullOrWhiteSpace(projectId) || platform == ModPlatform.Local)
            {
                await _catalogService.CheckUpdatesAndEnrichIconsAsync(_model, cts.Token);
                var dbMods = await _modRepository.GetByInstanceAsync(_model.Id, cts.Token);
                var baseName = entry.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                    ? entry.FileName[..^9]
                    : entry.FileName;
                var matched = dbMods.FirstOrDefault(m =>
                    string.Equals(m.FileName, entry.FileName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(
                        m.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? m.FileName[..^9] : m.FileName,
                        baseName,
                        StringComparison.OrdinalIgnoreCase));

                if (matched is not null && !string.IsNullOrWhiteSpace(matched.ProjectId) && matched.Platform != ModPlatform.Local)
                {
                    platform = matched.Platform;
                    projectId = matched.ProjectId;
                    currentVersionId = matched.VersionId;
                    mod.UpdateEntry(entry with
                    {
                        Platform = matched.Platform,
                        ProjectId = matched.ProjectId,
                        VersionId = matched.VersionId,
                        IconUrl = matched.IconUrl ?? entry.IconUrl
                    });
                    OnPropertyChanged(nameof(ModVersionModalSubtitle));
                }
            }

            if (string.IsNullOrWhiteSpace(projectId) || platform == ModPlatform.Local)
            {
                ModVersionModalError = "Этот мод не найден на Modrinth или CurseForge — смена версии доступна для модов из каталога.";
                return;
            }

            var mcFilter = ShowAllMcVersionsForMod ? null : _model.MinecraftVersion;
            var loaderFilter = _model.LoaderType == ModLoaderType.Vanilla ? (ModLoaderType?)null : _model.LoaderType;
            var versions = await _catalogService.GetVersionsAsync(
                platform,
                projectId,
                mcFilter,
                loaderFilter,
                ModContentType.Mod,
                cts.Token);

            if (cts.IsCancellationRequested)
                return;

            var currentBaseFile = entry.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                ? entry.FileName[..^9]
                : entry.FileName;

            foreach (var v in versions.Take(40))
            {
                var isCurrent =
                    (!string.IsNullOrWhiteSpace(currentVersionId) && string.Equals(v.VersionId, currentVersionId, StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(v.FileName, currentBaseFile, StringComparison.OrdinalIgnoreCase);
                ModVersionOptions.Add(new ModVersionSwitchOptionViewModel(v, isCurrent));
            }

            if (ModVersionOptions.Count == 0)
            {
                ModVersionModalError = ShowAllMcVersionsForMod
                    ? "Не найдено доступных версий для этого загрузчика."
                    : $"Нет других версий для Minecraft {_model.MinecraftVersion} ({_model.LoaderType}). Включите «Все версии MC» выше, чтобы увидеть все релизы.";
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer modal action
        }
        catch (Exception ex)
        {
            ModVersionModalError = $"Не удалось загрузить список версий: {ex.Message}";
        }
        finally
        {
            IsLoadingModVersions = false;
        }
    }

    [RelayCommand]
    private async Task ApplyModVersionSwitchAsync(ModVersionSwitchOptionViewModel option)
    {
        if (_model is null || VersionSwitchMod is null || IsApplyingModVersion || option.IsCurrent)
            return;

        if (option.IsBlockedDistribution)
        {
            if (!string.IsNullOrWhiteSpace(option.Version.ManualDownloadPageUrl))
                _dialogService.OpenUrlInBrowser(option.Version.ManualDownloadPageUrl);
            ModVersionModalError = "Автор запретил прямую загрузку этой версии через API CurseForge — открыта страница файла в браузере.";
            return;
        }

        var mod = VersionSwitchMod;
        var entry = mod.Entry;
        if (string.IsNullOrWhiteSpace(entry.ProjectId) || entry.Platform == ModPlatform.Local)
            return;

        IsApplyingModVersion = true;
        ModVersionModalError = null;

        try
        {
            var candidate = new ModUpdateCandidate(
                entry.Platform,
                entry.FileName,
                entry.FullPath,
                entry.ProjectId,
                entry.DisplayName,
                entry.VersionNumber,
                option.Version,
                entry.IconUrl);

            var progress = new Progress<string>(msg => ModsStatusMessage = msg);
            await _catalogService.ApplyUpdatesAsync(_model, [candidate], progress);

            _availableModUpdates.RemoveAll(u => string.Equals(u.InstalledFileName, entry.FileName, StringComparison.OrdinalIgnoreCase));
            AvailableUpdatesCount = _availableModUpdates.Count;

            IsModVersionModalOpen = false;
            VersionSwitchMod = null;
            ModsStatusIsError = false;
            ModsStatusMessage = $"Версия «{entry.DisplayName}» изменена на {option.Version.VersionNumber}.";
            await RefreshFilesAsync();
        }
        catch (Exception ex)
        {
            ModVersionModalError = $"Ошибка смены версии: {ex.Message}";
        }
        finally
        {
            IsApplyingModVersion = false;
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
        MoveDeletedModsToRecycleBin = true;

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
        MoveDeletedModsToRecycleBin = true;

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

    // --- Per-Instance Settings Commands ---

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
