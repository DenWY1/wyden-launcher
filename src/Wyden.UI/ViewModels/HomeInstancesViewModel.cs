using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Helpers;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Rendering;
using Wyden.UI.Services;

namespace Wyden.UI.ViewModels;

public sealed partial class FilterChipViewModel : ViewModelBase
{
    public FilterChipViewModel(string key, string label, bool isSelected = false)
    {
        Key = key;
        Label = label;
        _isSelected = isSelected;
    }

    public string Key { get; }
    public string Label { get; }

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class VersionOptionItem : ViewModelBase
{
    private readonly string? _badgeKey;

    public VersionOptionItem(string version, string? badge, bool isSelected)
    {
        Version = version;
        _badgeKey = badge;
        _isSelected = isSelected;
    }

    public string Version { get; }

    public string? Badge => _badgeKey switch
    {
        "Latest" => L("Последняя", "Latest"),
        "Popular" => L("Популярная", "Popular"),
        "Classic" => L("Классика", "Classic"),
        "Beta" => L("Бета", "Beta"),
        "Alpha" => L("Альфа", "Alpha"),
        _ => _badgeKey
    };

    public bool HasBadge => !string.IsNullOrWhiteSpace(_badgeKey);

    public void RefreshLocalization() => OnPropertyChanged(nameof(Badge));

    [ObservableProperty]
    private bool _isSelected;
}

public sealed class ManagedGroupRowViewModel : ViewModelBase
{
    public ManagedGroupRowViewModel(InstanceGroup group, int instanceCount)
    {
        Group = group;
        InstanceCount = instanceCount;
    }

    public InstanceGroup Group { get; }
    public string Id => Group.Id;
    public string Name => Group.Name;
    public int InstanceCount { get; }
    public string CountLabel => L($"Сборок: {InstanceCount}", $"Instances: {InstanceCount}");

    public void RefreshLocalization() => OnPropertyChanged(nameof(CountLabel));
}

public sealed partial class HomeInstancesViewModel : ViewModelBase
{
    private const string FilterAllKey = "__all__";
    private const string FilterPinnedKey = "__pinned__";

    private readonly IInstanceRepository _instanceRepository;
    private readonly ISettingsStore _settingsStore;
    private readonly IPathService _pathService;
    private readonly IPlatformDialogService _dialogService;
    private readonly IMinecraftVersionCatalog _versionCatalog;
    private readonly IModLoaderService _modLoaderService;
    private readonly IModManagementService _modManagementService;
    private readonly IInstanceManifestService _manifestService;
    private readonly IInstanceImporter _instanceImporter;
    private readonly IconEditorViewModel _iconEditor;
    private readonly Action<InstanceCardViewModel> _onSelectInstance;
    private readonly Action<InstanceCardViewModel> _onLaunchInstance;
    private readonly Action<InstanceCardViewModel, int> _onOpenInstanceDetail;
    private readonly Func<Task> _onLibraryChanged;

    private List<InstanceCardViewModel> _allCards = [];
    private List<InstanceGroup> _groups = [];
    private bool _isInitializingViewOptions;
    private bool _suppressFilterRebuild;
    private bool _mojangVersionsLoaded;
    private CancellationTokenSource? _loaderVersionsCts;
    private readonly Dictionary<ModLoaderType, IReadOnlySet<string>> _supportedMcByLoader = new();
    private readonly HashSet<ModLoaderType> _loadingSupportedMcLoaders = [];

    private (string Version, string? Badge)[] _releaseVersions =
    [
        ("1.21.4", "Latest"),
        ("1.21.3", null),
        ("1.21.1", "Popular"),
        ("1.20.6", null),
        ("1.20.4", null),
        ("1.20.1", "Popular"),
        ("1.19.4", null),
        ("1.19.2", null),
        ("1.18.2", null),
        ("1.16.5", "Classic")
    ];

    private (string Version, string? Badge)[] _snapshotVersions =
    [
        ("25w06a", "Latest"),
        ("25w05a", null),
        ("24w45a", null),
        ("1.21.4-rc3", "RC")
    ];

    private (string Version, string? Badge)[] _oldVersions =
    [
        ("1.12.2", "Classic"),
        ("1.8.9", "PvP"),
        ("1.7.10", null),
        ("1.6.4", null),
        ("b1.7.3", "Beta")
    ];

    public HomeInstancesViewModel(
        IInstanceRepository instanceRepository,
        ISettingsStore settingsStore,
        IPathService pathService,
        IPlatformDialogService dialogService,
        IMinecraftVersionCatalog versionCatalog,
        IModLoaderService modLoaderService,
        IModManagementService modManagementService,
        IInstanceManifestService manifestService,
        IInstanceImporter instanceImporter,
        IconEditorViewModel iconEditor,
        Action<InstanceCardViewModel> onSelectInstance,
        Action<InstanceCardViewModel> onLaunchInstance,
        Action<InstanceCardViewModel, int> onOpenInstanceDetail,
        Func<Task> onLibraryChanged)
    {
        _instanceRepository = instanceRepository;
        _settingsStore = settingsStore;
        _pathService = pathService;
        _dialogService = dialogService;
        _versionCatalog = versionCatalog;
        _modLoaderService = modLoaderService;
        _modManagementService = modManagementService;
        _manifestService = manifestService;
        _instanceImporter = instanceImporter;
        _iconEditor = iconEditor;
        _onSelectInstance = onSelectInstance;
        _onLaunchInstance = onLaunchInstance;
        _onOpenInstanceDetail = onOpenInstanceDetail;
        _onLibraryChanged = onLibraryChanged;

        EmblemVanilla = IsometricVoxelIconEngine.GetLoaderEmblem(ModLoaderType.Vanilla);
        EmblemFabric = IsometricVoxelIconEngine.GetLoaderEmblem(ModLoaderType.Fabric);
        EmblemQuilt = IsometricVoxelIconEngine.GetLoaderEmblem(ModLoaderType.Quilt);
        EmblemForge = IsometricVoxelIconEngine.GetLoaderEmblem(ModLoaderType.Forge);
        EmblemNeoForge = IsometricVoxelIconEngine.GetLoaderEmblem(ModLoaderType.NeoForge);

        _newInstanceIconPath = IsometricVoxelIconEngine.GetDefaultKeyForLoader(ModLoaderType.Fabric);
        _newInstanceIconPreview = IsometricVoxelIconEngine.ResolveIcon(_newInstanceIconPath, ModLoaderType.Fabric);
        _newInstanceLoaderEmblem = EmblemFabric;
        RefreshVersionList();
    }

    public IconEditorViewModel IconEditor => _iconEditor;
    public IImage EmblemVanilla { get; }
    public IImage EmblemFabric { get; }
    public IImage EmblemQuilt { get; }
    public IImage EmblemForge { get; }
    public IImage EmblemNeoForge { get; }

    public ObservableCollection<InstanceCardViewModel> FilteredInstances { get; } = [];
    public ObservableCollection<FilterChipViewModel> FilterChips { get; } = [];
    public ObservableCollection<InstanceGroup> AvailableGroups { get; } = [];
    public ObservableCollection<ManagedGroupRowViewModel> ManagedGroups { get; } = [];
    public ObservableCollection<VersionOptionItem> FilteredVersionItems { get; } = [];
    public ObservableCollection<ModLoaderVersionInfo> AvailableLoaderVersions { get; } = [];
    public ObservableCollection<DetectedExternalInstance> DetectedExternalInstances { get; } = [];

    // Import Wizard modal state
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveImportModal))] private bool _isImportModalOpen;
    public HomeInstancesViewModel? ActiveImportModal => IsImportModalOpen ? this : null;
    [ObservableProperty] private bool _isScanningLaunchers;
    [ObservableProperty] private bool _isImportingInstance;
    [ObservableProperty] private double _importProgressPercent;
    [ObservableProperty] private string? _importStatusMessage;
    [ObservableProperty] private bool _isImportStatusError;
    [ObservableProperty] private string? _libraryNotificationMessage;

    public bool IsImportSuccess => !IsImportStatusError && !IsImportingInstance && !string.IsNullOrWhiteSpace(ImportStatusMessage);

    partial void OnIsImportingInstanceChanged(bool value) => OnPropertyChanged(nameof(IsImportSuccess));

    partial void OnIsImportStatusErrorChanged(bool value) => OnPropertyChanged(nameof(IsImportSuccess));

    partial void OnImportStatusMessageChanged(string? value)
    {
        OnPropertyChanged(nameof(IsImportSuccess));
        if (!string.IsNullOrWhiteSpace(value) && !IsImportStatusError && !IsImportingInstance)
            ScheduleAutoClear("import-status", () => ImportStatusMessage = null, 6000);
        else
            CancelAutoClear("import-status");
    }

    partial void OnLibraryNotificationMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("library-notification", () => LibraryNotificationMessage = null, 6500);
        else
            CancelAutoClear("library-notification");
    }

    [RelayCommand]
    private void DismissLibraryNotification() => LibraryNotificationMessage = null;

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _activeFilterKey = FilterAllKey;
    [ObservableProperty] private InstanceViewMode _viewMode = InstanceViewMode.CompactGrid;
    [ObservableProperty] private int _sortModeIndex;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _visibleCount;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private bool _isLibraryCompletelyEmpty;
    [ObservableProperty] private bool _isFilterEmpty;

    // Create instance modal state
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveCreateModal))] private bool _isCreateModalOpen;
    public HomeInstancesViewModel? ActiveCreateModal => IsCreateModalOpen ? this : null;
    [ObservableProperty] private string _newInstanceName = string.Empty;
    [ObservableProperty] private string _versionSearchQuery = string.Empty;
    [ObservableProperty] private int _versionChannelIndex; // 0=Release, 1=Snapshot, 2=Old
    [ObservableProperty] private string _newInstanceVersion = "1.21.4";
    [ObservableProperty] private ModLoaderType _newInstanceLoader = ModLoaderType.Fabric;
    [ObservableProperty] private int _loaderVersionModeIndex; // 0=Latest, 1=Stable, 2=Custom
    [ObservableProperty] private string _customLoaderVersion = string.Empty;
    [ObservableProperty] private ModLoaderVersionInfo? _selectedLoaderVersionItem;
    [ObservableProperty] private bool _isLoadingLoaderVersions;
    [ObservableProperty] private string _resolvedLoaderVersionBadge = string.Empty;
    [ObservableProperty] private bool _hasNoLoaderVersionsForMc;
    public int MaxAllocatableRamMb => SystemMemoryHelper.MaxAllocatableRamMb;
    private bool _isResettingCreateRam;

    [ObservableProperty] private int _newInstanceRamMb = SystemMemoryHelper.RecommendedDefaultRamMb;
    [ObservableProperty] private bool _useCustomRamOnCreate;
    [ObservableProperty] private bool _newInstanceSyncEnabled = true;
    [ObservableProperty] private InstanceGroup? _newInstanceGroup;
    [ObservableProperty] private bool _isInlineGroupCreateOpen;
    [ObservableProperty] private string _inlineNewGroupName = string.Empty;
    [ObservableProperty] private string? _inlineGroupError;
    [ObservableProperty] private string _newInstanceIconPath;
    [ObservableProperty] private IImage _newInstanceIconPreview;
    [ObservableProperty] private IImage _newInstanceLoaderEmblem;
    [ObservableProperty] private string? _createError;

    // Delete Confirmation Modal
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveDeleteConfirmModal))] private bool _isDeleteConfirmOpen;
    public HomeInstancesViewModel? ActiveDeleteConfirmModal => IsDeleteConfirmOpen ? this : null;
    [ObservableProperty] private InstanceCardViewModel? _pendingDeleteInstance;
    [ObservableProperty] private bool _deleteMoveFolderToRecycleBin;
    [ObservableProperty] private string? _deleteInstanceError;

    // Group Manager Modal
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveGroupManagerModal))] private bool _isGroupManagerOpen;
    public HomeInstancesViewModel? ActiveGroupManagerModal => IsGroupManagerOpen ? this : null;
    [ObservableProperty] private string _newGroupName = string.Empty;
    [ObservableProperty] private string? _groupError;

    private static readonly IReadOnlyList<InstanceCardViewModel> EmptyInstanceList = [];

    public bool IsGridMode => ViewMode == InstanceViewMode.Grid;
    public bool IsCompactGridMode => ViewMode == InstanceViewMode.CompactGrid;
    public bool IsListMode => ViewMode == InstanceViewMode.List;

    public IEnumerable<InstanceCardViewModel> CompactGridInstances => IsCompactGridMode ? FilteredInstances : EmptyInstanceList;
    public IEnumerable<InstanceCardViewModel> LargeGridInstances => IsGridMode ? FilteredInstances : EmptyInstanceList;
    public IEnumerable<InstanceCardViewModel> ListInstances => IsListMode ? FilteredInstances : EmptyInstanceList;

    public bool IsNewVanilla => NewInstanceLoader == ModLoaderType.Vanilla;
    public bool IsNewFabric => NewInstanceLoader == ModLoaderType.Fabric;
    public bool IsNewQuilt => NewInstanceLoader == ModLoaderType.Quilt;
    public bool IsNewForge => NewInstanceLoader == ModLoaderType.Forge;
    public bool IsNewNeoForge => NewInstanceLoader == ModLoaderType.NeoForge;
    public bool ShowLoaderVersionPicker => NewInstanceLoader != ModLoaderType.Vanilla;

    public bool IsChannelRelease => VersionChannelIndex == 0;
    public bool IsChannelSnapshot => VersionChannelIndex == 1;
    public bool IsChannelOld => VersionChannelIndex == 2;

    public bool IsLoaderVerLatest => LoaderVersionModeIndex == 0;
    public bool IsLoaderVerStable => LoaderVersionModeIndex == 1;
    public bool IsLoaderVerCustom => LoaderVersionModeIndex == 2;
    public bool HasNoCompatibleVersionsInChannel => FilteredVersionItems.Count == 0;

    public bool CanCreateInstance =>
        !string.IsNullOrWhiteSpace(NewInstanceVersion) &&
        FilteredVersionItems.Any(v => string.Equals(v.Version, NewInstanceVersion, StringComparison.OrdinalIgnoreCase)) &&
        (NewInstanceLoader == ModLoaderType.Vanilla ||
         (!IsLoadingLoaderVersions && !HasNoLoaderVersionsForMc && AvailableLoaderVersions.Count > 0));

    public string NewInstanceRamDisplay =>
        UseCustomRamOnCreate
            ? L($"{NewInstanceRamMb} МБ ({NewInstanceRamMb / 1024.0:0.#} ГБ)", $"{NewInstanceRamMb} MB ({NewInstanceRamMb / 1024.0:0.#} GB)")
            : L($"По умолчанию ({_settingsStore.Current.DefaultRamMb} МБ)", $"Default ({_settingsStore.Current.DefaultRamMb} MB)");

    public string NewInstanceSuggestedName => $"{NewInstanceLoader} {NewInstanceVersion}";

    public string NewInstanceLiveSummary
    {
        get
        {
            var ram = UseCustomRamOnCreate
                ? L($"{NewInstanceRamMb / 1024.0:0.#} ГБ ОЗУ", $"{NewInstanceRamMb / 1024.0:0.#} GB RAM")
                : L($"{_settingsStore.Current.DefaultRamMb / 1024.0:0.#} ГБ ОЗУ (авто)", $"{_settingsStore.Current.DefaultRamMb / 1024.0:0.#} GB RAM (auto)");
            return $"{NewInstanceLoader}  ·  Minecraft {NewInstanceVersion}  ·  {ram}";
        }
    }

    private static string? LocalizeLoaderBadge(string? badge) => badge switch
    {
        "Latest" or "Последняя" => L("Последняя", "Latest"),
        "Stable" or "Стабильная" => L("Стабильная", "Stable"),
        "Recommended" or "Рекомендуемая" => L("Рекомендуемая", "Recommended"),
        _ => badge
    };

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(NewInstanceRamDisplay));
        OnPropertyChanged(nameof(NewInstanceLiveSummary));
        foreach (var item in FilteredVersionItems)
            item.RefreshLocalization();
        foreach (var group in ManagedGroups)
            group.RefreshLocalization();

        if (AvailableLoaderVersions.Count > 0)
        {
            var selectedVer = SelectedLoaderVersionItem?.Version;
            var updated = AvailableLoaderVersions
                .Select(v => v with { Badge = LocalizeLoaderBadge(v.Badge) })
                .ToList();
            AvailableLoaderVersions.Clear();
            foreach (var v in updated)
                AvailableLoaderVersions.Add(v);
            SelectedLoaderVersionItem = AvailableLoaderVersions.FirstOrDefault(v => v.Version == selectedVer)
                ?? AvailableLoaderVersions.FirstOrDefault();
        }
    }

    public bool HasCustomGroups => ManagedGroups.Count > 0;

    partial void OnSearchQueryChanged(string value) => ApplyFilters();

    partial void OnViewModeChanged(InstanceViewMode value)
    {
        OnPropertyChanged(nameof(IsGridMode));
        OnPropertyChanged(nameof(IsCompactGridMode));
        OnPropertyChanged(nameof(IsListMode));
        OnPropertyChanged(nameof(CompactGridInstances));
        OnPropertyChanged(nameof(LargeGridInstances));
        OnPropertyChanged(nameof(ListInstances));

        if (!_isInitializingViewOptions)
        {
            _settingsStore.Current.InstancesViewMode = value;
            _ = _settingsStore.SaveAsync(_settingsStore.Current);
        }
    }

    partial void OnSortModeIndexChanged(int value)
    {
        if (!_isInitializingViewOptions)
        {
            _settingsStore.Current.InstancesSortMode = (InstanceSortMode)Math.Clamp(value, 0, 4);
            _ = _settingsStore.SaveAsync(_settingsStore.Current);
        }

        if (!_suppressFilterRebuild)
            ApplyFilters();
    }

    partial void OnVersionChannelIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsChannelRelease));
        OnPropertyChanged(nameof(IsChannelSnapshot));
        OnPropertyChanged(nameof(IsChannelOld));
        RefreshVersionList(selectFirstIfUnmatched: true);
    }

    partial void OnVersionSearchQueryChanged(string value) => RefreshVersionList(selectFirstIfUnmatched: false);

    partial void OnNewInstanceVersionChanged(string value)
    {
        CreateError = null;
        OnPropertyChanged(nameof(NewInstanceSuggestedName));
        OnPropertyChanged(nameof(NewInstanceLiveSummary));
        OnPropertyChanged(nameof(CanCreateInstance));
        foreach (var item in FilteredVersionItems)
            item.IsSelected = string.Equals(item.Version, value, StringComparison.OrdinalIgnoreCase);

        if (IsCreateModalOpen)
            _ = LoadLoaderVersionsAsync();
    }

    partial void OnIsLoadingLoaderVersionsChanged(bool value) => OnPropertyChanged(nameof(CanCreateInstance));
    partial void OnHasNoLoaderVersionsForMcChanged(bool value) => OnPropertyChanged(nameof(CanCreateInstance));

    partial void OnNewInstanceLoaderChanged(ModLoaderType value)
    {
        CreateError = null;
        OnPropertyChanged(nameof(IsNewVanilla));
        OnPropertyChanged(nameof(IsNewFabric));
        OnPropertyChanged(nameof(IsNewQuilt));
        OnPropertyChanged(nameof(IsNewForge));
        OnPropertyChanged(nameof(IsNewNeoForge));
        OnPropertyChanged(nameof(ShowLoaderVersionPicker));
        OnPropertyChanged(nameof(NewInstanceSuggestedName));
        OnPropertyChanged(nameof(NewInstanceLiveSummary));
        OnPropertyChanged(nameof(CanCreateInstance));

        NewInstanceLoaderEmblem = IsometricVoxelIconEngine.GetLoaderEmblem(value);

        if (IsCreateModalOpen)
        {
            // Switch back to Releases if the current channel (e.g. Old/Snapshots) has zero compatible versions for this loader
            if (VersionChannelIndex != 0 && GetCompatibleVersionsForChannel(VersionChannelIndex, value).Length == 0)
                VersionChannelIndex = 0;
            else
                RefreshVersionList(selectFirstIfUnmatched: true);

            _ = EnsureSupportedMcLoadedAsync(value);
            _ = LoadLoaderVersionsAsync();
        }
    }

    partial void OnLoaderVersionModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsLoaderVerLatest));
        OnPropertyChanged(nameof(IsLoaderVerStable));
        OnPropertyChanged(nameof(IsLoaderVerCustom));
        UpdateResolvedLoaderBadge();
    }

    partial void OnSelectedLoaderVersionItemChanged(ModLoaderVersionInfo? value)
    {
        if (value is not null)
            CustomLoaderVersion = value.Version;
        UpdateResolvedLoaderBadge();
    }

    partial void OnNewInstanceRamMbChanged(int value)
    {
        if (!_isResettingCreateRam && value != SystemMemoryHelper.ClampRamMb(_settingsStore.Current.DefaultRamMb))
            UseCustomRamOnCreate = true;

        OnPropertyChanged(nameof(NewInstanceRamDisplay));
        OnPropertyChanged(nameof(NewInstanceLiveSummary));
    }

    partial void OnUseCustomRamOnCreateChanged(bool value)
    {
        OnPropertyChanged(nameof(NewInstanceRamDisplay));
        OnPropertyChanged(nameof(NewInstanceLiveSummary));
    }

    public void LoadViewPreferences(LauncherSettings settings)
    {
        _isInitializingViewOptions = true;
        try
        {
            ViewMode = settings.InstancesViewMode;
            SortModeIndex = (int)settings.InstancesSortMode;
        }
        finally
        {
            _isInitializingViewOptions = false;
        }
    }

    public void UpdateData(
        IReadOnlyList<InstanceCardViewModel> cards,
        IReadOnlyList<InstanceGroup> groups,
        string allLabel,
        string pinnedLabel)
    {
        _allCards = [.. cards];
        _groups = [.. groups];
        TotalCount = _allCards.Count;

        AvailableGroups.Clear();
        ManagedGroups.Clear();
        foreach (var group in _groups)
        {
            AvailableGroups.Add(group);
            var cnt = _allCards.Count(c => c.Model.GroupId == group.Id);
            ManagedGroups.Add(new ManagedGroupRowViewModel(group, cnt));
        }

        OnPropertyChanged(nameof(HasCustomGroups));

        if (ActiveFilterKey != FilterAllKey && ActiveFilterKey != FilterPinnedKey &&
            !_groups.Any(g => g.Id == ActiveFilterKey))
        {
            ActiveFilterKey = FilterAllKey;
        }

        FilterChips.Clear();
        FilterChips.Add(new FilterChipViewModel(FilterAllKey, $"{allLabel} ({_allCards.Count})", ActiveFilterKey == FilterAllKey));
        var pinnedCount = _allCards.Count(c => c.IsPinned);
        FilterChips.Add(new FilterChipViewModel(FilterPinnedKey, $"{pinnedLabel} ({pinnedCount})", ActiveFilterKey == FilterPinnedKey));
        foreach (var group in _groups)
        {
            var count = _allCards.Count(c => c.Model.GroupId == group.Id);
            FilterChips.Add(new FilterChipViewModel(group.Id, $"{group.Name} ({count})", ActiveFilterKey == group.Id));
        }

        ApplyFilters();
    }

    [RelayCommand]
    private void SetViewMode(string modeName)
    {
        if (Enum.TryParse<InstanceViewMode>(modeName, out var mode))
            ViewMode = mode;
    }

    [RelayCommand]
    private void SelectFilter(FilterChipViewModel chip)
    {
        ActiveFilterKey = chip.Key;
        foreach (var item in FilterChips)
            item.IsSelected = item.Key == chip.Key;

        ApplyFilters();
    }

    [RelayCommand]
    private void SelectInstance(InstanceCardViewModel card) => _onSelectInstance(card);

    [RelayCommand]
    private void LaunchInstance(InstanceCardViewModel card) => _onLaunchInstance(card);

    [RelayCommand]
    private void OpenInstanceSettings(InstanceCardViewModel card) => _onOpenInstanceDetail(card, 5);

    [RelayCommand]
    private void OpenInstanceDetail(InstanceCardViewModel card) => _onOpenInstanceDetail(card, 0);

    [RelayCommand]
    private async Task TogglePinAsync(InstanceCardViewModel card)
    {
        card.IsPinned = !card.IsPinned;
        card.Model.IsPinned = card.IsPinned;
        await _instanceRepository.UpsertInstanceAsync(card.Model);
        await _onLibraryChanged();
    }

    [RelayCommand]
    private void OpenFolder(InstanceCardViewModel card)
    {
        _dialogService.OpenFolderInExplorer(_pathService.GetInstanceGameDirectory(card.Model.EffectiveFolderKey));
    }

    [RelayCommand]
    private void DeleteInstance(InstanceCardViewModel card)
    {
        PendingDeleteInstance = card;
        DeleteMoveFolderToRecycleBin = false;
        DeleteInstanceError = null;
        IsDeleteConfirmOpen = true;
    }

    [RelayCommand]
    private void CancelDeleteInstance()
    {
        IsDeleteConfirmOpen = false;
        PendingDeleteInstance = null;
        DeleteInstanceError = null;
    }

    [RelayCommand]
    private async Task ConfirmDeleteInstanceAsync()
    {
        if (PendingDeleteInstance is null) return;
        var target = PendingDeleteInstance;
        DeleteInstanceError = null;

        try
        {
            var instanceDir = _pathService.GetInstanceDirectory(target.Model.EffectiveFolderKey);
            if (Directory.Exists(instanceDir))
                await _modManagementService.DeletePathAsync(instanceDir, moveToRecycleBin: DeleteMoveFolderToRecycleBin);

            await _instanceRepository.DeleteInstanceAsync(target.Id);
            IsDeleteConfirmOpen = false;
            PendingDeleteInstance = null;
            await _onLibraryChanged();
        }
        catch (Exception ex)
        {
            DeleteInstanceError = ex.Message;
        }
    }

    [RelayCommand]
    private void OpenCreateModal()
    {
        CreateError = null;
        NewInstanceName = string.Empty;
        VersionSearchQuery = string.Empty;
        CustomLoaderVersion = string.Empty;
        NewInstanceGroup = null;
        _isResettingCreateRam = true;
        try
        {
            UseCustomRamOnCreate = false;
            NewInstanceRamMb = SystemMemoryHelper.ClampRamMb(_settingsStore.Current.DefaultRamMb);
        }
        finally
        {
            _isResettingCreateRam = false;
        }
        OnPropertyChanged(nameof(NewInstanceRamDisplay));
        OnPropertyChanged(nameof(NewInstanceLiveSummary));
        NewInstanceSyncEnabled = _settingsStore.Current.SyncNewInstancesByDefault;
        NewInstanceIconPath = IsometricVoxelIconEngine.GenerateRandomVoxelKey();
        NewInstanceIconPreview = IsometricVoxelIconEngine.ResolveIcon(NewInstanceIconPath, NewInstanceLoader);
        IsGroupManagerOpen = false;
        IsDeleteConfirmOpen = false;
        RefreshVersionList(selectFirstIfUnmatched: true);
        IsCreateModalOpen = true;
        if (!_mojangVersionsLoaded)
            _ = LoadMojangVersionsAsync();
        _ = EnsureSupportedMcLoadedAsync(NewInstanceLoader);
        _ = LoadLoaderVersionsAsync();
    }

    private async Task EnsureSupportedMcLoadedAsync(ModLoaderType loader)
    {
        if (loader == ModLoaderType.Vanilla || _supportedMcByLoader.ContainsKey(loader) || !_loadingSupportedMcLoaders.Add(loader))
            return;

        try
        {
            var supported = await _modLoaderService.GetSupportedMinecraftVersionsAsync(loader);
            if (supported is { Count: > 0 })
            {
                _supportedMcByLoader[loader] = supported;
                if (IsCreateModalOpen && NewInstanceLoader == loader)
                {
                    if (VersionChannelIndex != 0 && GetCompatibleVersionsForChannel(VersionChannelIndex, loader).Length == 0)
                        VersionChannelIndex = 0;
                    else
                        RefreshVersionList(selectFirstIfUnmatched: true);
                }
            }
        }
        catch
        {
            // Offline fallback relies on ModLoaderCompatibility static checks
        }
        finally
        {
            _loadingSupportedMcLoaders.Remove(loader);
        }
    }

    private async Task LoadLoaderVersionsAsync()
    {
        _loaderVersionsCts?.Cancel();
        _loaderVersionsCts?.Dispose();
        _loaderVersionsCts = null;

        AvailableLoaderVersions.Clear();
        SelectedLoaderVersionItem = null;
        HasNoLoaderVersionsForMc = false;
        ResolvedLoaderVersionBadge = string.Empty;

        if (NewInstanceLoader == ModLoaderType.Vanilla || string.IsNullOrWhiteSpace(NewInstanceVersion))
        {
            IsLoadingLoaderVersions = false;
            OnPropertyChanged(nameof(CanCreateInstance));
            return;
        }

        if (!IsVersionCompatibleWithLoader(NewInstanceVersion, NewInstanceLoader, VersionChannelIndex))
        {
            IsLoadingLoaderVersions = false;
            HasNoLoaderVersionsForMc = true;
            OnPropertyChanged(nameof(CanCreateInstance));
            return;
        }

        var cts = new CancellationTokenSource();
        _loaderVersionsCts = cts;
        IsLoadingLoaderVersions = true;

        var loader = NewInstanceLoader;
        var mcVer = NewInstanceVersion;
        var includeUnstable = _settingsStore.Current.DevExperimentalLoaderChannels || LoaderVersionModeIndex != 1;

        try
        {
            var versions = await _modLoaderService.GetAvailableVersionsAsync(loader, mcVer, includeUnstable, cts.Token);
            if (cts.IsCancellationRequested || loader != NewInstanceLoader || mcVer != NewInstanceVersion)
                return;

            AvailableLoaderVersions.Clear();
            foreach (var v in versions.Take(80))
                AvailableLoaderVersions.Add(v with { Badge = LocalizeLoaderBadge(v.Badge) });

            SelectedLoaderVersionItem = AvailableLoaderVersions.FirstOrDefault();
            HasNoLoaderVersionsForMc = AvailableLoaderVersions.Count == 0;
            UpdateResolvedLoaderBadge();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer selection
        }
        catch
        {
            HasNoLoaderVersionsForMc = !ModLoaderCompatibility.IsPlausiblySupported(
                loader,
                mcVer,
                isOldBetaOrAlpha: VersionChannelIndex == 2,
                isSnapshot: VersionChannelIndex == 1);
            ResolvedLoaderVersionBadge = string.Empty;
        }
        finally
        {
            if (_loaderVersionsCts == cts)
                IsLoadingLoaderVersions = false;
            OnPropertyChanged(nameof(CanCreateInstance));
        }
    }

    private void UpdateResolvedLoaderBadge()
    {
        if (NewInstanceLoader == ModLoaderType.Vanilla || AvailableLoaderVersions.Count == 0)
        {
            ResolvedLoaderVersionBadge = string.Empty;
            return;
        }

        var chosen = LoaderVersionModeIndex switch
        {
            1 => AvailableLoaderVersions.FirstOrDefault(v => v.IsStable) ?? AvailableLoaderVersions[0],
            2 => SelectedLoaderVersionItem ?? AvailableLoaderVersions[0],
            _ => AvailableLoaderVersions[0]
        };

        ResolvedLoaderVersionBadge = chosen.Version;
    }

    private async Task LoadMojangVersionsAsync()
    {
        try
        {
            var manifest = await _versionCatalog.GetManifestAsync();
            var releases = manifest.Versions
                .Where(v => v.Type == "release")
                .Select(v => (v.Id, v.Id == manifest.LatestRelease ? "Latest" : (string?)null))
                .ToArray();

            var snapshots = manifest.Versions
                .Where(v => v.Type == "snapshot")
                .Take(80)
                .Select(v => (v.Id, v.Id == manifest.LatestSnapshot ? "Latest" : (string?)null))
                .ToArray();

            var old = manifest.Versions
                .Where(v => v.Type is "old_beta" or "old_alpha")
                .Select(v => (v.Id, (string?)(v.Type == "old_beta" ? "Beta" : "Alpha")))
                .ToArray();

            if (releases.Length > 0) _releaseVersions = releases;
            if (snapshots.Length > 0) _snapshotVersions = snapshots;
            if (old.Length > 0) _oldVersions = old;

            _mojangVersionsLoaded = true;
            if (!string.IsNullOrWhiteSpace(manifest.LatestRelease) && string.IsNullOrWhiteSpace(NewInstanceName))
                NewInstanceVersion = manifest.LatestRelease;

            RefreshVersionList(selectFirstIfUnmatched: false);
        }
        catch
        {
            // Keep built-in offline fallback list
        }
    }

    [RelayCommand]
    private void CloseCreateModal()
    {
        IsInlineGroupCreateOpen = false;
        InlineNewGroupName = string.Empty;
        InlineGroupError = null;
        IsCreateModalOpen = false;
    }

    [RelayCommand]
    private void ToggleInlineGroupCreate()
    {
        IsInlineGroupCreateOpen = !IsInlineGroupCreateOpen;
        InlineGroupError = null;
        if (!IsInlineGroupCreateOpen)
            InlineNewGroupName = string.Empty;
    }

    [RelayCommand]
    private void ClearNewInstanceGroup() => NewInstanceGroup = null;

    [RelayCommand]
    private async Task CreateInlineGroupAsync()
    {
        var name = InlineNewGroupName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            InlineGroupError = "Введите название коллекции.";
            return;
        }

        if (_groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            InlineGroupError = "Коллекция с таким названием уже существует.";
            return;
        }

        var group = new InstanceGroup
        {
            Name = name,
            SortOrder = _groups.Count
        };

        await _instanceRepository.UpsertGroupAsync(group);
        InlineNewGroupName = string.Empty;
        InlineGroupError = null;
        IsInlineGroupCreateOpen = false;

        await _onLibraryChanged();
        NewInstanceGroup = AvailableGroups.FirstOrDefault(g => g.Id == group.Id)
            ?? AvailableGroups.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private void SetNewLoader(string loaderName)
    {
        if (Enum.TryParse<ModLoaderType>(loaderName, out var loader))
            NewInstanceLoader = loader;
    }

    [RelayCommand]
    private void SetVersionChannel(string channelStr)
    {
        if (int.TryParse(channelStr, out var ch))
            VersionChannelIndex = Math.Clamp(ch, 0, 2);
    }

    [RelayCommand]
    private void SelectVersionOption(VersionOptionItem option)
    {
        NewInstanceVersion = option.Version;
    }

    [RelayCommand]
    private void SetLoaderVersionMode(string modeStr)
    {
        if (int.TryParse(modeStr, out var m))
            LoaderVersionModeIndex = Math.Clamp(m, 0, 2);
    }

    [RelayCommand]
    private void ResetNewRamToDefault()
    {
        _isResettingCreateRam = true;
        try
        {
            NewInstanceRamMb = SystemMemoryHelper.ClampRamMb(_settingsStore.Current.DefaultRamMb);
            UseCustomRamOnCreate = false;
        }
        finally
        {
            _isResettingCreateRam = false;
        }
        OnPropertyChanged(nameof(NewInstanceRamDisplay));
        OnPropertyChanged(nameof(NewInstanceLiveSummary));
    }

    [RelayCommand]
    private void RandomizeNewInstanceIcon()
    {
        NewInstanceIconPath = IsometricVoxelIconEngine.GenerateRandomVoxelKey();
        NewInstanceIconPreview = IsometricVoxelIconEngine.ResolveIcon(NewInstanceIconPath, NewInstanceLoader);
    }

    [RelayCommand]
    private async Task UploadNewInstanceIconAsync()
    {
        var sourcePath = await _dialogService.PickImageFileAsync("Выберите картинку иконки (PNG, JPG, WEBP)");
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return;

        var iconsDir = Path.Combine(_pathService.CacheDirectory, "instance-icons");
        Directory.CreateDirectory(iconsDir);
        var ext = Path.GetExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".png";

        var destPath = Path.Combine(iconsDir, $"{Guid.NewGuid():N}{ext}");
        File.Copy(sourcePath, destPath, overwrite: true);
        IsometricVoxelIconEngine.InvalidateCustomCache(destPath);

        NewInstanceIconPath = destPath;
        NewInstanceIconPreview = IsometricVoxelIconEngine.ResolveIcon(destPath, NewInstanceLoader);
    }

    [RelayCommand]
    private void OpenIconEditorForNewInstance()
    {
        _iconEditor.Open(
            "Редактор иконки сборки",
            NewInstanceIconPath,
            NewInstanceLoader,
            newKey =>
            {
                NewInstanceIconPath = newKey;
                NewInstanceIconPreview = IsometricVoxelIconEngine.ResolveIcon(newKey, NewInstanceLoader);
                return Task.CompletedTask;
            });
    }

    [RelayCommand]
    private void OpenIconPickerForInstance(InstanceCardViewModel card)
    {
        _iconEditor.Open(
            $"Иконка для «{card.Name}»",
            card.Model.IconPath,
            card.LoaderType,
            async newKey =>
            {
                card.Model.IconPath = newKey;
                await _instanceRepository.UpsertInstanceAsync(card.Model);
                card.RefreshIcon();
                await _onLibraryChanged();
            },
            card.Id);
    }

    [RelayCommand]
    private async Task CreateInstanceAsync()
    {
        CreateError = null;
        if (string.IsNullOrWhiteSpace(NewInstanceVersion) ||
            !FilteredVersionItems.Any(v => string.Equals(v.Version, NewInstanceVersion, StringComparison.OrdinalIgnoreCase)))
        {
            CreateError = "Выберите совместимую версию Minecraft для этого загрузчика.";
            return;
        }

        if (NewInstanceLoader != ModLoaderType.Vanilla)
        {
            if (IsLoadingLoaderVersions)
            {
                CreateError = "Дождитесь завершения проверки доступных версий загрузчика.";
                return;
            }

            if (HasNoLoaderVersionsForMc || AvailableLoaderVersions.Count == 0 ||
                !IsVersionCompatibleWithLoader(NewInstanceVersion, NewInstanceLoader, VersionChannelIndex))
            {
                CreateError = L(
                    $"Загрузчик {NewInstanceLoader} не поддерживает Minecraft {NewInstanceVersion}. Выберите другую версию или Vanilla.",
                    $"{NewInstanceLoader} does not support Minecraft {NewInstanceVersion}. Pick another version or Vanilla.");
                return;
            }
        }

        var finalName = string.IsNullOrWhiteSpace(NewInstanceName)
            ? NewInstanceSuggestedName
            : NewInstanceName.Trim();

        string? loaderVer = null;
        if (NewInstanceLoader != ModLoaderType.Vanilla)
        {
            if (LoaderVersionModeIndex == 2)
            {
                loaderVer = !string.IsNullOrWhiteSpace(SelectedLoaderVersionItem?.Version)
                    ? SelectedLoaderVersionItem.Version
                    : AvailableLoaderVersions.FirstOrDefault()?.Version;
            }
            else if (LoaderVersionModeIndex == 1)
            {
                loaderVer = AvailableLoaderVersions.FirstOrDefault(v => v.IsStable)?.Version
                    ?? AvailableLoaderVersions.FirstOrDefault()?.Version;
            }
            else
            {
                loaderVer = AvailableLoaderVersions.FirstOrDefault()?.Version;
            }

            if (string.IsNullOrWhiteSpace(loaderVer))
            {
                CreateError = L(
                    $"Нет доступной сборки {NewInstanceLoader} для Minecraft {NewInstanceVersion}.",
                    $"No {NewInstanceLoader} build is available for Minecraft {NewInstanceVersion}.");
                return;
            }
        }

        var folderName = _pathService.ResolveUniqueInstanceFolderName(finalName);
        var instance = new Instance
        {
            Name = finalName,
            FolderName = folderName,
            MinecraftVersion = NewInstanceVersion,
            LoaderType = NewInstanceLoader,
            LoaderVersion = loaderVer,
            GroupId = NewInstanceGroup?.Id,
            IconPath = NewInstanceIconPath,
            SortOrder = _allCards.Count,
            SyncSettingsEnabled = NewInstanceSyncEnabled,
            Overrides = new InstanceSettingsOverride
            {
                AllocatedRamMb = UseCustomRamOnCreate ? NewInstanceRamMb : null
            },
            CreatedAt = DateTimeOffset.UtcNow
        };

        await _instanceRepository.UpsertInstanceAsync(instance);

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(Path.Combine(gameDir, "mods"));
        Directory.CreateDirectory(Path.Combine(gameDir, "config"));
        Directory.CreateDirectory(Path.Combine(gameDir, "saves"));
        Directory.CreateDirectory(Path.Combine(gameDir, "resourcepacks"));
        Directory.CreateDirectory(Path.Combine(gameDir, "shaderpacks"));
        Directory.CreateDirectory(Path.Combine(gameDir, "logs"));

        await _manifestService.SaveAsync(instance);

        NewInstanceName = string.Empty;
        CreateError = null;
        IsCreateModalOpen = false;

        await _onLibraryChanged();
    }

    [RelayCommand]
    private void OpenGroupManager()
    {
        GroupError = null;
        NewGroupName = string.Empty;
        IsCreateModalOpen = false;
        IsGroupManagerOpen = true;
    }

    [RelayCommand]
    private void CloseGroupManager() => IsGroupManagerOpen = false;

    [RelayCommand]
    private async Task CreateGroupAsync()
    {
        var name = NewGroupName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            GroupError = L("Введите название коллекции.", "Enter a collection name.");
            return;
        }

        if (_groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            GroupError = L("Коллекция с таким названием уже существует.", "A collection with this name already exists.");
            return;
        }

        var group = new InstanceGroup
        {
            Name = name,
            SortOrder = _groups.Count
        };

        await _instanceRepository.UpsertGroupAsync(group);
        NewGroupName = string.Empty;
        GroupError = null;
        await _onLibraryChanged();
    }

    [RelayCommand]
    private async Task DeleteGroupAsync(ManagedGroupRowViewModel row)
    {
        await _instanceRepository.DeleteGroupAsync(row.Id);
        await _onLibraryChanged();
    }

    private bool IsVersionCompatibleWithLoader(string mcVersion, ModLoaderType loader, int channelIndex)
    {
        if (loader == ModLoaderType.Vanilla)
            return true;

        if (_supportedMcByLoader.TryGetValue(loader, out var exactSet) && exactSet.Count > 0)
            return exactSet.Contains(mcVersion);

        return ModLoaderCompatibility.IsPlausiblySupported(
            loader,
            mcVersion,
            isOldBetaOrAlpha: channelIndex == 2,
            isSnapshot: channelIndex == 1);
    }

    private (string Version, string? Badge)[] GetCompatibleVersionsForChannel(int channelIndex, ModLoaderType loader)
    {
        var list = channelIndex switch
        {
            1 => _snapshotVersions,
            2 => _oldVersions,
            _ => _releaseVersions
        };

        if (loader == ModLoaderType.Vanilla)
            return list;

        return list.Where(x => IsVersionCompatibleWithLoader(x.Version, loader, channelIndex)).ToArray();
    }

    private void RefreshVersionList(bool selectFirstIfUnmatched = true)
    {
        var compatible = GetCompatibleVersionsForChannel(VersionChannelIndex, NewInstanceLoader);
        var term = VersionSearchQuery.Trim();
        var filtered = string.IsNullOrWhiteSpace(term)
            ? compatible
            : compatible.Where(x => x.Version.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();

        if (selectFirstIfUnmatched && filtered.Length > 0 && !filtered.Any(x => string.Equals(x.Version, NewInstanceVersion, StringComparison.OrdinalIgnoreCase)))
            NewInstanceVersion = filtered[0].Version;

        FilteredVersionItems.Clear();
        foreach (var (ver, badge) in filtered)
            FilteredVersionItems.Add(new VersionOptionItem(ver, badge, string.Equals(ver, NewInstanceVersion, StringComparison.OrdinalIgnoreCase)));

        OnPropertyChanged(nameof(HasNoCompatibleVersionsInChannel));
        OnPropertyChanged(nameof(CanCreateInstance));
    }

    public bool MoveInstanceLive(string draggedId, string targetId)
    {
        if (string.IsNullOrWhiteSpace(draggedId) ||
            string.IsNullOrWhiteSpace(targetId) ||
            string.Equals(draggedId, targetId, StringComparison.Ordinal))
            return false;

        var fromIndex = -1;
        var toIndex = -1;
        for (var i = 0; i < FilteredInstances.Count; i++)
        {
            if (FilteredInstances[i].Id == draggedId) fromIndex = i;
            if (FilteredInstances[i].Id == targetId) toIndex = i;
        }

        if (fromIndex < 0 || toIndex < 0 || fromIndex == toIndex)
            return false;

        var item = FilteredInstances[fromIndex];
        FilteredInstances.RemoveAt(fromIndex);
        FilteredInstances.Insert(toIndex, item);
        return true;
    }

    public async Task CommitLiveReorderAsync()
    {
        var visibleSet = new HashSet<string>(FilteredInstances.Select(c => c.Id));
        var merged = new List<InstanceCardViewModel>(FilteredInstances);
        foreach (var hidden in _allCards.OrderBy(c => c.Model.SortOrder))
        {
            if (!visibleSet.Contains(hidden.Id))
                merged.Add(hidden);
        }

        var updates = new List<(string Id, int SortOrder)>(merged.Count);
        for (var i = 0; i < merged.Count; i++)
        {
            merged[i].Model.SortOrder = i;
            updates.Add((merged[i].Id, i));
        }

        _allCards = merged;
        await _instanceRepository.UpdateSortOrdersAsync(updates);

        if (SortModeIndex != (int)InstanceSortMode.Manual)
        {
            _suppressFilterRebuild = true;
            try
            {
                SortModeIndex = (int)InstanceSortMode.Manual;
            }
            finally
            {
                _suppressFilterRebuild = false;
            }
        }
    }

    private void ApplyFilters()
    {
        IEnumerable<InstanceCardViewModel> query = _allCards;

        if (ActiveFilterKey == FilterPinnedKey)
        {
            query = query.Where(c => c.IsPinned);
        }
        else if (ActiveFilterKey != FilterAllKey)
        {
            query = query.Where(c => c.Model.GroupId == ActiveFilterKey);
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var term = SearchQuery.Trim();
            query = query.Where(c =>
                c.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.MinecraftVersion.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.LoaderBadge.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.GroupName.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        var sortMode = (InstanceSortMode)Math.Clamp(SortModeIndex, 0, 4);
        query = sortMode switch
        {
            InstanceSortMode.Manual => query.OrderBy(c => c.Model.SortOrder).ThenByDescending(c => c.Model.CreatedAt),
            InstanceSortMode.Name => query.OrderByDescending(c => c.IsPinned).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase),
            InstanceSortMode.Playtime => query.OrderByDescending(c => c.IsPinned).ThenByDescending(c => c.Model.TotalPlaySeconds),
            InstanceSortMode.MinecraftVersion => query.OrderByDescending(c => c.IsPinned).ThenByDescending(c => c.MinecraftVersion, StringComparer.OrdinalIgnoreCase),
            _ => query.OrderByDescending(c => c.IsPinned).ThenByDescending(c => c.Model.LastPlayedAt ?? c.Model.CreatedAt)
        };

        FilteredInstances.Clear();
        foreach (var card in query)
            FilteredInstances.Add(card);

        VisibleCount = FilteredInstances.Count;
        IsEmpty = VisibleCount == 0;
        IsLibraryCompletelyEmpty = _allCards.Count == 0;
        IsFilterEmpty = IsEmpty && !IsLibraryCompletelyEmpty;
    }

    // External launcher and archive import wizard

    [RelayCommand]
    private async Task OpenImportModalAsync()
    {
        ImportStatusMessage = null;
        IsImportStatusError = false;
        ImportProgressPercent = 0;
        IsImportModalOpen = true;
        await RescanExternalLaunchersAsync();
    }

    [RelayCommand]
    private void CloseImportModal()
    {
        if (IsImportingInstance) return;
        IsImportModalOpen = false;
    }

    [RelayCommand]
    private async Task RescanExternalLaunchersAsync()
    {
        if (IsScanningLaunchers) return;
        IsScanningLaunchers = true;
        DetectedExternalInstances.Clear();
        try
        {
            var found = await _instanceImporter.DetectInstalledLaunchersAsync();
            foreach (var item in found)
                DetectedExternalInstances.Add(item);
        }
        catch (Exception ex)
        {
            IsImportStatusError = true;
            ImportStatusMessage = $"Ошибка сканирования лаунчеров: {ex.Message}";
        }
        finally
        {
            IsScanningLaunchers = false;
        }
    }

    [RelayCommand]
    private async Task ImportDetectedInstanceAsync(DetectedExternalInstance source)
    {
        if (IsImportingInstance) return;
        IsImportingInstance = true;
        IsImportStatusError = false;
        ImportProgressPercent = 5;
        ImportStatusMessage = L(
            $"Импорт «{source.Name}» ({source.SourceLauncher})...",
            $"Importing \"{source.Name}\" ({source.SourceLauncher})...");

        try
        {
            var progress = new Progress<double>(p => ImportProgressPercent = p);
            var created = await _instanceImporter.ImportAsync(source, progress);
            await _onLibraryChanged();
            var okMessage = L(
                $"Сборка «{created.Name}» успешно импортирована!",
                $"Instance \"{created.Name}\" imported successfully!");
            ImportProgressPercent = 100;
            IsImportingInstance = false;
            ImportStatusMessage = okMessage;
            LibraryNotificationMessage = okMessage;
        }
        catch (Exception ex)
        {
            IsImportStatusError = true;
            IsImportingInstance = false;
            ImportStatusMessage = L(
                $"Ошибка импорта: {ex.Message}",
                $"Import failed: {ex.Message}");
        }
        finally
        {
            IsImportingInstance = false;
        }
    }

    [RelayCommand]
    private async Task ImportArchiveFileAsync()
    {
        if (IsImportingInstance) return;
        var archive = await _dialogService.PickModpackArchiveAsync(
            L("Выберите архив сборки (.mrpack или .zip)", "Select modpack archive (.mrpack or .zip)"));
        if (string.IsNullOrWhiteSpace(archive)) return;

        IsImportingInstance = true;
        IsImportStatusError = false;
        ImportProgressPercent = 5;
        ImportStatusMessage = L(
            $"Импорт архива «{Path.GetFileName(archive)}»...",
            $"Importing archive \"{Path.GetFileName(archive)}\"...");

        try
        {
            var progress = new Progress<double>(p => ImportProgressPercent = p);
            var created = await _instanceImporter.ImportArchiveAsync(archive, progress);
            await _onLibraryChanged();
            var okMessage = L(
                $"Сборка «{created.Name}» успешно импортирована!",
                $"Instance \"{created.Name}\" imported successfully!");
            ImportProgressPercent = 100;
            IsImportingInstance = false;
            ImportStatusMessage = okMessage;
            LibraryNotificationMessage = okMessage;
        }
        catch (Exception ex)
        {
            IsImportStatusError = true;
            IsImportingInstance = false;
            ImportStatusMessage = L(
                $"Ошибка импорта архива: {ex.Message}",
                $"Archive import failed: {ex.Message}");
        }
        finally
        {
            IsImportingInstance = false;
        }
    }
}
