using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Localization;
using Wyden.UI.Rendering;
using Wyden.UI.Services;

namespace Wyden.UI.ViewModels;

public sealed partial class CatalogHitItemViewModel : ViewModelBase
{
    private static readonly CultureInfo RuCulture = CultureInfo.GetCultureInfo("ru-RU");

    public CatalogHitItemViewModel(ModSearchHit hit, bool isInstalled)
    {
        Hit = hit;
        _isInstalled = isInstalled;
        CategoriesDisplay = string.Join(" · ", hit.Categories.Take(3));
    }

    public ModSearchHit Hit { get; }
    public string ProjectId => Hit.ProjectId;
    public ModPlatform Platform => Hit.Platform;
    public string Title => Hit.Title;
    public string Summary => Hit.Summary;
    public string PlatformLabel => Hit.Platform == ModPlatform.CurseForge ? "CurseForge" : "Modrinth";
    public bool IsCurseForge => Hit.Platform == ModPlatform.CurseForge;
    public Bitmap PlatformLogo => IsometricVoxelIconEngine.GetPlatformLogo(Hit.Platform);
    public string OpenOnSiteTooltip => IsCurseForge
        ? L("Открыть страницу на CurseForge ↗", "Open on CurseForge ↗")
        : L("Открыть страницу на Modrinth ↗", "Open on Modrinth ↗");
    public string CategoriesDisplay { get; }
    public bool HasCategories => !string.IsNullOrWhiteSpace(CategoriesDisplay);
    public string AuthorLabel => string.IsNullOrWhiteSpace(Hit.Author) ? string.Empty : L($"от {Hit.Author}", $"by {Hit.Author}");
    public bool HasAuthor => !string.IsNullOrWhiteSpace(Hit.Author);

    public string DownloadsLabel
    {
        get
        {
            if (IsEnglish)
            {
                var inv = CultureInfo.InvariantCulture;
                return Hit.Downloads switch
                {
                    >= 1_000_000 => $"{(Hit.Downloads / 1_000_000.0).ToString("0.0", inv)}M",
                    >= 100_000 => $"{(Hit.Downloads / 1_000.0).ToString("0", inv)}K",
                    >= 1_000 => $"{(Hit.Downloads / 1_000.0).ToString("0.#", inv)}K",
                    _ => Hit.Downloads.ToString("N0", inv)
                };
            }

            return Hit.Downloads switch
            {
                >= 1_000_000 => $"{(Hit.Downloads / 1_000_000.0).ToString("0.0", RuCulture)} млн",
                >= 100_000 => $"{(Hit.Downloads / 1_000.0).ToString("0", RuCulture)} тыс.",
                >= 1_000 => $"{(Hit.Downloads / 1_000.0).ToString("0.#", RuCulture)} тыс.",
                _ => Hit.Downloads.ToString("N0", RuCulture)
            };
        }
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(AuthorLabel));
        OnPropertyChanged(nameof(DownloadsLabel));
        OnPropertyChanged(nameof(OpenOnSiteTooltip));
    }

    [ObservableProperty] private Bitmap? _iconBitmap;
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _isInstalling;

    public bool CanInstall => !IsInstalling;
    partial void OnIsInstallingChanged(bool value) => OnPropertyChanged(nameof(CanInstall));
}

public sealed partial class CatalogVersionRowViewModel : ViewModelBase
{
    private static readonly CultureInfo RuCulture = CultureInfo.GetCultureInfo("ru-RU");

    public CatalogVersionRowViewModel(ModVersionFile version)
    {
        Version = version;
        GameVersionsSummary = string.Join(", ", version.GameVersions.Take(3));
        LoadersSummary = string.Join(", ", version.Loaders.Select(l => l.ToString()));
    }

    public ModVersionFile Version { get; }
    public string DisplayName => Version.DisplayName;
    public string VersionNumber => Version.VersionNumber;
    public string FileName => Version.FileName;
    public string GameVersionsSummary { get; }
    public string LoadersSummary { get; }
    public string DateLabel => Version.PublishedAt.ToLocalTime().ToString("dd.MM.yyyy");
    public bool IsBlockedDistribution => !Version.AllowDistribution || string.IsNullOrWhiteSpace(Version.DownloadUrl);

    public string SizeLabel
    {
        get
        {
            var culture = IsEnglish ? CultureInfo.InvariantCulture : RuCulture;
            return Version.FileSize >= 1024 * 1024
                ? $"{(Version.FileSize / (1024.0 * 1024.0)).ToString("0.0", culture)} {L("МБ", "MB")}"
                : $"{Math.Max(1, Version.FileSize / 1024)} {L("КБ", "KB")}";
        }
    }

    public void RefreshLocalization() => OnPropertyChanged(nameof(SizeLabel));
}

public sealed record CatalogFilterOption(string? Slug, string Label)
{
    public override string ToString() => Label;
}

public sealed record DatapackTargetOption(string RelativeSubDir, string Label, bool IsWorld)
{
    public override string ToString() => Label;
}

public sealed class CatalogPageButtonViewModel
{
    public CatalogPageButtonViewModel(int pageNumber, string label, bool isCurrent, bool isEllipsis = false)
    {
        PageNumber = pageNumber;
        Label = label;
        IsCurrent = isCurrent;
        IsEllipsis = isEllipsis;
    }

    public int PageNumber { get; }
    public string Label { get; }
    public bool IsCurrent { get; }
    public bool IsEllipsis { get; }
    public bool IsClickable => !IsEllipsis && !IsCurrent;
}

public sealed partial class AiRecommendedModRowViewModel : ViewModelBase
{
    public AiRecommendedModRowViewModel(string reason, CatalogHitItemViewModel hitVm)
    {
        Reason = reason;
        HitVm = hitVm;
    }

    public string Reason { get; }
    public CatalogHitItemViewModel HitVm { get; }
}

public sealed partial class CatalogViewModel : ViewModelBase
{
    private readonly IContentCatalogService _catalogService;
    private readonly IInstanceRepository _instanceRepository;
    private readonly IModRepository _modRepository;
    private readonly IMinecraftVersionCatalog _versionCatalog;
    private readonly IModLoaderService _modLoaderService;
    private readonly IInstanceManifestService _manifestService;
    private readonly IPathService _pathService;
    private readonly IAiAssistantClient _aiClient;
    private readonly IPlatformDialogService _dialogService;
    private readonly ILocalizationService _localization;
    private readonly Action<Instance> _onReturnToInstance;
    private readonly Action _onOpenSettingsIntegrations;
    private readonly Func<Task> _onLibraryChanged;

    private Instance? _targetInstance;
    private Instance? _lastInstalledTargetInstance;
    private HashSet<string> _installedProjectKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Bitmap> _iconMemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _iconCacheOrder = new();
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _iconLoadCts;
    private CancellationTokenSource? _versionsCts;
    private CancellationTokenSource? _installStatusDismissCts;
    private CancellationTokenSource? _aiRecommendCts;
    private CancellationTokenSource? _inlineCompatCts;
    private CancellationTokenSource? _inlineLoaderCts;
    private bool _suppressSearchTrigger;
    private bool _suppressModalReload;
    private bool _suppressInlineEvents;
    private bool _versionsLoaded;
    private bool _hasPerformedInitialSearch;
    private int _currentOffset;
    private int _totalHits;
    private List<string> _mojangReleaseOrder = [];
    private string? _cachedCompatProjectKey;
    private Dictionary<string, List<ModLoaderType>> _inlineCompatMap = new(StringComparer.OrdinalIgnoreCase);
    private string? _resolvedInlineLoaderVersion;

    private string _allVersionsLabel;
    private string _anyLoaderLabel;

    public event EventHandler? ScrollToTopRequested;

    public CatalogViewModel(
        IContentCatalogService catalogService,
        IInstanceRepository instanceRepository,
        IModRepository modRepository,
        IMinecraftVersionCatalog versionCatalog,
        IModLoaderService modLoaderService,
        IInstanceManifestService manifestService,
        IPathService pathService,
        IAiAssistantClient aiClient,
        IPlatformDialogService dialogService,
        ILocalizationService localization,
        Action<Instance> onReturnToInstance,
        Action onOpenSettingsIntegrations,
        Func<Task> onLibraryChanged)
    {
        _catalogService = catalogService;
        _instanceRepository = instanceRepository;
        _modRepository = modRepository;
        _versionCatalog = versionCatalog;
        _modLoaderService = modLoaderService;
        _manifestService = manifestService;
        _pathService = pathService;
        _aiClient = aiClient;
        _dialogService = dialogService;
        _localization = localization;
        _onReturnToInstance = onReturnToInstance;
        _onOpenSettingsIntegrations = onOpenSettingsIntegrations;
        _onLibraryChanged = onLibraryChanged;
        _isAiAssistantEnabled = aiClient.IsEnabled;

        _allVersionsLabel = _localization.GetString("Loc.Catalog.AllVersions", "Все версии");
        _anyLoaderLabel = _localization.GetString("Loc.Catalog.AnyLoader", "Любой");

        AvailableVersions =
        [
            _allVersionsLabel, "1.21.4", "1.21.3", "1.21.1", "1.20.6", "1.20.4", "1.20.1", "1.19.4", "1.18.2", "1.16.5", "1.12.2"
        ];
        AvailableLoaders = [_anyLoaderLabel, "Fabric", "Quilt", "NeoForge", "Forge"];
        _selectedMinecraftVersion = _allVersionsLabel;
        _selectedLoader = _anyLoaderLabel;
        RebuildCategoriesForContentType(keepCurrentSlug: false);
    }

    public ObservableCollection<string> AvailableVersions { get; }
    public ObservableCollection<string> AvailableLoaders { get; }
    public ObservableCollection<CatalogFilterOption> AvailableCategories { get; } = [];
    public ObservableCollection<CatalogPageButtonViewModel> PageButtons { get; } = [];
    public IReadOnlyList<int> PageSizeOptions { get; } = [25, 50, 100];
    public Bitmap ModrinthLogo { get; } = IsometricVoxelIconEngine.GetPlatformLogo(ModPlatform.Modrinth);
    public Bitmap CurseForgeLogo { get; } = IsometricVoxelIconEngine.GetPlatformLogo(ModPlatform.CurseForge);

    public ObservableCollection<CatalogHitItemViewModel> SearchResults { get; } = [];
    public ObservableCollection<Instance> AvailableInstances { get; } = [];
    public ObservableCollection<string> InlineMcVersions { get; } = [];
    public ObservableCollection<ModLoaderType> InlineAvailableLoaders { get; } = [];
    public ObservableCollection<DatapackTargetOption> ModalDatapackTargets { get; } = [];
    public ObservableCollection<CatalogVersionRowViewModel> ModalVersions { get; } = [];
    public ObservableCollection<CatalogHitItemViewModel> OptionalDependencies { get; } = [];
    public ObservableCollection<BlockedCurseForgeDownload> BlockedDownloads { get; } = [];
    public ObservableCollection<AiRecommendedModRowViewModel> AiVerifiedMods { get; } = [];

    // Optional AI mod finder (shown only when AI assistant is enabled in Settings)
    [ObservableProperty] private bool _isAiAssistantEnabled;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveAiModFinderModal))] private bool _isAiModFinderOpen;
    public CatalogViewModel? ActiveAiModFinderModal => IsAiModFinderOpen ? this : null;
    [ObservableProperty] private string _aiPromptText = string.Empty;
    [ObservableProperty] private bool _isAiRecommending;
    [ObservableProperty] private string? _aiSummaryText;
    [ObservableProperty] private string? _aiUnmatchedNote;
    [ObservableProperty] private string? _aiErrorText;
    [ObservableProperty] private Instance? _aiTargetInstance;

    public string AiContextBadge
    {
        get
        {
            var inst = AiTargetInstance ?? _targetInstance;
            if (inst is not null)
                return $"{inst.Name} · {inst.MinecraftVersion} · {inst.LoaderType}";
            var v = SelectedMinecraftVersion == _allVersionsLabel ? "1.21.4" : SelectedMinecraftVersion;
            var l = SelectedLoader == _anyLoaderLabel ? "Fabric" : SelectedLoader;
            return $"{v} · {l}";
        }
    }

    partial void OnAiTargetInstanceChanged(Instance? value) => OnPropertyChanged(nameof(AiContextBadge));

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private ModContentType _selectedContentType = ModContentType.Mod;
    [ObservableProperty] private int _selectedPlatformIndex; // 0=All, 1=Modrinth, 2=CurseForge
    [ObservableProperty] private int _selectedSortIndex;     // 0=Relevance, 1=Downloads, 2=Follows, 3=Updated, 4=Newest
    [ObservableProperty] private string _selectedMinecraftVersion;
    [ObservableProperty] private string _selectedLoader;
    [ObservableProperty] private CatalogFilterOption? _selectedCategory;
    [ObservableProperty] private int _selectedEnvironmentIndex; // 0=Any, 1=Client, 2=Server, 3=Both
    [ObservableProperty] private bool _onlyOpenSource;
    [ObservableProperty] private bool _isExtraFiltersOpen;

    // Paging vs Infinite scroll
    [ObservableProperty] private bool _isPagedMode = true;
    [ObservableProperty] private int _selectedPageSize = 25;
    [ObservableProperty] private int _currentPage = 1;
    [ObservableProperty] private int _totalPages = 1;
    [ObservableProperty] private string _resultsSummaryText = string.Empty;

    [ObservableProperty] private string? _targetInstanceName;
    [ObservableProperty] private string? _targetInstanceMeta;
    [ObservableProperty] private IImage? _targetInstanceIcon;

    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private bool _isLoadingMore;
    [ObservableProperty] private bool _canLoadMore;
    [ObservableProperty] private string? _warningBannerText;
    [ObservableProperty] private bool _showConfigureCurseForgeButton;
    [ObservableProperty] private string? _installStatusText;
    [ObservableProperty] private bool _installStatusIsError;
    [ObservableProperty] private bool _isBusyInstalling;

    // Install / Version Picker Modal
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveInstallModal))] private bool _isInstallModalOpen;
    public CatalogViewModel? ActiveInstallModal => IsInstallModalOpen ? this : null;
    [ObservableProperty] private CatalogHitItemViewModel? _modalProject;
    [ObservableProperty] private Instance? _modalSelectedInstance;
    [ObservableProperty] private DatapackTargetOption? _modalSelectedDatapackTarget;
    [ObservableProperty] private bool _isLoadingModalVersions;
    [ObservableProperty] private string _modpackCustomName = string.Empty;

    // Inline Create Instance inside Install Modal
    [ObservableProperty] private bool _isInlineCreateInstanceOpen;
    [ObservableProperty] private bool _isLoadingInlineCompat;
    [ObservableProperty] private bool _isLoadingInlineLoader;
    [ObservableProperty] private bool _isCreatingInlineInstance;
    [ObservableProperty] private string _inlineInstanceName = string.Empty;
    [ObservableProperty] private string? _inlineSelectedMcVersion;
    [ObservableProperty] private ModLoaderType? _inlineSelectedLoader = ModLoaderType.Fabric;
    [ObservableProperty] private string? _inlineCreateError;
    [ObservableProperty] private string? _inlineCompatHint;

    public string InlineSuggestedName => string.IsNullOrWhiteSpace(InlineSelectedMcVersion) || InlineSelectedLoader is null
        ? L("Новая сборка", "New instance")
        : $"{InlineSelectedLoader.Value} {InlineSelectedMcVersion}";

    public bool CanCreateInlineInstance =>
        !IsLoadingInlineCompat &&
        !IsLoadingInlineLoader &&
        !IsCreatingInlineInstance &&
        !string.IsNullOrWhiteSpace(InlineSelectedMcVersion) &&
        InlineSelectedLoader is not null &&
        string.IsNullOrWhiteSpace(InlineCreateError) &&
        (InlineSelectedLoader == ModLoaderType.Vanilla || !string.IsNullOrWhiteSpace(_resolvedInlineLoaderVersion));

    public string InlineCreateButtonLabel => IsCreatingInlineInstance
        ? L("Создание...", "Creating...")
        : L("Создать и выбрать", "Create & select");

    partial void OnIsLoadingInlineCompatChanged(bool value) => OnPropertyChanged(nameof(CanCreateInlineInstance));
    partial void OnIsLoadingInlineLoaderChanged(bool value) => OnPropertyChanged(nameof(CanCreateInlineInstance));
    partial void OnIsCreatingInlineInstanceChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCreateInlineInstance));
        OnPropertyChanged(nameof(InlineCreateButtonLabel));
    }
    partial void OnInlineCreateErrorChanged(string? value) => OnPropertyChanged(nameof(CanCreateInlineInstance));

    partial void OnInlineSelectedMcVersionChanged(string? value)
    {
        OnPropertyChanged(nameof(InlineSuggestedName));
        if (_suppressInlineEvents)
            return;

        UpdateInlineLoadersForSelectedMc(value);
        _ = ValidateInlineLoaderAsync();
    }

    partial void OnInlineSelectedLoaderChanged(ModLoaderType? value)
    {
        OnPropertyChanged(nameof(InlineSuggestedName));
        if (_suppressInlineEvents)
            return;

        _ = ValidateInlineLoaderAsync();
    }

    // Optional Dependencies Modal
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveOptionalDepsModal))] private bool _isOptionalDepsModalOpen;
    public CatalogViewModel? ActiveOptionalDepsModal => IsOptionalDepsModalOpen ? this : null;

    // CurseForge Blocked Distribution Fallback Modal
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveBlockedModal))] private bool _isBlockedModalOpen;
    public CatalogViewModel? ActiveBlockedModal => IsBlockedModalOpen ? this : null;
    [ObservableProperty] private Instance? _blockedTargetInstance;
    [ObservableProperty] private string? _blockedModalStatus;

    partial void OnBlockedModalStatusChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("blocked-status", () => BlockedModalStatus = null, 4000);
        else
            CancelAutoClear("blocked-status");
    }

    public bool HasTargetInstance => _targetInstance is not null;
    public bool ShowResultsList => !IsSearching && SearchResults.Count > 0;
    public bool ShowEmptyState => !IsSearching && SearchResults.Count == 0 && string.IsNullOrWhiteSpace(WarningBannerText);
    public bool ShowLoaderFilter => SelectedContentType is ModContentType.Mod or ModContentType.Modpack;
    public bool ShowEnvironmentFilter => SelectedContentType is ModContentType.Mod or ModContentType.Modpack;
    public bool IsInfiniteMode => !IsPagedMode;
    public bool ShowPaginationBar => IsPagedMode && !IsSearching && SearchResults.Count > 0 && TotalPages > 1;
    public bool ShowInfiniteLoadMore => IsInfiniteMode && CanLoadMore;
    public bool ShowBottomFooter => !IsSearching && SearchResults.Count > 0;
    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);
    public int ActiveExtraFiltersCount =>
        (!string.IsNullOrWhiteSpace(SelectedCategory?.Slug) ? 1 : 0) +
        (ShowEnvironmentFilter && SelectedEnvironmentIndex != 0 ? 1 : 0) +
        (OnlyOpenSource ? 1 : 0);
    public bool IsFiltersButtonHighlighted => IsExtraFiltersOpen || ActiveExtraFiltersCount > 0;
    public string FiltersButtonLabel
    {
        get
        {
            var baseText = _localization.GetString("Loc.Catalog.FiltersBtn", "Фильтры");
            var count = ActiveExtraFiltersCount;
            return count > 0 ? $"{baseText} · {count}" : baseText;
        }
    }
    public bool CanGoPreviousPage => CurrentPage > 1 && !IsSearching;
    public bool CanGoNextPage => CurrentPage < TotalPages && !IsSearching;
    public bool HasResultsSummary => !string.IsNullOrWhiteSpace(ResultsSummaryText) && !IsSearching;
    public bool HasActiveFilters =>
        !string.IsNullOrWhiteSpace(SearchQuery) ||
        !string.IsNullOrWhiteSpace(SelectedCategory?.Slug) ||
        SelectedEnvironmentIndex != 0 ||
        OnlyOpenSource ||
        (SelectedMinecraftVersion != _allVersionsLabel && !HasTargetInstance) ||
        (SelectedLoader != _anyLoaderLabel && !HasTargetInstance);
    public bool IsModalModpack => ModalProject?.Hit.ContentType == ModContentType.Modpack;
    public bool IsModalDataPack => ModalProject?.Hit.ContentType == ModContentType.DataPack;
    public bool ShowModalTargetInstancePicker => !IsModalModpack;
    public bool ShowModalDatapackTargetPicker => IsModalDataPack && ModalSelectedInstance is not null;
    public bool HasModalVersions => ModalVersions.Count > 0;
    public bool ShowModalNoVersions => !IsLoadingModalVersions && ModalVersions.Count == 0;

    public bool IsTypeMod => SelectedContentType == ModContentType.Mod;
    public bool IsTypeModpack => SelectedContentType == ModContentType.Modpack;
    public bool IsTypeResourcePack => SelectedContentType == ModContentType.ResourcePack;
    public bool IsTypeShaderPack => SelectedContentType == ModContentType.ShaderPack;
    public bool IsTypeDataPack => SelectedContentType == ModContentType.DataPack;

    public bool IsPlatformAll => SelectedPlatformIndex == 0;
    public bool IsPlatformModrinth => SelectedPlatformIndex == 1;
    public bool IsPlatformCurseForge => SelectedPlatformIndex == 2;

    public async Task EnsureInitializedAsync()
    {
        if (!_versionsLoaded)
            _ = LoadMojangVersionsAsync();

        await RefreshAvailableInstancesAsync();

        if (!_hasPerformedInitialSearch)
        {
            _hasPerformedInitialSearch = true;
            await ExecuteSearchAsync(reset: true);
        }
        else if (SearchResults.Any(r => r.IconBitmap is null && !string.IsNullOrWhiteSpace(r.Hit.IconUrl)))
        {
            _ = LoadHitIconsAsync(SearchResults.ToList(), EnsureIconLoadToken());
        }
    }

    private CancellationToken EnsureIconLoadToken()
    {
        if (_iconLoadCts is null || _iconLoadCts.IsCancellationRequested)
        {
            _iconLoadCts?.Dispose();
            _iconLoadCts = new CancellationTokenSource();
        }
        return _iconLoadCts.Token;
    }

    public void TrimMemory()
    {
        var wasSearching = IsSearching || IsLoadingMore;
        var prevCts = _searchCts;
        _searchCts = null;
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch { /* ignore */ }
            prevCts.Dispose();
        }

        var prevIconCts = _iconLoadCts;
        _iconLoadCts = null;
        if (prevIconCts is not null)
        {
            try { prevIconCts.Cancel(); } catch { /* ignore */ }
            prevIconCts.Dispose();
        }

        if (wasSearching)
        {
            IsSearching = false;
            IsLoadingMore = false;
            if (SearchResults.Count == 0)
                _hasPerformedInitialSearch = false;
            OnPropertyChanged(nameof(ShowResultsList));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ShowPaginationBar));
            OnPropertyChanged(nameof(ShowBottomFooter));
            OnPropertyChanged(nameof(HasResultsSummary));
        }

        foreach (var item in SearchResults)
            item.IconBitmap = null;
        foreach (var dep in OptionalDependencies)
            dep.IconBitmap = null;
        foreach (var aiRow in AiVerifiedMods)
            aiRow.HitVm.IconBitmap = null;

        foreach (var bmp in _iconMemoryCache.Values)
        {
            try { bmp.Dispose(); } catch { /* ignore */ }
        }
        _iconMemoryCache.Clear();
        _iconCacheOrder.Clear();
    }

    public async Task RefreshAvailableInstancesAsync()
    {
        var instances = await _instanceRepository.GetAllInstancesAsync();
        var prevModalId = ModalSelectedInstance?.Id;

        _suppressModalReload = true;
        try
        {
            AvailableInstances.Clear();
            foreach (var inst in instances)
                AvailableInstances.Add(inst);

            if (IsInstallModalOpen && !string.IsNullOrWhiteSpace(prevModalId))
            {
                ModalSelectedInstance = AvailableInstances.FirstOrDefault(i => i.Id == prevModalId)
                    ?? AvailableInstances.FirstOrDefault();
            }
        }
        finally
        {
            _suppressModalReload = false;
        }

        if (_targetInstance is not null)
        {
            _targetInstance = instances.FirstOrDefault(i => i.Id == _targetInstance.Id);
            await RefreshInstalledLookupAsync();
        }
    }

    public void ApplyInstanceContext(Instance instance, ModContentType contentType)
    {
        _suppressSearchTrigger = true;
        try
        {
            _targetInstance = instance;
            TargetInstanceName = instance.Name;
            TargetInstanceMeta = $"{instance.MinecraftVersion} · {instance.LoaderType}";
            TargetInstanceIcon = IsometricVoxelIconEngine.ResolveIcon(instance.IconPath, instance.LoaderType);

            if (!AvailableVersions.Contains(instance.MinecraftVersion))
                AvailableVersions.Insert(1, instance.MinecraftVersion);

            SelectedMinecraftVersion = instance.MinecraftVersion;
            SelectedLoader = instance.LoaderType switch
            {
                ModLoaderType.Fabric => "Fabric",
                ModLoaderType.Quilt => "Quilt",
                ModLoaderType.Forge => "Forge",
                ModLoaderType.NeoForge => "NeoForge",
                _ => _anyLoaderLabel
            };
            SelectedContentType = contentType == ModContentType.Modpack ? ModContentType.Mod : contentType;
            RebuildCategoriesForContentType(keepCurrentSlug: false);
            OnPropertyChanged(nameof(HasTargetInstance));
            OnPropertyChanged(nameof(ShowLoaderFilter));
            OnPropertyChanged(nameof(ShowEnvironmentFilter));
            OnPropertyChanged(nameof(HasActiveFilters));
        }
        finally
        {
            _suppressSearchTrigger = false;
        }

        _hasPerformedInitialSearch = true;
        _ = LoadContextAndSearchAsync();
    }

    private async Task LoadContextAndSearchAsync()
    {
        await RefreshAvailableInstancesAsync();
        await ExecuteSearchAsync(reset: true);
    }

    public void RefreshLocalization()
    {
        var newAll = _localization.GetString("Loc.Catalog.AllVersions", "Все версии");
        var newAny = _localization.GetString("Loc.Catalog.AnyLoader", "Любой");

        var wasAll = SelectedMinecraftVersion == _allVersionsLabel;
        var wasAny = SelectedLoader == _anyLoaderLabel;

        _allVersionsLabel = newAll;
        _anyLoaderLabel = newAny;

        _suppressSearchTrigger = true;
        try
        {
            if (AvailableVersions.Count > 0) AvailableVersions[0] = newAll;
            if (AvailableLoaders.Count > 0) AvailableLoaders[0] = newAny;

            if (wasAll) SelectedMinecraftVersion = newAll;
            if (wasAny) SelectedLoader = newAny;
            RebuildCategoriesForContentType(keepCurrentSlug: true);
            UpdateResultsSummary();
            NotifyExtraFiltersChanged();

            foreach (var item in SearchResults)
                item.RefreshLocalization();
            foreach (var dep in OptionalDependencies)
                dep.RefreshLocalization();
            foreach (var aiRow in AiVerifiedMods)
                aiRow.HitVm.RefreshLocalization();
            foreach (var ver in ModalVersions)
                ver.RefreshLocalization();
            ModalProject?.RefreshLocalization();
            OnPropertyChanged(nameof(InlineSuggestedName));
            OnPropertyChanged(nameof(InlineCreateButtonLabel));
        }
        finally
        {
            _suppressSearchTrigger = false;
        }
    }

    private void NotifyExtraFiltersChanged()
    {
        OnPropertyChanged(nameof(ActiveExtraFiltersCount));
        OnPropertyChanged(nameof(IsFiltersButtonHighlighted));
        OnPropertyChanged(nameof(FiltersButtonLabel));
        OnPropertyChanged(nameof(HasActiveFilters));
    }

    partial void OnIsExtraFiltersOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsFiltersButtonHighlighted));
    }

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchQuery));
        OnPropertyChanged(nameof(HasActiveFilters));
        if (!_suppressSearchTrigger)
            _ = DebouncedSearchAsync();
    }

    partial void OnSelectedContentTypeChanged(ModContentType value)
    {
        OnPropertyChanged(nameof(IsTypeMod));
        OnPropertyChanged(nameof(IsTypeModpack));
        OnPropertyChanged(nameof(IsTypeResourcePack));
        OnPropertyChanged(nameof(IsTypeShaderPack));
        OnPropertyChanged(nameof(IsTypeDataPack));
        OnPropertyChanged(nameof(ShowLoaderFilter));
        OnPropertyChanged(nameof(ShowEnvironmentFilter));
        if (!_suppressSearchTrigger)
        {
            _suppressSearchTrigger = true;
            try
            {
                RebuildCategoriesForContentType(keepCurrentSlug: false);
                if (!ShowEnvironmentFilter)
                    SelectedEnvironmentIndex = 0;
            }
            finally
            {
                _suppressSearchTrigger = false;
            }

            NotifyExtraFiltersChanged();
            _ = ExecuteSearchAsync(reset: true);
        }
    }

    partial void OnSelectedPlatformIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsPlatformAll));
        OnPropertyChanged(nameof(IsPlatformModrinth));
        OnPropertyChanged(nameof(IsPlatformCurseForge));
        if (!_suppressSearchTrigger)
            _ = ExecuteSearchAsync(reset: true);
    }

    partial void OnSelectedSortIndexChanged(int value)
    {
        if (!_suppressSearchTrigger)
            _ = ExecuteSearchAsync(reset: true);
    }

    partial void OnSelectedMinecraftVersionChanged(string value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        if (!_suppressSearchTrigger)
            _ = ExecuteSearchAsync(reset: true);
    }

    partial void OnSelectedLoaderChanged(string value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        if (!_suppressSearchTrigger)
            _ = ExecuteSearchAsync(reset: true);
    }

    partial void OnSelectedCategoryChanged(CatalogFilterOption? value)
    {
        NotifyExtraFiltersChanged();
        if (!_suppressSearchTrigger)
            _ = ExecuteSearchAsync(reset: true);
    }

    partial void OnSelectedEnvironmentIndexChanged(int value)
    {
        NotifyExtraFiltersChanged();
        if (!_suppressSearchTrigger)
            _ = ExecuteSearchAsync(reset: true);
    }

    partial void OnOnlyOpenSourceChanged(bool value)
    {
        NotifyExtraFiltersChanged();
        if (!_suppressSearchTrigger)
            _ = ExecuteSearchAsync(reset: true);
    }

    partial void OnIsPagedModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsInfiniteMode));
        OnPropertyChanged(nameof(ShowPaginationBar));
        OnPropertyChanged(nameof(ShowInfiniteLoadMore));
        if (!_suppressSearchTrigger)
            _ = ExecuteSearchAsync(reset: true);
    }

    partial void OnSelectedPageSizeChanged(int value)
    {
        if (!_suppressSearchTrigger)
            _ = ExecuteSearchAsync(reset: true);
    }

    partial void OnCurrentPageChanged(int value)
    {
        OnPropertyChanged(nameof(CanGoPreviousPage));
        OnPropertyChanged(nameof(CanGoNextPage));
    }

    partial void OnTotalPagesChanged(int value)
    {
        OnPropertyChanged(nameof(ShowPaginationBar));
        OnPropertyChanged(nameof(CanGoPreviousPage));
        OnPropertyChanged(nameof(CanGoNextPage));
    }

    partial void OnIsSearchingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPaginationBar));
        OnPropertyChanged(nameof(ShowBottomFooter));
        OnPropertyChanged(nameof(HasResultsSummary));
        OnPropertyChanged(nameof(CanGoPreviousPage));
        OnPropertyChanged(nameof(CanGoNextPage));
    }

    partial void OnCanLoadMoreChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInfiniteLoadMore));
    }

    partial void OnModalSelectedInstanceChanged(Instance? value)
    {
        RebuildModalDatapackTargets(value);
        OnPropertyChanged(nameof(ShowModalDatapackTargetPicker));
        if (!_suppressModalReload && IsInstallModalOpen && ModalProject is not null)
            _ = LoadModalVersionsAsync(ModalProject.Hit, value);
    }

    private void RebuildModalDatapackTargets(Instance? instance)
    {
        ModalDatapackTargets.Clear();
        ModalSelectedDatapackTarget = null;
        if (instance is null)
            return;

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        var savesDir = Path.Combine(gameDir, "saves");
        if (Directory.Exists(savesDir))
        {
            var worlds = Directory.EnumerateDirectories(savesDir)
                .Select(d => new DirectoryInfo(d))
                .OrderByDescending(d => d.LastWriteTimeUtc);

            foreach (var world in worlds)
            {
                ModalDatapackTargets.Add(new DatapackTargetOption(
                    Path.Combine("saves", world.Name, "datapacks"),
                    L($"Мир: {world.Name}", $"World: {world.Name}"),
                    IsWorld: true));
            }
        }

        ModalDatapackTargets.Add(new DatapackTargetOption(
            "datapacks",
            L("Папка datapacks сборки (для новых миров / Global Packs)", "Instance datapacks/ folder (new worlds / Global Packs)"),
            IsWorld: false));

        ModalSelectedDatapackTarget = ModalDatapackTargets.FirstOrDefault();
    }

    private async Task DebouncedSearchAsync()
    {
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;

        try
        {
            await Task.Delay(320, cts.Token);
            await ExecuteSearchAsync(reset: true, externalCts: cts);
        }
        catch (OperationCanceledException)
        {
            // Superseded by next keystroke
        }
    }

    [RelayCommand]
    private Task SearchNowAsync() => ExecuteSearchAsync(reset: true);

    [RelayCommand]
    private Task LoadMoreAsync()
    {
        if (!IsInfiniteMode || IsLoadingMore || IsSearching || !CanLoadMore)
            return Task.CompletedTask;
        return ExecuteSearchAsync(reset: false);
    }

    [RelayCommand]
    private void SetPagingMode(string mode)
    {
        IsPagedMode = !string.Equals(mode, "infinite", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private Task GoToPageAsync(CatalogPageButtonViewModel? button)
    {
        if (button is null || !button.IsClickable)
            return Task.CompletedTask;
        return NavigateToPageCoreAsync(button.PageNumber);
    }

    [RelayCommand]
    private Task PreviousPageAsync() => CurrentPage > 1 ? NavigateToPageCoreAsync(CurrentPage - 1) : Task.CompletedTask;

    [RelayCommand]
    private Task NextPageAsync() => CurrentPage < TotalPages ? NavigateToPageCoreAsync(CurrentPage + 1) : Task.CompletedTask;

    [RelayCommand]
    private void ToggleExtraFilters() => IsExtraFiltersOpen = !IsExtraFiltersOpen;

    [RelayCommand]
    private void ClearSearchQuery() => SearchQuery = string.Empty;

    [RelayCommand]
    private void ResetFilters()
    {
        _suppressSearchTrigger = true;
        try
        {
            SearchQuery = string.Empty;
            SelectedEnvironmentIndex = 0;
            OnlyOpenSource = false;
            SelectedCategory = AvailableCategories.FirstOrDefault();
            if (!HasTargetInstance)
            {
                SelectedMinecraftVersion = _allVersionsLabel;
                SelectedLoader = _anyLoaderLabel;
            }
        }
        finally
        {
            _suppressSearchTrigger = false;
        }

        OnPropertyChanged(nameof(HasSearchQuery));
        NotifyExtraFiltersChanged();
        _ = ExecuteSearchAsync(reset: true);
    }

    private Task NavigateToPageCoreAsync(int targetPage)
    {
        var clamped = Math.Clamp(targetPage, 1, Math.Max(1, TotalPages));
        if (clamped == CurrentPage)
            return Task.CompletedTask;

        CurrentPage = clamped;
        ScrollToTopRequested?.Invoke(this, EventArgs.Empty);
        return ExecuteSearchAsync(reset: true, keepCurrentPage: true);
    }

    private async Task ExecuteSearchAsync(bool reset, CancellationTokenSource? externalCts = null, bool keepCurrentPage = false)
    {
        CancellationTokenSource cts;
        if (externalCts is not null)
        {
            cts = externalCts;
        }
        else
        {
            var prev = _searchCts;
            cts = new CancellationTokenSource();
            _searchCts = cts;
            prev?.Cancel();
        }

        var pageSize = Math.Clamp(SelectedPageSize, 25, 100);

        if (reset)
        {
            if (!keepCurrentPage)
                CurrentPage = 1;

            _currentOffset = IsPagedMode ? (CurrentPage - 1) * pageSize : 0;
            IsSearching = true;
            OnPropertyChanged(nameof(ShowResultsList));
            OnPropertyChanged(nameof(ShowEmptyState));
            WarningBannerText = null;
            ShowConfigureCurseForgeButton = false;
            if (!IsBusyInstalling && !InstallStatusIsError)
            {
                _installStatusDismissCts?.Cancel();
                InstallStatusText = null;
            }
        }
        else
        {
            IsLoadingMore = true;
        }

        var platformFilter = SelectedPlatformIndex switch
        {
            1 => ModPlatform.Modrinth,
            2 => ModPlatform.CurseForge,
            _ => (ModPlatform?)null
        };

        var mcVer = SelectedMinecraftVersion == _allVersionsLabel ? null : SelectedMinecraftVersion;
        ModLoaderType? loader = SelectedLoader switch
        {
            "Fabric" => ModLoaderType.Fabric,
            "Quilt" => ModLoaderType.Quilt,
            "Forge" => ModLoaderType.Forge,
            "NeoForge" => ModLoaderType.NeoForge,
            _ => null
        };

        var sortBy = SelectedSortIndex switch
        {
            1 => "downloads",
            2 => "follows",
            3 => "updated",
            4 => "newest",
            _ => "relevance"
        };

        var environment = ShowEnvironmentFilter
            ? SelectedEnvironmentIndex switch
            {
                1 => ModEnvironmentFilter.Client,
                2 => ModEnvironmentFilter.Server,
                3 => ModEnvironmentFilter.ClientAndServer,
                _ => ModEnvironmentFilter.Any
            }
            : ModEnvironmentFilter.Any;

        var query = new ModSearchQuery(
            Query: SearchQuery,
            ContentType: SelectedContentType,
            MinecraftVersion: mcVer,
            LoaderType: loader,
            Category: SelectedCategory?.Slug,
            SortBy: sortBy,
            Offset: _currentOffset,
            Limit: pageSize,
            Environment: environment,
            OpenSourceOnly: OnlyOpenSource);

        try
        {
            var result = await _catalogService.SearchAsync(platformFilter, query, cts.Token);
            if (cts.IsCancellationRequested)
                return;

            WarningBannerText = result.WarningMessage;
            ShowConfigureCurseForgeButton = platformFilter == ModPlatform.CurseForge && !_catalogService.IsCurseForgeConfigured;
            _totalHits = Math.Max(0, result.TotalHits);

            if (reset)
                SearchResults.Clear();

            var hitsToRender = platformFilter is null
                ? DeduplicateAllPlatformHits(result.Hits, reset ? [] : SearchResults.Select(x => x.Hit))
                : result.Hits;

            var newItems = new List<CatalogHitItemViewModel>(hitsToRender.Count);
            foreach (var hit in hitsToRender)
            {
                var installed = _installedProjectKeys.Contains($"{hit.Platform}:{hit.ProjectId}");
                var vm = new CatalogHitItemViewModel(hit, installed);
                var cacheKey = $"{hit.Platform}-{hit.ProjectId}";
                if (_iconMemoryCache.TryGetValue(cacheKey, out var cachedBitmap))
                    vm.IconBitmap = cachedBitmap;
                SearchResults.Add(vm);
                newItems.Add(vm);
            }

            if (IsPagedMode)
            {
                var cappedTotal = Math.Min(_totalHits, 10_000);
                TotalPages = Math.Max(1, (int)Math.Ceiling(cappedTotal / (double)pageSize));
                if (CurrentPage > TotalPages)
                    CurrentPage = TotalPages;
                CanLoadMore = false;
                RebuildPageButtons();
            }
            else
            {
                _currentOffset = SearchResults.Count;
                TotalPages = 1;
                PageButtons.Clear();
                CanLoadMore = SearchResults.Count < _totalHits && result.Hits.Count > 0;
            }

            UpdateResultsSummary();
            OnPropertyChanged(nameof(ShowResultsList));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ShowPaginationBar));
            OnPropertyChanged(nameof(ShowInfiniteLoadMore));
            OnPropertyChanged(nameof(ShowBottomFooter));
            OnPropertyChanged(nameof(HasResultsSummary));

            if (reset)
                ScrollToTopRequested?.Invoke(this, EventArgs.Empty);

            _ = LoadHitIconsAsync(newItems, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer query
        }
        catch (ObjectDisposedException)
        {
            // Superseded by newer query
        }
        catch (Exception ex)
        {
            if (reset)
                SearchResults.Clear();
            WarningBannerText = $"Ошибка загрузки каталога: {ex.Message}";
            OnPropertyChanged(nameof(ShowResultsList));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ShowBottomFooter));
        }
        finally
        {
            if (_searchCts == cts)
            {
                IsSearching = false;
                IsLoadingMore = false;
                OnPropertyChanged(nameof(ShowResultsList));
                OnPropertyChanged(nameof(ShowEmptyState));
                OnPropertyChanged(nameof(ShowPaginationBar));
                OnPropertyChanged(nameof(ShowBottomFooter));
                OnPropertyChanged(nameof(HasResultsSummary));
            }
        }
    }

    private void RebuildPageButtons()
    {
        PageButtons.Clear();
        if (TotalPages <= 1)
            return;

        var pages = new SortedSet<int> { 1, TotalPages };
        for (var p = CurrentPage - 2; p <= CurrentPage + 2; p++)
        {
            if (p >= 1 && p <= TotalPages)
                pages.Add(p);
        }

        var prev = 0;
        foreach (var p in pages)
        {
            if (prev > 0 && p - prev > 1)
                PageButtons.Add(new CatalogPageButtonViewModel(-1, "…", isCurrent: false, isEllipsis: true));
            PageButtons.Add(new CatalogPageButtonViewModel(p, p.ToString(), isCurrent: p == CurrentPage));
            prev = p;
        }
    }

    private void UpdateResultsSummary()
    {
        if (SearchResults.Count == 0 || _totalHits <= 0)
        {
            ResultsSummaryText = string.Empty;
            return;
        }

        if (IsPagedMode)
        {
            var start = (CurrentPage - 1) * SelectedPageSize + 1;
            var end = start + SearchResults.Count - 1;
            ResultsSummaryText = string.Format(
                _localization.GetString("Loc.Catalog.PagedSummaryFormat", "{0}–{1} из {2:N0}"),
                start,
                end,
                _totalHits);
        }
        else
        {
            ResultsSummaryText = string.Format(
                _localization.GetString("Loc.Catalog.InfiniteSummaryFormat", "{0} из {1:N0}"),
                SearchResults.Count,
                _totalHits);
        }
    }

    private void RebuildCategoriesForContentType(bool keepCurrentSlug)
    {
        var previousSlug = keepCurrentSlug ? SelectedCategory?.Slug : null;
        var isEn = string.Equals(_localization.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);

        AvailableCategories.Clear();
        AvailableCategories.Add(new CatalogFilterOption(null, _localization.GetString("Loc.Catalog.AllCategories", isEn ? "All categories" : "Все категории")));

        IEnumerable<(string Slug, string Ru, string En)> items = SelectedContentType switch
        {
            ModContentType.Modpack =>
            [
                ("optimization", "Оптимизация", "Optimization"),
                ("technology", "Технологии", "Technology"),
                ("magic", "Магия", "Magic"),
                ("adventure", "Приключения", "Adventure"),
                ("combat", "Бой и PvP", "Combat"),
                ("quests", "Квесты", "Quests"),
                ("lightweight", "Лёгкие", "Lightweight"),
                ("kitchen-sink", "Kitchen Sink", "Kitchen Sink"),
                ("multiplayer", "Мультиплеер", "Multiplayer")
            ],
            ModContentType.ResourcePack =>
            [
                ("realistic", "Реалистичные", "Realistic"),
                ("simplistic", "Минимализм", "Simplistic"),
                ("vanilla-like", "В стиле Vanilla", "Vanilla-like"),
                ("tweaks", "Улучшения", "Tweaks"),
                ("gui", "Интерфейс (GUI)", "GUI"),
                ("combat", "Бой и PvP", "Combat"),
                ("audio", "Звуки", "Audio"),
                ("utility", "Утилиты", "Utility")
            ],
            ModContentType.ShaderPack =>
            [
                ("realistic", "Реалистичные", "Realistic"),
                ("semi-realistic", "Полуреалистичные", "Semi-Realistic"),
                ("vanilla-like", "В стиле Vanilla", "Vanilla-like"),
                ("fantasy", "Фэнтези", "Fantasy"),
                ("potato", "Для слабых ПК", "Potato"),
                ("low", "Низкие", "Low"),
                ("medium", "Средние", "Medium"),
                ("high", "Высокие", "High")
            ],
            ModContentType.DataPack =>
            [
                ("worldgen", "Генерация мира", "Worldgen"),
                ("adventure", "Приключения", "Adventure"),
                ("game-mechanics", "Механики игры", "Game Mechanics"),
                ("utility", "Утилиты", "Utility"),
                ("decoration", "Декор", "Decoration"),
                ("equipment", "Снаряжение", "Equipment"),
                ("mobs", "Мобы", "Mobs"),
                ("optimization", "Оптимизация", "Optimization"),
                ("magic", "Магия", "Magic")
            ],
            _ =>
            [
                ("optimization", "Оптимизация", "Optimization"),
                ("technology", "Технологии", "Technology"),
                ("magic", "Магия", "Magic"),
                ("adventure", "Приключения", "Adventure"),
                ("worldgen", "Генерация мира", "Worldgen"),
                ("decoration", "Декор", "Decoration"),
                ("equipment", "Снаряжение", "Equipment"),
                ("food", "Еда", "Food"),
                ("mobs", "Мобы", "Mobs"),
                ("utility", "Утилиты", "Utility"),
                ("library", "Библиотеки", "Library")
            ]
        };

        foreach (var (slug, ru, en) in items)
            AvailableCategories.Add(new CatalogFilterOption(slug, isEn ? en : ru));

        SelectedCategory = !string.IsNullOrWhiteSpace(previousSlug)
            ? AvailableCategories.FirstOrDefault(c => string.Equals(c.Slug, previousSlug, StringComparison.OrdinalIgnoreCase)) ?? AvailableCategories[0]
            : AvailableCategories[0];
    }

    private async Task LoadHitIconsAsync(List<CatalogHitItemViewModel> items, CancellationToken ct)
    {
        var uncached = items.Where(i => i.IconBitmap is null && !string.IsNullOrWhiteSpace(i.Hit.IconUrl)).ToList();
        if (uncached.Count == 0)
            return;

        try
        {
            await Parallel.ForEachAsync(
                uncached,
                new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
                async (item, token) =>
                {
                    var cacheKey = $"{item.Platform}-{item.ProjectId}";
                    var cachedPath = await _catalogService.GetCachedContentIconPathAsync(
                        item.Hit.IconUrl!,
                        cacheKey,
                        token);

                    if (string.IsNullOrWhiteSpace(cachedPath) || !File.Exists(cachedPath) || token.IsCancellationRequested)
                        return;

                    try
                    {
                        await using var fs = File.OpenRead(cachedPath);
                        var bmp = Bitmap.DecodeToWidth(fs, 64);
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (token.IsCancellationRequested)
                            {
                                bmp.Dispose();
                                return;
                            }

                            if (!_iconMemoryCache.ContainsKey(cacheKey))
                            {
                                _iconMemoryCache[cacheKey] = bmp;
                                _iconCacheOrder.Enqueue(cacheKey);
                                var maxEvictions = _iconCacheOrder.Count;
                                while (_iconCacheOrder.Count > 120 && maxEvictions-- > 0)
                                {
                                    var oldest = _iconCacheOrder.Dequeue();
                                    if (!_iconMemoryCache.TryGetValue(oldest, out var candidate))
                                        continue;

                                    var stillInUse =
                                        SearchResults.Any(r => ReferenceEquals(r.IconBitmap, candidate)) ||
                                        OptionalDependencies.Any(r => ReferenceEquals(r.IconBitmap, candidate)) ||
                                        AiVerifiedMods.Any(r => ReferenceEquals(r.HitVm.IconBitmap, candidate));
                                    if (stillInUse)
                                    {
                                        _iconCacheOrder.Enqueue(oldest);
                                        continue;
                                    }

                                    _iconMemoryCache.Remove(oldest);
                                    try { candidate.Dispose(); } catch { /* ignore */ }
                                }
                            }
                            else
                            {
                                bmp.Dispose();
                                bmp = _iconMemoryCache[cacheKey];
                            }

                            item.IconBitmap = bmp;
                        });
                    }
                    catch
                    {
                        // Ignore unsupported icon format
                    }
                });
        }
        catch (OperationCanceledException)
        {
            // Search was cancelled before all icons finished loading
        }
    }

    private async Task LoadMojangVersionsAsync()
    {
        try
        {
            var manifest = await _versionCatalog.GetManifestAsync();
            var releases = manifest.Versions.Where(v => v.Type == "release").Select(v => v.Id).Take(60).ToList();
            if (releases.Count == 0) return;

            _mojangReleaseOrder = releases;
            var current = SelectedMinecraftVersion;
            _suppressSearchTrigger = true;
            try
            {
                AvailableVersions.Clear();
                AvailableVersions.Add(_allVersionsLabel);
                foreach (var r in releases)
                    AvailableVersions.Add(r);

                if (!AvailableVersions.Contains(current))
                    AvailableVersions.Insert(1, current);
                SelectedMinecraftVersion = current;
                _versionsLoaded = true;
            }
            finally
            {
                _suppressSearchTrigger = false;
            }
        }
        catch
        {
            // Keep offline fallback versions
        }
    }

    private async Task RefreshInstalledLookupAsync()
    {
        _installedProjectKeys.Clear();
        if (_targetInstance is null)
        {
            SyncInstalledBadgesOnVisibleItems();
            return;
        }

        var installed = await _modRepository.GetByInstanceAsync(_targetInstance.Id);
        foreach (var m in installed)
        {
            if (!string.IsNullOrWhiteSpace(m.ProjectId))
                _installedProjectKeys.Add($"{m.Platform}:{m.ProjectId}");
        }

        SyncInstalledBadgesOnVisibleItems();
    }

    private void SyncInstalledBadgesOnVisibleItems()
    {
        foreach (var item in SearchResults)
            item.IsInstalled = _installedProjectKeys.Contains($"{item.Platform}:{item.ProjectId}");

        foreach (var dep in OptionalDependencies)
            dep.IsInstalled = _installedProjectKeys.Contains($"{dep.Platform}:{dep.ProjectId}");

        foreach (var aiRow in AiVerifiedMods)
            aiRow.HitVm.IsInstalled = _installedProjectKeys.Contains($"{aiRow.HitVm.Platform}:{aiRow.HitVm.ProjectId}");
    }

    // Quick install & version picker commands

    [RelayCommand]
    private async Task QuickInstallHitAsync(CatalogHitItemViewModel item)
    {
        if (item.IsInstalling || IsBusyInstalling)
            return;

        if (item.Hit.ContentType == ModContentType.Modpack)
        {
            await InstallModpackCoreAsync(item, specificVersion: null, customName: null);
            return;
        }

        // Datapacks belong to a specific world (saves/<world>/datapacks) or instance datapacks/ folder:
        // open the compact target picker so the user always sees where it goes.
        if (_targetInstance is null || item.Hit.ContentType == ModContentType.DataPack)
        {
            await OpenInstallModalAsync(item);
            return;
        }

        await InstallIntoInstanceCoreAsync(_targetInstance, item, specificVersion: null, targetSubDirectory: null);
    }

    [RelayCommand]
    private async Task OpenInstallModalAsync(CatalogHitItemViewModel item)
    {
        CancelInlineCreateWork();
        IsInlineCreateInstanceOpen = false;
        InlineCreateError = null;
        InlineInstanceName = string.Empty;
        InlineCompatHint = null;
        _resolvedInlineLoaderVersion = null;

        await RefreshAvailableInstancesAsync();
        ModalProject = item;
        ModpackCustomName = item.Title;

        _suppressModalReload = true;
        try
        {
            var preferred = _targetInstance is not null
                ? AvailableInstances.FirstOrDefault(i => i.Id == _targetInstance.Id)
                : null;
            ModalSelectedInstance = preferred ?? AvailableInstances.FirstOrDefault();
        }
        finally
        {
            _suppressModalReload = false;
        }

        RebuildModalDatapackTargets(ModalSelectedInstance);
        OnPropertyChanged(nameof(IsModalModpack));
        OnPropertyChanged(nameof(IsModalDataPack));
        OnPropertyChanged(nameof(ShowModalTargetInstancePicker));
        OnPropertyChanged(nameof(ShowModalDatapackTargetPicker));
        IsInstallModalOpen = true;

        await LoadModalVersionsAsync(item.Hit, ModalSelectedInstance);
    }

    [RelayCommand]
    private async Task ToggleInlineCreateInstanceAsync()
    {
        if (IsInlineCreateInstanceOpen)
        {
            CloseInlineCreateInstance();
            return;
        }

        if (ModalProject is null)
            return;

        InlineInstanceName = string.Empty;
        InlineCreateError = null;
        InlineCompatHint = null;
        _resolvedInlineLoaderVersion = null;
        _suppressInlineEvents = true;
        try
        {
            InlineSelectedLoader = null;
            InlineSelectedMcVersion = null;
        }
        finally
        {
            _suppressInlineEvents = false;
        }
        IsInlineCreateInstanceOpen = true;

        await PrepareInlineCreateDefaultsAsync();
    }

    [RelayCommand]
    private void CloseInlineCreateInstance()
    {
        CancelInlineCreateWork();
        IsInlineCreateInstanceOpen = false;
        InlineCreateError = null;
        IsLoadingInlineCompat = false;
        IsLoadingInlineLoader = false;
    }

    private void CancelInlineCreateWork()
    {
        try { _inlineCompatCts?.Cancel(); } catch { /* ignore */ }
        _inlineCompatCts?.Dispose();
        _inlineCompatCts = null;

        try { _inlineLoaderCts?.Cancel(); } catch { /* ignore */ }
        _inlineLoaderCts?.Dispose();
        _inlineLoaderCts = null;
    }

    private async Task PrepareInlineCreateDefaultsAsync()
    {
        if (ModalProject is null)
            return;

        CancelInlineCreateWork();
        var cts = new CancellationTokenSource();
        _inlineCompatCts = cts;

        var hit = ModalProject.Hit;
        var projectKey = $"{hit.Platform}:{hit.ProjectId}:{hit.ContentType}";
        IsLoadingInlineCompat = true;
        InlineCreateError = null;
        InlineCompatHint = null;

        try
        {
            if (!string.Equals(_cachedCompatProjectKey, projectKey, StringComparison.OrdinalIgnoreCase))
            {
                var allVersions = await _catalogService.GetVersionsAsync(
                    hit.Platform,
                    hit.ProjectId,
                    minecraftVersion: null,
                    loaderType: null,
                    contentType: hit.ContentType,
                    ct: cts.Token);

                if (cts.IsCancellationRequested)
                    return;

                _inlineCompatMap = BuildInlineCompatibilityMap(allVersions, hit.ContentType);
                _cachedCompatProjectKey = projectKey;
            }

            var orderedCompatVersions = SortMinecraftVersionsNewestFirst(_inlineCompatMap.Keys);
            var fallbackReleases = _mojangReleaseOrder.Count > 0
                ? _mojangReleaseOrder
                : AvailableVersions.Where(v => !string.Equals(v, _allVersionsLabel, StringComparison.Ordinal)).ToList();

            var mcList = new List<string>();
            if (hit.ContentType == ModContentType.Mod && orderedCompatVersions.Count > 0)
            {
                mcList.AddRange(orderedCompatVersions);
                InlineCompatHint = L(
                    $"Показаны версии, совместимые с «{hit.Title}»",
                    $"Showing versions compatible with \"{hit.Title}\"");
            }
            else
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var v in orderedCompatVersions)
                {
                    if (seen.Add(v))
                        mcList.Add(v);
                }
                foreach (var v in fallbackReleases)
                {
                    if (seen.Add(v))
                        mcList.Add(v);
                }
                if (orderedCompatVersions.Count > 0)
                {
                    InlineCompatHint = L(
                        $"Сначала показаны версии, совместимые с «{hit.Title}»",
                        $"Versions compatible with \"{hit.Title}\" are listed first");
                }
            }

            _suppressInlineEvents = true;
            try
            {
                InlineMcVersions.Clear();
                foreach (var v in mcList)
                    InlineMcVersions.Add(v);

                string? chosenMc = null;
                if (SelectedMinecraftVersion != _allVersionsLabel &&
                    mcList.Contains(SelectedMinecraftVersion, StringComparer.OrdinalIgnoreCase))
                {
                    chosenMc = mcList.First(v => string.Equals(v, SelectedMinecraftVersion, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    chosenMc = mcList.FirstOrDefault();
                }

                InlineSelectedMcVersion = chosenMc;
                UpdateInlineLoadersForSelectedMc(chosenMc);
            }
            finally
            {
                _suppressInlineEvents = false;
            }

            OnPropertyChanged(nameof(InlineSuggestedName));
            await ValidateInlineLoaderAsync();
        }
        catch (OperationCanceledException)
        {
            // Cancelled by closing modal or switching project
        }
        catch (Exception ex)
        {
            if (_inlineCompatCts == cts)
                InlineCreateError = L($"Не удалось загрузить совместимые версии: {ex.Message}", $"Failed to load compatible versions: {ex.Message}");
        }
        finally
        {
            if (_inlineCompatCts == cts)
            {
                IsLoadingInlineCompat = false;
                OnPropertyChanged(nameof(CanCreateInlineInstance));
            }
        }
    }

    private void UpdateInlineLoadersForSelectedMc(string? mcVersion)
    {
        var contentType = ModalProject?.Hit.ContentType ?? ModContentType.Mod;
        var prevLoader = InlineSelectedLoader;

        var loaders = new List<ModLoaderType>();
        if (contentType == ModContentType.Mod)
        {
            if (!string.IsNullOrWhiteSpace(mcVersion) &&
                _inlineCompatMap.TryGetValue(mcVersion, out var supported) &&
                supported.Count > 0)
            {
                loaders.AddRange(supported);
            }
            else
            {
                loaders.AddRange([ModLoaderType.Fabric, ModLoaderType.NeoForge, ModLoaderType.Forge, ModLoaderType.Quilt]);
            }
        }
        else
        {
            loaders.AddRange([ModLoaderType.Vanilla, ModLoaderType.Fabric, ModLoaderType.Quilt, ModLoaderType.NeoForge, ModLoaderType.Forge]);
        }

        var wasSuppressed = _suppressInlineEvents;
        _suppressInlineEvents = true;
        try
        {
            if (!InlineAvailableLoaders.SequenceEqual(loaders))
            {
                InlineAvailableLoaders.Clear();
                foreach (var l in loaders)
                    InlineAvailableLoaders.Add(l);
            }

            if (prevLoader is { } prev && loaders.Contains(prev))
            {
                InlineSelectedLoader = prev;
            }
            else if (SelectedLoader != _anyLoaderLabel &&
                     Enum.TryParse<ModLoaderType>(SelectedLoader, out var filterLoader) &&
                     loaders.Contains(filterLoader))
            {
                InlineSelectedLoader = filterLoader;
            }
            else if (contentType == ModContentType.ShaderPack && loaders.Contains(ModLoaderType.Fabric))
            {
                InlineSelectedLoader = ModLoaderType.Fabric;
            }
            else
            {
                InlineSelectedLoader = loaders.Count > 0 ? loaders[0] : (ModLoaderType?)null;
            }
        }
        finally
        {
            _suppressInlineEvents = wasSuppressed;
        }

        OnPropertyChanged(nameof(InlineSuggestedName));
    }

    private async Task ValidateInlineLoaderAsync()
    {
        try { _inlineLoaderCts?.Cancel(); } catch { /* ignore */ }
        _inlineLoaderCts?.Dispose();
        var cts = new CancellationTokenSource();
        _inlineLoaderCts = cts;

        _resolvedInlineLoaderVersion = null;
        InlineCreateError = null;
        OnPropertyChanged(nameof(CanCreateInlineInstance));

        var mcVer = InlineSelectedMcVersion;
        if (string.IsNullOrWhiteSpace(mcVer) || InlineSelectedLoader is not { } loader)
            return;

        if (loader == ModLoaderType.Vanilla)
        {
            OnPropertyChanged(nameof(CanCreateInlineInstance));
            return;
        }

        IsLoadingInlineLoader = true;
        try
        {
            var builds = await _modLoaderService.GetAvailableVersionsAsync(loader, mcVer, includeUnstable: true, cts.Token);
            if (cts.IsCancellationRequested || loader != InlineSelectedLoader || mcVer != InlineSelectedMcVersion)
                return;

            var chosen = builds.FirstOrDefault(b => b.IsStable)?.Version ?? builds.FirstOrDefault()?.Version;
            if (string.IsNullOrWhiteSpace(chosen))
            {
                InlineCreateError = L(
                    $"Загрузчик {loader} недоступен для Minecraft {mcVer}. Выберите другую версию или загрузчик.",
                    $"{loader} is not available for Minecraft {mcVer}. Pick another version or loader.");
            }
            else
            {
                _resolvedInlineLoaderVersion = chosen;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (Exception ex)
        {
            if (_inlineLoaderCts == cts)
                InlineCreateError = L($"Ошибка проверки загрузчика: {ex.Message}", $"Loader check failed: {ex.Message}");
        }
        finally
        {
            if (_inlineLoaderCts == cts)
            {
                IsLoadingInlineLoader = false;
                OnPropertyChanged(nameof(CanCreateInlineInstance));
            }
        }
    }

    [RelayCommand]
    private async Task CreateInlineInstanceAsync()
    {
        if (!CanCreateInlineInstance || IsCreatingInlineInstance)
            return;

        var mcVer = InlineSelectedMcVersion?.Trim();
        if (string.IsNullOrWhiteSpace(mcVer) || InlineSelectedLoader is not { } loader)
            return;

        if (loader != ModLoaderType.Vanilla && string.IsNullOrWhiteSpace(_resolvedInlineLoaderVersion))
            return;

        IsCreatingInlineInstance = true;
        InlineCreateError = null;

        try
        {
            var finalName = string.IsNullOrWhiteSpace(InlineInstanceName)
                ? InlineSuggestedName
                : InlineInstanceName.Trim();

            var folderName = _pathService.ResolveUniqueInstanceFolderName(finalName);
            var instance = new Instance
            {
                Name = finalName,
                FolderName = folderName,
                MinecraftVersion = mcVer,
                LoaderType = loader,
                LoaderVersion = loader == ModLoaderType.Vanilla ? null : _resolvedInlineLoaderVersion,
                IconPath = IsometricVoxelIconEngine.GenerateRandomVoxelKey(),
                SortOrder = AvailableInstances.Count,
                SyncSettingsEnabled = true,
                Overrides = new InstanceSettingsOverride(),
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
            await _onLibraryChanged();

            var updatedInstances = await _instanceRepository.GetAllInstancesAsync();
            Instance? createdInList;

            _suppressModalReload = true;
            try
            {
                AvailableInstances.Clear();
                foreach (var inst in updatedInstances)
                    AvailableInstances.Add(inst);

                createdInList = AvailableInstances.FirstOrDefault(i => i.Id == instance.Id) ?? instance;
                IsInlineCreateInstanceOpen = false;
                InlineInstanceName = string.Empty;
                ModalSelectedInstance = createdInList;
            }
            finally
            {
                _suppressModalReload = false;
            }

            RebuildModalDatapackTargets(createdInList);
            OnPropertyChanged(nameof(ShowModalDatapackTargetPicker));

            if (IsInstallModalOpen && ModalProject is not null)
                await LoadModalVersionsAsync(ModalProject.Hit, createdInList);
        }
        catch (Exception ex)
        {
            InlineCreateError = L($"Не удалось создать сборку: {ex.Message}", $"Failed to create instance: {ex.Message}");
        }
        finally
        {
            IsCreatingInlineInstance = false;
        }
    }

    private static Dictionary<string, List<ModLoaderType>> BuildInlineCompatibilityMap(
        IReadOnlyList<ModVersionFile> versions,
        ModContentType contentType)
    {
        var raw = new Dictionary<string, HashSet<ModLoaderType>>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in versions)
        {
            foreach (var gv in v.GameVersions)
            {
                if (!IsLikelyMinecraftVersion(gv))
                    continue;

                if (!raw.TryGetValue(gv, out var set))
                {
                    set = [];
                    raw[gv] = set;
                }

                foreach (var loader in v.Loaders)
                {
                    if (contentType == ModContentType.Mod && loader == ModLoaderType.Vanilla)
                        continue;
                    set.Add(loader);
                }
            }
        }

        ModLoaderType[] preferredOrder =
        [
            ModLoaderType.Fabric,
            ModLoaderType.NeoForge,
            ModLoaderType.Forge,
            ModLoaderType.Quilt,
            ModLoaderType.Vanilla
        ];

        var result = new Dictionary<string, List<ModLoaderType>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (mcVer, set) in raw)
        {
            var ordered = preferredOrder.Where(set.Contains).ToList();
            if (contentType == ModContentType.Mod && ordered.Count == 0)
                continue;
            result[mcVer] = ordered;
        }

        return result;
    }

    private static bool IsLikelyMinecraftVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        if (trimmed.Length is < 3 or > 20 || trimmed.Contains(' '))
            return false;

        if (!char.IsDigit(trimmed[0]))
            return false;

        return trimmed.Contains('.') || trimmed.Contains('w') || trimmed.Contains('W');
    }

    private List<string> SortMinecraftVersionsNewestFirst(IEnumerable<string> versions)
    {
        var rankMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _mojangReleaseOrder.Count; i++)
            rankMap[_mojangReleaseOrder[i]] = i;

        return versions
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(v => rankMap.TryGetValue(v, out var idx) ? 0 : 1)
            .ThenBy(v => rankMap.TryGetValue(v, out var idx) ? idx : int.MaxValue)
            .ThenByDescending(v => ParseSortableVersionKey(v))
            .ThenByDescending(v => v, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static (int Major, int Minor, int Patch) ParseSortableVersionKey(string version)
    {
        var core = version.Split(['-', '+'], 2)[0];
        var parts = core.Split('.');
        var major = parts.Length > 0 && int.TryParse(parts[0], out var m) ? m : 0;
        var minor = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 0;
        var patch = parts.Length > 2 && int.TryParse(parts[2], out var p) ? p : 0;
        return (major, minor, patch);
    }

    private async Task LoadModalVersionsAsync(ModSearchHit hit, Instance? instance)
    {
        _versionsCts?.Cancel();
        _versionsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _versionsCts = cts;

        IsLoadingModalVersions = true;
        ModalVersions.Clear();
        OnPropertyChanged(nameof(HasModalVersions));
        OnPropertyChanged(nameof(ShowModalNoVersions));

        try
        {
            var mcVer = hit.ContentType == ModContentType.Modpack
                ? (SelectedMinecraftVersion == _allVersionsLabel ? null : SelectedMinecraftVersion)
                : instance?.MinecraftVersion;

            var loader = hit.ContentType == ModContentType.Modpack
                ? (ModLoaderType?)null
                : instance?.LoaderType;

            var versions = await _catalogService.GetVersionsAsync(hit.Platform, hit.ProjectId, mcVer, loader, hit.ContentType, cts.Token);
            if (cts.IsCancellationRequested) return;

            foreach (var v in versions.Take(35))
                ModalVersions.Add(new CatalogVersionRowViewModel(v));
        }
        catch
        {
            // Show empty
        }
        finally
        {
            if (_versionsCts == cts)
            {
                IsLoadingModalVersions = false;
                OnPropertyChanged(nameof(HasModalVersions));
                OnPropertyChanged(nameof(ShowModalNoVersions));
            }
        }
    }

    [RelayCommand]
    private async Task InstallSpecificVersionAsync(CatalogVersionRowViewModel versionRow)
    {
        if (ModalProject is null || IsBusyInstalling)
            return;

        var item = ModalProject;
        var targetInst = ModalSelectedInstance;
        var packName = ModpackCustomName;
        var datapackSubDir = item.Hit.ContentType == ModContentType.DataPack
            ? ModalSelectedDatapackTarget?.RelativeSubDir
            : null;
        IsInstallModalOpen = false;

        if (item.Hit.ContentType == ModContentType.Modpack)
        {
            await InstallModpackCoreAsync(item, versionRow.Version, packName);
            return;
        }

        if (targetInst is null)
        {
            InstallStatusIsError = true;
            InstallStatusText = L("Сначала создайте хотя бы одну сборку Minecraft.", "Create at least one Minecraft instance first.");
            return;
        }

        await InstallIntoInstanceCoreAsync(targetInst, item, versionRow.Version, datapackSubDir);
    }

    [RelayCommand]
    private void DismissInstallStatus()
    {
        _installStatusDismissCts?.Cancel();
        InstallStatusText = null;
        InstallStatusIsError = false;
    }

    private void ScheduleInstallStatusAutoClear(int delayMs = 5000)
    {
        _installStatusDismissCts?.Cancel();
        var cts = new CancellationTokenSource();
        _installStatusDismissCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, cts.Token);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!cts.IsCancellationRequested && !IsBusyInstalling && !InstallStatusIsError)
                        InstallStatusText = null;
                });
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer status
            }
        });
    }

    private async Task InstallIntoInstanceCoreAsync(
        Instance targetInstance,
        CatalogHitItemViewModel item,
        ModVersionFile? specificVersion,
        string? targetSubDirectory = null)
    {
        _installStatusDismissCts?.Cancel();
        item.IsInstalling = true;
        IsBusyInstalling = true;
        InstallStatusIsError = false;
        InstallStatusText = L($"Установка «{item.Title}» в «{targetInstance.Name}»...", $"Installing \"{item.Title}\" into \"{targetInstance.Name}\"...");

        try
        {
            HashSet<string>? beforeKeys = null;
            if (_targetInstance is null)
            {
                var beforeMods = await _modRepository.GetByInstanceAsync(targetInstance.Id);
                beforeKeys = beforeMods
                    .Where(m => !string.IsNullOrWhiteSpace(m.ProjectId))
                    .Select(m => $"{m.Platform}:{m.ProjectId}")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            var progress = new Progress<string>(msg => InstallStatusText = msg);
            var res = await _catalogService.InstallContentAsync(targetInstance, item.Hit, specificVersion, progress, targetSubDirectory);

            if (res.BlockedDownloads.Count > 0)
            {
                OpenBlockedDownloadsModal(targetInstance, res.BlockedDownloads);
            }

            if (res.Succeeded)
            {
                _lastInstalledTargetInstance = targetInstance;
                var targetModsAfter = await _modRepository.GetByInstanceAsync(targetInstance.Id);
                var targetInstalledKeys = targetModsAfter
                    .Where(m => !string.IsNullOrWhiteSpace(m.ProjectId))
                    .Select(m => $"{m.Platform}:{m.ProjectId}")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (_targetInstance is not null)
                {
                    if (string.Equals(targetInstance.Id, _targetInstance.Id, StringComparison.Ordinal))
                        await RefreshInstalledLookupAsync();
                }
                else
                {
                    item.IsInstalled = true;
                    foreach (var key in targetInstalledKeys)
                    {
                        if (beforeKeys is null || !beforeKeys.Contains(key))
                        {
                            foreach (var sr in SearchResults)
                            {
                                if (string.Equals($"{sr.Platform}:{sr.ProjectId}", key, StringComparison.OrdinalIgnoreCase))
                                    sr.IsInstalled = true;
                            }
                            foreach (var opt in OptionalDependencies)
                            {
                                if (string.Equals($"{opt.Platform}:{opt.ProjectId}", key, StringComparison.OrdinalIgnoreCase))
                                    opt.IsInstalled = true;
                            }
                            foreach (var aiRow in AiVerifiedMods)
                            {
                                if (string.Equals($"{aiRow.HitVm.Platform}:{aiRow.HitVm.ProjectId}", key, StringComparison.OrdinalIgnoreCase))
                                    aiRow.HitVm.IsInstalled = true;
                            }
                        }
                    }
                }

                InstallStatusIsError = false;
                InstallStatusText = res.Message;
                ScheduleInstallStatusAutoClear();

                if (res.OptionalDependencies.Count > 0 && res.BlockedDownloads.Count == 0)
                {
                    OptionalDependencies.Clear();
                    foreach (var opt in res.OptionalDependencies)
                    {
                        var alreadyInstalled = targetInstalledKeys.Contains($"{opt.Platform}:{opt.ProjectId}");
                        OptionalDependencies.Add(new CatalogHitItemViewModel(opt, alreadyInstalled));
                    }
                    IsOptionalDepsModalOpen = true;
                    _ = LoadHitIconsAsync(OptionalDependencies.ToList(), EnsureIconLoadToken());
                }
            }
            else if (res.BlockedDownloads.Count == 0)
            {
                InstallStatusIsError = true;
                InstallStatusText = res.Message ?? "Установка не выполнена.";
            }
        }
        catch (Exception ex)
        {
            InstallStatusIsError = true;
            InstallStatusText = $"Ошибка установки «{item.Title}»: {ex.Message}";
        }
        finally
        {
            item.IsInstalling = false;
            IsBusyInstalling = false;
        }
    }

    private async Task InstallModpackCoreAsync(CatalogHitItemViewModel item, ModVersionFile? specificVersion, string? customName)
    {
        _installStatusDismissCts?.Cancel();
        item.IsInstalling = true;
        IsBusyInstalling = true;
        InstallStatusIsError = false;
        InstallStatusText = $"Установка модпака «{item.Title}»...";

        try
        {
            var progress = new Progress<string>(msg => InstallStatusText = msg);
            var res = await _catalogService.InstallModpackAsync(item.Hit, specificVersion, customName, progress);
            await _onLibraryChanged();

            InstallStatusIsError = false;
            InstallStatusText = L(
                $"Сборка «{res.CreatedInstance.Name}» успешно импортирована (установлено файлов: {res.InstalledFilesCount}).",
                $"Instance \"{res.CreatedInstance.Name}\" imported successfully ({res.InstalledFilesCount} files installed).");
            ScheduleInstallStatusAutoClear();

            if (res.BlockedDownloads.Count > 0)
                OpenBlockedDownloadsModal(res.CreatedInstance, res.BlockedDownloads);
        }
        catch (Exception ex)
        {
            InstallStatusIsError = true;
            InstallStatusText = $"Ошибка установки модпака: {ex.Message}";
        }
        finally
        {
            item.IsInstalling = false;
            IsBusyInstalling = false;
        }
    }

    [RelayCommand]
    private async Task InstallOptionalDependencyAsync(CatalogHitItemViewModel optItem)
    {
        var target = _lastInstalledTargetInstance ?? ModalSelectedInstance ?? _targetInstance ?? AvailableInstances.FirstOrDefault();
        if (target is null) return;

        await InstallIntoInstanceCoreAsync(target, optItem, null);
    }

    public bool HasMultipleBlockedDownloads => BlockedDownloads.Count > 1;

    private void OpenBlockedDownloadsModal(Instance targetInstance, IReadOnlyList<BlockedCurseForgeDownload> blocked)
    {
        BlockedTargetInstance = targetInstance;
        BlockedModalStatus = null;
        BlockedDownloads.Clear();
        foreach (var b in blocked)
            BlockedDownloads.Add(b);
        OnPropertyChanged(nameof(HasMultipleBlockedDownloads));
        IsBlockedModalOpen = true;
    }

    [RelayCommand]
    private void OpenBlockedInBrowser(BlockedCurseForgeDownload item)
    {
        _dialogService.OpenUrlInBrowser(item.BrowserDownloadUrl);
    }

    [RelayCommand]
    private void OpenAllBlockedInBrowser()
    {
        foreach (var item in BlockedDownloads.ToList())
            _dialogService.OpenUrlInBrowser(item.BrowserDownloadUrl);
    }

    [RelayCommand]
    private async Task ImportBlockedFromDownloadsAsync(BlockedCurseForgeDownload item)
    {
        if (BlockedTargetInstance is null) return;

        var downloadsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var exactPath = Path.Combine(downloadsDir, item.FileName);
        string? chosenFile = File.Exists(exactPath) ? exactPath : null;

        if (chosenFile is null)
        {
            var picked = await _dialogService.PickModJarFilesAsync($"Выберите скачанный файл «{item.FileName}»");
            chosenFile = picked.FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(chosenFile))
        {
            BlockedModalStatus = $"Файл «{item.FileName}» не найден в папке «Загрузки». Скачайте его через браузер и нажмите кнопку ещё раз.";
            return;
        }

        try
        {
            await _catalogService.CompleteManualCurseForgeImportAsync(BlockedTargetInstance, item, chosenFile);
            if (_targetInstance is not null && string.Equals(BlockedTargetInstance.Id, _targetInstance.Id, StringComparison.Ordinal))
            {
                await RefreshInstalledLookupAsync();
            }
            else if (_targetInstance is null)
            {
                _installedProjectKeys.Add($"{ModPlatform.CurseForge}:{item.ProjectId}");
                SyncInstalledBadgesOnVisibleItems();
            }
            BlockedDownloads.Remove(item);
            OnPropertyChanged(nameof(HasMultipleBlockedDownloads));
            BlockedModalStatus = $"Файл «{item.FileName}» успешно импортирован!";
            if (BlockedDownloads.Count == 0)
            {
                IsBlockedModalOpen = false;
                InstallStatusIsError = false;
                InstallStatusText = $"Импорт из Загрузок завершён ({item.ProjectTitle}).";
            }
        }
        catch (Exception ex)
        {
            BlockedModalStatus = $"Ошибка импорта: {ex.Message}";
        }
    }

    [RelayCommand]
    private void CloseAllCatalogModals()
    {
        _aiRecommendCts?.Cancel();
        _versionsCts?.Cancel();
        CancelInlineCreateWork();
        IsInlineCreateInstanceOpen = false;
        InlineCreateError = null;
        IsInstallModalOpen = false;
        IsOptionalDepsModalOpen = false;
        IsBlockedModalOpen = false;
        IsAiModFinderOpen = false;
    }

    // Optional AI mod finder (verified via Modrinth API v2)

    [RelayCommand]
    private async Task OpenAiModFinderAsync()
    {
        await RefreshAvailableInstancesAsync();
        AiTargetInstance = _targetInstance ?? AvailableInstances.FirstOrDefault();
        AiErrorText = null;
        OnPropertyChanged(nameof(AiContextBadge));
        IsAiModFinderOpen = true;
    }

    [RelayCommand]
    private async Task RunAiModRecommendationAsync()
    {
        if (IsAiRecommending)
            return;

        var prompt = AiPromptText.Trim();
        if (string.IsNullOrWhiteSpace(prompt))
            return;

        _aiRecommendCts?.Cancel();
        var cts = new CancellationTokenSource();
        _aiRecommendCts = cts;

        IsAiRecommending = true;
        AiErrorText = null;
        AiSummaryText = null;
        AiUnmatchedNote = null;
        AiVerifiedMods.Clear();

        try
        {
            var target = AiTargetInstance ?? _targetInstance;
            var mcVer = target?.MinecraftVersion
                ?? (SelectedMinecraftVersion == _allVersionsLabel ? "1.21.4" : SelectedMinecraftVersion);
            var loader = target?.LoaderType ?? SelectedLoader switch
            {
                "Quilt" => ModLoaderType.Quilt,
                "Forge" => ModLoaderType.Forge,
                "NeoForge" => ModLoaderType.NeoForge,
                _ => ModLoaderType.Fabric
            };

            var result = await _aiClient.RecommendVerifiedModsAsync(prompt, mcVer, loader, cts.Token);
            if (cts.IsCancellationRequested)
                return;

            AiSummaryText = result.Summary;
            var hitVms = new List<CatalogHitItemViewModel>();
            foreach (var item in result.VerifiedMods)
            {
                var isInst = _installedProjectKeys.Contains($"{item.VerifiedMod.Platform}:{item.VerifiedMod.ProjectId}");
                var vm = new CatalogHitItemViewModel(item.VerifiedMod, isInst);
                hitVms.Add(vm);
                AiVerifiedMods.Add(new AiRecommendedModRowViewModel(item.Reason, vm));
            }

            if (result.UnmatchedSuggestions.Count > 0)
                AiUnmatchedNote = $"Не найдено на Modrinth для {mcVer}: {string.Join(", ", result.UnmatchedSuggestions)}";

            _ = LoadHitIconsAsync(hitVms, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Cancelled
        }
        catch (Exception ex)
        {
            AiErrorText = ex.Message;
        }
        finally
        {
            if (_aiRecommendCts == cts)
                IsAiRecommending = false;
        }
    }

    [RelayCommand]
    private async Task InstallAiRecommendedModAsync(AiRecommendedModRowViewModel row)
    {
        var target = AiTargetInstance ?? _targetInstance ?? AvailableInstances.FirstOrDefault();
        if (target is null)
        {
            AiErrorText = "Создайте хотя бы одну сборку перед установкой модов.";
            return;
        }

        await InstallIntoInstanceCoreAsync(target, row.HitVm, specificVersion: null);
    }

    [RelayCommand]
    private void OpenSettingsIntegrations() => _onOpenSettingsIntegrations();

    [RelayCommand]
    private void OpenProjectWebPage(CatalogHitItemViewModel item)
    {
        if (!string.IsNullOrWhiteSpace(item.Hit.ProjectUrl))
            _dialogService.OpenUrlInBrowser(item.Hit.ProjectUrl);
    }

    [RelayCommand]
    private void SelectContentType(string typeName)
    {
        if (Enum.TryParse<ModContentType>(typeName, out var ct))
        {
            if (HasTargetInstance && ct == ModContentType.Modpack)
                return;
            SelectedContentType = ct;
        }
    }

    [RelayCommand]
    private void SelectPlatform(string indexStr)
    {
        if (int.TryParse(indexStr, out var idx))
            SelectedPlatformIndex = Math.Clamp(idx, 0, 2);
    }

    [RelayCommand]
    private void ClearTargetInstance()
    {
        _suppressSearchTrigger = true;
        try
        {
            _targetInstance = null;
            TargetInstanceName = null;
            TargetInstanceMeta = null;
            TargetInstanceIcon = null;
            SelectedMinecraftVersion = _allVersionsLabel;
            SelectedLoader = _anyLoaderLabel;
            _installedProjectKeys.Clear();
            OnPropertyChanged(nameof(HasTargetInstance));
        }
        finally
        {
            _suppressSearchTrigger = false;
        }

        _ = ExecuteSearchAsync(reset: true);
    }

    [RelayCommand]
    private void ReturnToTargetInstance()
    {
        if (_targetInstance is not null)
            _onReturnToInstance(_targetInstance);
    }

    private static List<ModSearchHit> DeduplicateAllPlatformHits(
        IReadOnlyList<ModSearchHit> incoming,
        IEnumerable<ModSearchHit> alreadyLoaded)
    {
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in alreadyLoaded)
        {
            var k = NormalizeDedupeKey(existing.Title, existing.Slug);
            if (!string.IsNullOrEmpty(k))
                seenKeys.Add(k);
        }

        // Prefer Modrinth when an identical project appears on both platforms in the same page.
        var modrinthKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hit in incoming)
        {
            if (hit.Platform == ModPlatform.Modrinth)
            {
                var k = NormalizeDedupeKey(hit.Title, hit.Slug);
                if (!string.IsNullOrEmpty(k))
                    modrinthKeys.Add(k);
            }
        }

        var result = new List<ModSearchHit>(incoming.Count);
        foreach (var hit in incoming)
        {
            var key = NormalizeDedupeKey(hit.Title, hit.Slug);
            if (!string.IsNullOrEmpty(key))
            {
                if (hit.Platform == ModPlatform.CurseForge && modrinthKeys.Contains(key))
                    continue;
                if (!seenKeys.Add(key))
                    continue;
            }
            result.Add(hit);
        }

        return result;
    }

    private static string NormalizeDedupeKey(string? title, string? slug)
    {
        var source = !string.IsNullOrWhiteSpace(title) ? title : slug;
        if (string.IsNullOrWhiteSpace(source))
            return string.Empty;

        var sb = new System.Text.StringBuilder(source.Length);
        foreach (var ch in source)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }
}
