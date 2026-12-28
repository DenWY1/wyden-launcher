using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Localization;
using Wyden.UI.Rendering;
using Wyden.UI.Services;
using Wyden.UI.Themes;

namespace Wyden.UI.ViewModels;

public enum NavSection
{
    Home = 0,
    Instances = 1,
    Catalog = 2,
    Servers = 3,
    Skins = 4,
    Screenshots = 5,
    Downloads = 6,
    Settings = 7,
    ServerHost = 8
}

public sealed partial class MainWindowViewModel : ViewModelBase
{
    private readonly ILauncherDatabase _database;
    private readonly ISettingsStore _settingsStore;
    private readonly IInstanceRepository _instanceRepository;
    private readonly IAccountRepository _accountRepository;
    private readonly ISkinRepository _skinRepository;
    private readonly IPathService _pathService;
    private readonly IHttpClientFactoryService _httpFactory;
    private readonly ISecretProtector _secretProtector;
    private readonly IGameLauncher _gameLauncher;
    private readonly ISkinModService _skinModService;
    private readonly IDownloadManager _downloadManager;
    private readonly IPresenceService _presenceService;
    private readonly ISeasonalService _seasonalService;
    private readonly IThemeManager _themeManager;
    private readonly ILocalizationService _localization;
    private readonly IPlatformDialogService _dialogService;

    private List<InstanceCardViewModel> _instanceCards = [];
    private NavSection _instanceDetailReturnSection = NavSection.Instances;
    private CancellationTokenSource? _launchCts;
    private string? _launchingInstanceId;
    private bool _hasActiveDownloadTasks;
    private bool _hasUnacknowledgedCrash;
    private string? _lastCrashedInstanceId;
    private int _lastCrashExitCode;
    private bool _isWindowFocused = true;
    private bool _isWindowMinimized;

    public event EventHandler<LauncherWindowBehavior>? WindowActionRequested;
    public event EventHandler? RestoreWindowRequested;

    public MainWindowViewModel(
        ILauncherDatabase database,
        ISettingsStore settingsStore,
        IInstanceRepository instanceRepository,
        IAccountRepository accountRepository,
        ISkinRepository skinRepository,
        IServerRepository serverRepository,
        IServerPinger serverPinger,
        IPathService pathService,
        IHttpClientFactoryService httpFactory,
        ISecretProtector secretProtector,
        IGameLauncher gameLauncher,
        ISkinModService skinModService,
        IDownloadManager downloadManager,
        IPresenceService presenceService,
        IJavaManager javaManager,
        IMinecraftVersionCatalog versionCatalog,
        IModLoaderService modLoaderService,
        IModManagementService modManagementService,
        IContentCatalogService catalogService,
        IModRepository modRepository,
        IInstanceManifestService manifestService,
        ISettingsSyncService settingsSync,
        IInstanceImporter instanceImporter,
        IBackupService backupService,
        IInstanceSnapshotService snapshotService,
        IModBisectService modBisectService,
        ILocalServerHostService localServerHostService,
        ICrashAnalyzer crashAnalyzer,
        IAiAssistantClient aiAssistantClient,
        IMicrosoftAuthService microsoftAuth,
        IYggdrasilAuthService yggdrasilAuth,
        IMinecraftProfileService profileService,
        ISeasonalService seasonalService,
        IUpdateCheckService updateCheckService,
        IThemeManager themeManager,
        ILocalizationService localization,
        IPlatformDialogService dialogService)
    {
        _database = database;
        _settingsStore = settingsStore;
        _instanceRepository = instanceRepository;
        _accountRepository = accountRepository;
        _skinRepository = skinRepository;
        _pathService = pathService;
        _httpFactory = httpFactory;
        _secretProtector = secretProtector;
        _gameLauncher = gameLauncher;
        _skinModService = skinModService;
        _downloadManager = downloadManager;
        _presenceService = presenceService;
        _seasonalService = seasonalService;
        _themeManager = themeManager;
        _localization = localization;
        _dialogService = dialogService;

        IsometricVoxelIconEngine.InitializeMinecraftDirectories(pathService.VersionsDirectory, pathService.CacheDirectory);

        IconEditor = new IconEditorViewModel(pathService, dialogService, instanceRepository, modRepository, catalogService);

        CrashAnalyzer = new CrashAnalyzerViewModel(
            crashAnalyzer,
            aiAssistantClient,
            gameLauncher,
            dialogService,
            () => { Navigate(NavSection.Settings); Settings!.ActiveTabIndex = 4; },
            instanceId => _ = OpenInstanceModsByIdAsync(instanceId),
            instanceId => _ = OpenInstanceModBisectByIdAsync(instanceId));

        HomeInstances = new HomeInstancesViewModel(
            instanceRepository,
            settingsStore,
            pathService,
            dialogService,
            versionCatalog,
            modLoaderService,
            modManagementService,
            manifestService,
            instanceImporter,
            IconEditor,
            SelectInstance,
            LaunchSpecificInstance,
            (card, tab) => _ = OpenInstanceDetailAsync(card.Model, tab, NavSection.Instances),
            ReloadLibraryAsync);

        InstanceDetail = new InstanceDetailViewModel(
            instanceRepository,
            pathService,
            dialogService,
            versionCatalog,
            modLoaderService,
            modManagementService,
            catalogService,
            modRepository,
            manifestService,
            settingsStore,
            backupService,
            snapshotService,
            modBisectService,
            IconEditor,
            () => Navigate(_instanceDetailReturnSection),
            inst => LaunchByModel(inst),
            instId => _ = CancelOrStopInstanceByIdAsync(instId),
            OpenCatalogForInstance,
            instId => _ = CrashAnalyzer.AnalyzeAndOpenAsync(instId, 0),
            ReloadLibraryAsync);

        JoinServerModal = new JoinServerModalViewModel(
            serverRepository,
            (srv, instCard) => _ = LaunchInstanceInternalAsync(instCard.Model, srv.Address, srv.Port),
            () => { Navigate(NavSection.Instances); HomeInstances.OpenCreateModalCommand.Execute(null); },
            () =>
            {
                Servers?.RefreshLinkedInstanceLabels();
                return Task.CompletedTask;
            });

        SkinModLaunchModal = new SkinModLaunchModalViewModel(
            skinModService,
            (inst, host, port) => LaunchInstanceInternalAsync(inst, host, port, skipSkinModCheck: true));

        HomeShowcase = new HomeShowcaseViewModel(
            pathService,
            settingsStore,
            dialogService,
            serverRepository,
            serverPinger,
            localization,
            SelectInstance,
            () => _ = RequestLaunchAsync(),
            () => Navigate(NavSection.Instances),
            tab => { if (SelectedInstance is not null) _ = OpenInstanceDetailAsync(SelectedInstance.Model, tab, NavSection.Home); else Navigate(NavSection.Instances); },
            () => { if (SelectedInstance is not null) OpenCatalogForInstance(SelectedInstance.Model, ModContentType.Mod); else Navigate(NavSection.Catalog); },
            () => { Navigate(NavSection.Instances); HomeInstances.OpenCreateModalCommand.Execute(null); },
            () => { Navigate(NavSection.Instances); HomeInstances.OpenImportModalCommand.Execute(null); },
            () => Navigate(NavSection.Catalog),
            () => _ = OpenAccountsModalAsync(),
            () => Navigate(NavSection.Skins),
            () => _ = Skins!.ImportSkinPngCommand.ExecuteAsync(null),
            () => Skins!.ToggleActiveCapeAsync(),
            () => Navigate(NavSection.Servers),
            () => Navigate(NavSection.Downloads),
            () => _ = CancelOrStopActiveAsync(),
            srv => JoinServerModal.OpenFromQuickServer(srv, _instanceCards, SelectedInstance),
            () => Servers!.ReloadFromDbAsync());

        Settings = new SettingsViewModel(
            settingsStore,
            pathService,
            httpFactory,
            secretProtector,
            catalogService,
            instanceRepository,
            settingsSync,
            javaManager,
            updateCheckService,
            presenceService,
            themeManager,
            localization,
            dialogService,
            HandleHomeModeSettingChanged,
            () => Navigate(NavSection.ServerHost));

        Accounts = new AccountsViewModel(
            accountRepository,
            skinRepository,
            pathService,
            microsoftAuth,
            yggdrasilAuth,
            dialogService,
            localization,
            ReloadAccountsAsync);
        Skins = new SkinsViewModel(
            skinRepository,
            accountRepository,
            pathService,
            dialogService,
            profileService,
            HandleAppearanceChanged,
            () => _ = OpenAccountsModalAsync());
        Screenshots = new ScreenshotsViewModel(instanceRepository, pathService, dialogService, localization);
        Catalog = new CatalogViewModel(
            catalogService,
            instanceRepository,
            modRepository,
            versionCatalog,
            modLoaderService,
            manifestService,
            pathService,
            aiAssistantClient,
            dialogService,
            localization,
            inst => _ = OpenInstanceDetailAsync(inst, 0),
            () => { Navigate(NavSection.Settings); Settings.ActiveTabIndex = 4; },
            ReloadLibraryAsync);
        Servers = new ServersViewModel(
            serverRepository,
            serverPinger,
            dialogService,
            localization,
            card => JoinServerModal.OpenFromServerCard(card, _instanceCards, SelectedInstance),
            () => HomeShowcase.ReloadServersFromDbAsync());
        Downloads = new DownloadsViewModel(
            gameLauncher,
            downloadManager,
            javaManager,
            localization,
            () => _ = CrashAnalyzer.AnalyzeAndOpenAsync(SelectedInstance?.Id ?? string.Empty, 0));
        ServerHost = new ServerHostViewModel(
            localServerHostService,
            versionCatalog,
            catalogService,
            dialogService,
            serverRepository,
            async () =>
            {
                await Servers.ReloadFromDbAsync();
                await HomeShowcase.ReloadServersFromDbAsync();
            });

        _gameLauncher.LaunchProgressChanged += (_, p) => Dispatcher.UIThread.Post(() => HandleLaunchProgress(p));
        _gameLauncher.GameExited += (_, args) => Dispatcher.UIThread.Post(() => HandleGameExited(args));
        _downloadManager.TaskUpdated += (_, _) => Dispatcher.UIThread.Post(RefreshDownloadActivity);
        Catalog.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CatalogViewModel.IsBusyInstalling))
                RefreshCompanionAndLogoState();
        };

        _localization.LanguageChanged += (_, _) => OnLanguageChanged();
        _settingsStore.SettingsChanged += (_, updated) =>
        {
            if (Dispatcher.UIThread.CheckAccess())
                RefreshSidebarStatus(updated);
            else
                Dispatcher.UIThread.Post(() => RefreshSidebarStatus(updated));
        };
        HomeShowcase.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HomeShowcaseViewModel.IsFriendsDrawerOpen))
            {
                OnPropertyChanged(nameof(ShowFriendsDrawer));
                OnPropertyChanged(nameof(ActiveFriendsDrawer));
                if (!ShowFriendsDrawer)
                    ProcessMemoryTrimmer.ScheduleDebouncedTrim(delayMs: 1800);
            }
        };
        Accounts.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AccountsViewModel.IsOpen))
            {
                OnPropertyChanged(nameof(ActiveAccountsOverlay));
                if (!Accounts.IsOpen)
                    ProcessMemoryTrimmer.ScheduleDebouncedTrim(delayMs: 1800);
            }
        };
        JoinServerModal.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(JoinServerModalViewModel.IsOpen))
            {
                OnPropertyChanged(nameof(ActiveJoinServerOverlay));
                if (!JoinServerModal.IsOpen)
                    ProcessMemoryTrimmer.ScheduleDebouncedTrim(delayMs: 1800);
            }
        };
        SkinModLaunchModal.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SkinModLaunchModalViewModel.IsOpen))
            {
                OnPropertyChanged(nameof(ActiveSkinModOverlay));
                if (!SkinModLaunchModal.IsOpen)
                    ProcessMemoryTrimmer.ScheduleDebouncedTrim(delayMs: 1800);
            }
        };
        CrashAnalyzer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CrashAnalyzerViewModel.IsOpen))
            {
                OnPropertyChanged(nameof(ActiveCrashAnalyzerOverlay));
                if (!CrashAnalyzer.IsOpen)
                    ProcessMemoryTrimmer.ScheduleDebouncedTrim(delayMs: 1800);
            }
        };
        IconEditor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IconEditorViewModel.IsOpen))
            {
                OnPropertyChanged(nameof(ActiveIconEditorOverlay));
                if (!IconEditor.IsOpen)
                {
                    IsometricVoxelIconEngine.TrimPickerCache();
                    ProcessMemoryTrimmer.ScheduleDebouncedTrim(delayMs: 1800);
                }
            }
        };
        _currentPage = HomeShowcase;
        _activeSeason = _seasonalService.ActiveSeason;
        RefreshCompanionAndLogoState();
    }

    public IconEditorViewModel IconEditor { get; }
    public JoinServerModalViewModel JoinServerModal { get; }
    public SkinModLaunchModalViewModel SkinModLaunchModal { get; }
    public CrashAnalyzerViewModel CrashAnalyzer { get; }
    public HomeInstancesViewModel HomeInstances { get; }
    public HomeShowcaseViewModel HomeShowcase { get; }
    public InstanceDetailViewModel InstanceDetail { get; }
    public CatalogViewModel Catalog { get; }
    public ServersViewModel Servers { get; }
    public SkinsViewModel Skins { get; }
    public ScreenshotsViewModel Screenshots { get; }
    public AccountsViewModel Accounts { get; }
    public DownloadsViewModel Downloads { get; }
    public SettingsViewModel Settings { get; }
    public ServerHostViewModel ServerHost { get; }

    [ObservableProperty] private ViewModelBase _currentPage;
    [ObservableProperty] private NavSection _activeSection = NavSection.Home;
    [ObservableProperty] private HomeScreenMode _homeMode = HomeScreenMode.CharacterShowcase;
    [ObservableProperty] private bool _enableWindowBlur = true;
    [ObservableProperty] private bool _enableAnimations = true;
    [ObservableProperty] private CompanionDisplayMode _companionMode = CompanionDisplayMode.Always;
    [ObservableProperty] private CompanionState _companionState = CompanionState.Idle;
    [ObservableProperty] private SeasonMode _activeSeason = SeasonMode.None;
    [ObservableProperty] private bool _showDevServerHostNav;
    [ObservableProperty] private Account? _activeAccount;
    [ObservableProperty] private WriteableBitmap? _activeHeadPreview;
    [ObservableProperty] private InstanceCardViewModel? _selectedInstance;
    [ObservableProperty] private string? _statusBannerText;

    partial void OnStatusBannerTextChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !IsLaunching)
            ScheduleAutoClear("main-banner", () => StatusBannerText = null, 4500);
        else
            CancelAutoClear("main-banner");
    }
    [ObservableProperty] private int _instancesCount;
    public bool HasInstances => InstancesCount > 0;
    partial void OnInstancesCountChanged(int value) => OnPropertyChanged(nameof(HasInstances));
    [ObservableProperty] private string _sidebarRamSummary = "4096 МБ";
    [ObservableProperty] private string _sidebarProxySummary = "Системный";

    // Active game launch and process state
    [ObservableProperty] private bool _isLaunching;
    [ObservableProperty] private bool _isSelectedInstanceRunning;
    [ObservableProperty] private string _launchStatusText = string.Empty;
    [ObservableProperty] private double _launchProgressPercent;
    [ObservableProperty] private bool _isLaunchProgressIndeterminate;

    public bool IsIdlePlayState => !IsLaunching && !IsSelectedInstanceRunning;
    public bool ShowTopLaunchStrip => IsLaunching && CurrentPage is not HomeShowcaseViewModel;
    public bool ShowFriendsDrawer => CurrentPage is HomeShowcaseViewModel && HomeShowcase.IsFriendsDrawerOpen;
    public MainWindowViewModel? ActiveFriendsDrawer => ShowFriendsDrawer ? this : null;
    public AccountsViewModel? ActiveAccountsOverlay => Accounts.IsOpen ? Accounts : null;
    public JoinServerModalViewModel? ActiveJoinServerOverlay => JoinServerModal.IsOpen ? JoinServerModal : null;
    public SkinModLaunchModalViewModel? ActiveSkinModOverlay => SkinModLaunchModal.IsOpen ? SkinModLaunchModal : null;
    public CrashAnalyzerViewModel? ActiveCrashAnalyzerOverlay => CrashAnalyzer.IsOpen ? CrashAnalyzer : null;
    public IconEditorViewModel? ActiveIconEditorOverlay => IconEditor.IsOpen ? IconEditor : null;
    public bool IsLogoCubeBusy => IsLaunching || _hasActiveDownloadTasks || Catalog.IsBusyInstalling;
    public bool AreAmbientAnimationsPaused => !_isWindowFocused || _isWindowMinimized || IsSelectedInstanceRunning || !EnableAnimations;
    public bool ShowCompanion => CompanionMode switch
    {
        CompanionDisplayMode.Disabled => false,
        CompanionDisplayMode.EventsOnly => CompanionState != CompanionState.Idle,
        _ => true
    };
    public bool IsWinterSnowActive => ActiveSeason == SeasonMode.Winter && EnableAnimations;
    public string CompanionTooltipText => CompanionState switch
    {
        CompanionState.Downloading => _localization.GetString("Loc.Companion.TooltipDownloading", "Загрузка и подготовка файлов..."),
        CompanionState.Running => _localization.GetString("Loc.Companion.TooltipRunning", "Minecraft запущен"),
        CompanionState.Crashed => _localization.GetString("Loc.Companion.TooltipCrashed", "Произошёл сбой — нажмите, чтобы открыть разбор краша"),
        _ => _localization.GetString("Loc.Companion.TooltipIdle", "Всё готово к запуску")
    };

    public string LauncherVersion => LauncherDiagnostics.CurrentVersion;

    public bool IsShowcaseHomeMode => HomeMode == HomeScreenMode.CharacterShowcase;
    public bool ShowBottomLaunchBar => CurrentPage is HomeInstancesViewModel && SelectedInstance is not null;
    public double SidebarSurfaceOpacity => (EnableWindowBlur && !Program.IsSoftwareRenderActive) ? 0.94 : 1.0;
    public double WorkspaceBaseOpacity => 1.0;

    public bool IsNavHome => ActiveSection == NavSection.Home;
    public bool IsNavInstances => ActiveSection == NavSection.Instances;
    public bool IsNavCatalog => ActiveSection == NavSection.Catalog;
    public bool IsNavServers => ActiveSection == NavSection.Servers;
    public bool IsNavSkins => ActiveSection == NavSection.Skins;
    public bool IsNavScreenshots => ActiveSection == NavSection.Screenshots;
    public bool IsNavDownloads => ActiveSection == NavSection.Downloads;
    public bool IsNavSettings => ActiveSection == NavSection.Settings;
    public bool IsNavServerHost => ActiveSection == NavSection.ServerHost;

    public string ActiveAccountName => ActiveAccount?.Username ?? "Player";

    public string ActiveAccountTypeLabel => ActiveAccount?.AccountType switch
    {
        AccountType.Microsoft => _localization.GetString("Loc.Account.Microsoft", "Microsoft"),
        AccountType.ElyBy => _localization.GetString("Loc.Account.ElyBy", "Ely.by"),
        AccountType.CustomYggdrasil => _localization.GetString("Loc.Account.Custom", "Yggdrasil"),
        _ => _localization.GetString("Loc.Account.Offline", "Оффлайн")
    };

    public string SelectedInstanceName =>
        SelectedInstance?.Name ?? _localization.GetString("Loc.Launch.NoInstance", "Сборка не выбрана");

    public string SelectedInstanceMeta =>
        SelectedInstance is null
            ? string.Empty
            : $"{SelectedInstance.FullVersionSummary}  ·  {SelectedInstance.RamLabel}";

    partial void OnCurrentPageChanged(ViewModelBase? oldValue, ViewModelBase newValue)
    {
        OnPropertyChanged(nameof(ShowBottomLaunchBar));
        OnPropertyChanged(nameof(ShowTopLaunchStrip));
        OnPropertyChanged(nameof(ShowFriendsDrawer));
        OnPropertyChanged(nameof(ActiveFriendsDrawer));

        if (oldValue is not null && !ReferenceEquals(oldValue, newValue))
        {
            Dispatcher.UIThread.Post(() => ReleaseLeftPageTransientMemory(oldValue), DispatcherPriority.Background);
            ProcessMemoryTrimmer.ScheduleDebouncedTrim(delayMs: 1200, compactLoh: true, trimWorkingSet: true, minCooldownSeconds: 2, maxDeferralMs: 2800);
        }
    }

    [RelayCommand]
    private void ToggleFriendsFromTitleBar()
    {
        if (!HomeShowcase.ShowDevSocialTab)
            return;

        if (CurrentPage is HomeShowcaseViewModel)
        {
            HomeShowcase.ToggleFriendsDrawerCommand.Execute(null);
            return;
        }

        // Navigate back to Home and ensure Friends panel is visible
        NavigateTo("Home");
        if (!HomeShowcase.IsFriendsDrawerOpen)
            HomeShowcase.ToggleFriendsDrawerCommand.Execute(null);
    }

    partial void OnIsLaunchingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsIdlePlayState));
        OnPropertyChanged(nameof(ShowTopLaunchStrip));
        HomeShowcase.IsLaunching = value;
        RefreshCompanionAndLogoState();
    }

    partial void OnIsSelectedInstanceRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(IsIdlePlayState));
        HomeShowcase.IsGameRunning = value;
        RefreshCompanionAndLogoState();
    }

    partial void OnEnableAnimationsChanged(bool value)
    {
        OnPropertyChanged(nameof(AreAmbientAnimationsPaused));
        OnPropertyChanged(nameof(IsWinterSnowActive));
        HomeShowcase.EnableAnimations = value;
        Skins.EnableAnimations = value;
    }

    partial void OnCompanionModeChanged(CompanionDisplayMode value)
    {
        OnPropertyChanged(nameof(ShowCompanion));
    }

    partial void OnCompanionStateChanged(CompanionState value)
    {
        OnPropertyChanged(nameof(ShowCompanion));
        OnPropertyChanged(nameof(CompanionTooltipText));
    }

    partial void OnActiveSeasonChanged(SeasonMode value)
    {
        OnPropertyChanged(nameof(IsWinterSnowActive));
    }

    public void SetWindowActivity(bool isFocused, bool isMinimized)
    {
        if (_isWindowFocused == isFocused && _isWindowMinimized == isMinimized)
            return;

        _isWindowFocused = isFocused;
        _isWindowMinimized = isMinimized;
        OnPropertyChanged(nameof(AreAmbientAnimationsPaused));

        if (isMinimized)
        {
            TrimInactiveTransientCaches();
            MinecraftCharacterRenderer.ReleasePooledBuffers();
            // Wait 150ms so 3D viewport detaches/disposes its buffers before compacting LOH & trimming working set
            _ = Task.Run(async () =>
            {
                await Task.Delay(150);
                if (_isWindowMinimized)
                    ProcessMemoryTrimmer.RequestTrim(compactLoh: true, trimWorkingSet: true, minCooldownSeconds: 2);
            });
        }
    }

    [RelayCommand]
    private async Task OpenCompanionCrashReportAsync()
    {
        var instId = _lastCrashedInstanceId ?? SelectedInstance?.Id ?? string.Empty;
        var exitCode = _lastCrashExitCode;
        _hasUnacknowledgedCrash = false;
        RefreshCompanionAndLogoState();

        if (!string.IsNullOrWhiteSpace(instId))
            await CrashAnalyzer.AnalyzeAndOpenAsync(instId, exitCode);
        else
            Navigate(NavSection.Downloads);
    }

    private void RefreshDownloadActivity()
    {
        var active = _downloadManager.GetRecentTasks().Any(t =>
            t.Status is DownloadTaskStatus.Running or DownloadTaskStatus.Queued);
        if (_hasActiveDownloadTasks != active)
        {
            _hasActiveDownloadTasks = active;
            RefreshCompanionAndLogoState();
        }
    }

    private void RefreshCompanionAndLogoState()
    {
        OnPropertyChanged(nameof(IsLogoCubeBusy));
        OnPropertyChanged(nameof(AreAmbientAnimationsPaused));

        if (IsSelectedInstanceRunning)
            CompanionState = CompanionState.Running;
        else if (IsLaunching || _hasActiveDownloadTasks || Catalog.IsBusyInstalling)
            CompanionState = CompanionState.Downloading;
        else if (_hasUnacknowledgedCrash)
            CompanionState = CompanionState.Crashed;
        else
            CompanionState = CompanionState.Idle;
    }

    partial void OnActiveSectionChanged(NavSection value)
    {
        OnPropertyChanged(nameof(IsNavHome));
        OnPropertyChanged(nameof(IsNavInstances));
        OnPropertyChanged(nameof(IsNavCatalog));
        OnPropertyChanged(nameof(IsNavServers));
        OnPropertyChanged(nameof(IsNavSkins));
        OnPropertyChanged(nameof(IsNavScreenshots));
        OnPropertyChanged(nameof(IsNavDownloads));
        OnPropertyChanged(nameof(IsNavSettings));
        OnPropertyChanged(nameof(IsNavServerHost));
    }

    partial void OnHomeModeChanged(HomeScreenMode value)
    {
        OnPropertyChanged(nameof(IsShowcaseHomeMode));
    }

    partial void OnEnableWindowBlurChanged(bool value)
    {
        OnPropertyChanged(nameof(SidebarSurfaceOpacity));
        OnPropertyChanged(nameof(WorkspaceBaseOpacity));
    }

    partial void OnActiveAccountChanged(Account? value)
    {
        OnPropertyChanged(nameof(ActiveAccountName));
        OnPropertyChanged(nameof(ActiveAccountTypeLabel));
        HomeShowcase.UpdateInstances(_instanceCards, SelectedInstance, value, ActiveAccountTypeLabel);
    }

    partial void OnSelectedInstanceChanged(InstanceCardViewModel? value)
    {
        OnPropertyChanged(nameof(SelectedInstanceName));
        OnPropertyChanged(nameof(SelectedInstanceMeta));
        OnPropertyChanged(nameof(ShowBottomLaunchBar));
        HomeShowcase.UpdateInstances(_instanceCards, value, ActiveAccount, ActiveAccountTypeLabel);
        SyncRunningFlags();
    }

    public async Task InitializeAsync()
    {
        var dbTask = _database.InitializeAsync();
        var settingsTask = _settingsStore.LoadAsync();
        await Task.WhenAll(dbTask, settingsTask);
        var settings = await settingsTask;

        _themeManager.Apply(settings.Theme, settings.Accent);
        _localization.SetLanguage(settings.Language);

        try
        {
            _httpFactory.ApplyProxySettings(settings.Proxy);
        }
        catch
        {
            // Keep default system handler if persisted custom proxy was invalid.
        }

        HomeMode = settings.HomeMode;
        RefreshSidebarStatus(settings);
        HomeInstances.LoadViewPreferences(settings);
        await Settings.LoadFromCurrentAsync();

        await Task.WhenAll(
            ReloadAccountsAsync(fastStartup: true),
            ReloadLibraryAsync());
        _ = HomeShowcase.InitializeServersAsync();
        _ = Settings.CheckForUpdatesSilentAsync();
        _ = _presenceService.UpdatePresenceAsync(new PresenceState(PresenceActivityKind.InLauncher));

        Navigate(HomeMode == HomeScreenMode.CharacterShowcase ? NavSection.Home : NavSection.Instances);

        // Trim one-time startup allocations (XAML parsing, SQLite init, font/asset setup) once initial frame settles
        _ = Task.Run(async () =>
        {
            await Task.Delay(2000);
            ProcessMemoryTrimmer.RequestTrim(compactLoh: true, trimWorkingSet: true, minCooldownSeconds: 0);
        });
    }

    public Task ClearPresenceOnExitAsync() =>
        _presenceService.UpdatePresenceAsync(new PresenceState(PresenceActivityKind.Offline));

    [RelayCommand]
    private async Task OpenAccountsModalAsync()
    {
        var accounts = await _accountRepository.GetAllAsync();
        await Accounts.UpdateAccountsAsync(accounts, ActiveHeadPreview);
        Accounts.OpenOverlayCommand.Execute(null);
    }

    [RelayCommand]
    private void NavigateTo(string sectionName)
    {
        if (Enum.TryParse<NavSection>(sectionName, out var section))
            Navigate(section);
    }

    public void Navigate(NavSection section)
    {
        if (section == NavSection.Home && HomeMode == HomeScreenMode.InstancesGrid)
            section = NavSection.Instances;

        ActiveSection = section;
        CurrentPage = section switch
        {
            NavSection.Home => HomeShowcase,
            NavSection.Instances => HomeInstances,
            NavSection.Catalog => Catalog,
            NavSection.Servers => Servers,
            NavSection.Skins => Skins,
            NavSection.Screenshots => Screenshots,
            NavSection.Downloads => Downloads,
            NavSection.Settings => Settings,
            NavSection.ServerHost => ServerHost,
            _ => HomeInstances
        };
        OnPropertyChanged(nameof(ShowBottomLaunchBar));

        if (section == NavSection.Screenshots)
            _ = Screenshots.RefreshAsync();
        else if (section == NavSection.Skins)
            _ = Skins.EnsureWardrobeLoadedAsync();
        else if (section == NavSection.Catalog)
            _ = Catalog.EnsureInitializedAsync();
        else if (section == NavSection.Servers)
            _ = Servers.EnsureLoadedAsync();
        else if (section == NavSection.ServerHost)
            _ = ServerHost.LoadServersAsync();
    }

    private void ReleaseLeftPageTransientMemory(ViewModelBase leftPage)
    {
        if (ReferenceEquals(CurrentPage, leftPage))
            return;

        if (leftPage is ScreenshotsViewModel)
            Screenshots.ReleaseMemory();
        else if (leftPage is SkinsViewModel)
            Skins.TrimWardrobeMemory();
        else if (leftPage is CatalogViewModel)
            Catalog.TrimMemory();
        else if (leftPage is InstanceDetailViewModel)
            InstanceDetail.TrimTransientMemory();
        else if (leftPage is ServerHostViewModel)
            ServerHost.TrimTransientMemory();

        if (CurrentPage is not HomeShowcaseViewModel and not SkinsViewModel)
            MinecraftCharacterRenderer.ReleasePooledBuffers();
    }

    private void TrimInactiveTransientCaches()
    {
        if (CurrentPage is not ScreenshotsViewModel)
            Screenshots.ReleaseMemory();
        if (CurrentPage is not SkinsViewModel)
            Skins.TrimWardrobeMemory();
        if (CurrentPage is not CatalogViewModel)
            Catalog.TrimMemory();
        if (CurrentPage is not InstanceDetailViewModel)
            InstanceDetail.TrimTransientMemory();
        if (CurrentPage is not ServerHostViewModel)
            ServerHost.TrimTransientMemory();
        if (!IconEditor.IsOpen)
            IsometricVoxelIconEngine.TrimPickerCache();
    }

    [RelayCommand]
    private void OpenUpdateSettings()
    {
        Settings.ActiveTabIndex = 6;
        Navigate(NavSection.Settings);
    }

    [RelayCommand]
    private async Task RequestLaunchAsync()
    {
        if (SelectedInstance is null)
            return;

        await LaunchInstanceInternalAsync(SelectedInstance.Model);
    }

    [RelayCommand]
    private async Task CancelOrStopActiveAsync()
    {
        if (IsLaunching && _launchCts is not null)
        {
            _launchCts.Cancel();
            return;
        }

        var runningId = SelectedInstance?.Id;
        if (!string.IsNullOrWhiteSpace(runningId) && _gameLauncher.IsRunning(runningId))
        {
            await _gameLauncher.KillAsync(runningId);
        }
        else
        {
            foreach (var id in _gameLauncher.GetRunningInstanceIds())
                await _gameLauncher.KillAsync(id);
        }

        SyncRunningFlags();
    }

    [RelayCommand]
    private void DismissStatusBanner()
    {
        StatusBannerText = null;
    }

    private void LaunchSpecificInstance(InstanceCardViewModel card)
    {
        SelectInstance(card);
        _ = LaunchInstanceInternalAsync(card.Model);
    }

    private async Task CancelOrStopInstanceByIdAsync(string instanceId)
    {
        if (IsLaunching && string.Equals(_launchingInstanceId, instanceId, StringComparison.OrdinalIgnoreCase) && _launchCts is not null)
        {
            _launchCts.Cancel();
            return;
        }

        if (_gameLauncher.IsRunning(instanceId))
        {
            await _gameLauncher.KillAsync(instanceId);
            SyncRunningFlags();
        }
    }

    private void LaunchByModel(Instance instance)
    {
        var card = _instanceCards.FirstOrDefault(c => c.Id == instance.Id);
        if (card is not null)
            SelectInstance(card);
        _ = LaunchInstanceInternalAsync(instance);
    }

    private bool _isLaunchPreflightActive;

    private async Task LaunchInstanceInternalAsync(
        Instance instance,
        string? quickPlayHost = null,
        int? quickPlayPort = null,
        bool skipSkinModCheck = false)
    {
        if (IsLaunching || _isLaunchPreflightActive)
            return;

        if (_gameLauncher.IsRunning(instance.Id))
        {
            await _gameLauncher.KillAsync(instance.Id);
            SyncRunningFlags();
            return;
        }

        var account = ActiveAccount ?? new Account
        {
            Username = "Player",
            Uuid = Wyden.Infrastructure.Storage.SqliteLauncherDatabase.GenerateOfflineUuid("Player"),
            AccountType = AccountType.Offline
        };

        if (!skipSkinModCheck)
        {
            _isLaunchPreflightActive = true;
            try
            {
                var skinCheck = await _skinModService.InspectBeforeLaunchAsync(instance, account);
                var needsPrompt = skinCheck.Kind is
                    SkinModRequirementKind.MissingOnModded or
                    SkinModRequirementKind.DisabledOnModded or
                    SkinModRequirementKind.VanillaUnsupported;

                if (needsPrompt && !_skinModService.IsPromptDismissed(skinCheck.SuppressionKey))
                {
                    SkinModLaunchModal.Open(instance, account, skinCheck, quickPlayHost, quickPlayPort);
                    return;
                }
            }
            catch (Exception ex)
            {
                LauncherDiagnostics.LogError("MainWindowViewModel.InspectSkinModBeforeLaunch", ex);
            }
            finally
            {
                _isLaunchPreflightActive = false;
            }
        }

        StatusBannerText = null;
        _hasUnacknowledgedCrash = false;
        _launchCts?.Dispose();
        _launchCts = new CancellationTokenSource();
        _launchingInstanceId = instance.Id;
        IsLaunching = true;
        LaunchProgressPercent = 0;
        IsLaunchProgressIndeterminate = true;
        LaunchStatusText = $"{instance.Name}...";
        HomeShowcase.LaunchStatusText = LaunchStatusText;
        HomeShowcase.LaunchProgressPercent = 0;
        HomeShowcase.IsLaunchProgressIndeterminate = true;
        SyncInstanceDetailLaunchState();

        if (_settingsStore.Current.AutoOpenLogsOnLaunch)
            Navigate(NavSection.Downloads);

        string? postLaunchBanner = null;
        try
        {
            var hadAuthenticIcons = IsometricVoxelIconEngine.HasAuthenticMinecraftTextures;
            var opts = new GameLaunchOptions(instance, account, quickPlayHost, quickPlayPort);
            await _gameLauncher.LaunchAsync(opts, null, _launchCts.Token);

            if (!hadAuthenticIcons)
            {
                IsometricVoxelIconEngine.InitializeMinecraftDirectories(_pathService.VersionsDirectory, _pathService.CacheDirectory);
                if (IsometricVoxelIconEngine.HasAuthenticMinecraftTextures)
                {
                    foreach (var c in _instanceCards) c.RefreshIcon();
                }
            }

            SyncRunningFlags();
            Downloads.RefreshRunningState();

            var behavior = _settingsStore.Current.WindowBehaviorOnLaunch;
            if (behavior != LauncherWindowBehavior.KeepOpen)
                WindowActionRequested?.Invoke(this, behavior);

            TrimInactiveTransientCaches();
            ProcessMemoryTrimmer.RequestTrim(compactLoh: true, trimWorkingSet: true, minCooldownSeconds: 3);
        }
        catch (OperationCanceledException)
        {
            postLaunchBanner = _localization.GetString("Loc.Launch.CancelledNotice", "Запуск отменён.");
        }
        catch (Exception ex)
        {
            postLaunchBanner = $"{_localization.GetString("Loc.Launch.ErrorPrefix", "Ошибка запуска:")} {ex.Message}";
        }
        finally
        {
            IsLaunching = false;
            _launchingInstanceId = null;
            SyncRunningFlags();
        }

        if (!string.IsNullOrWhiteSpace(postLaunchBanner))
            StatusBannerText = postLaunchBanner;
    }

    private void HandleLaunchProgress(GameLaunchProgress p)
    {
        if (_launchingInstanceId is not null && p.InstanceId != _launchingInstanceId)
            return;

        var text = string.IsNullOrWhiteSpace(p.Detail) ? p.Stage : $"{p.Stage} ({p.Detail})";
        LaunchStatusText = text;
        LaunchProgressPercent = p.Percent;
        IsLaunchProgressIndeterminate = p.IsIndeterminate;

        HomeShowcase.LaunchStatusText = text;
        HomeShowcase.LaunchProgressPercent = p.Percent;
        HomeShowcase.IsLaunchProgressIndeterminate = p.IsIndeterminate;
        SyncInstanceDetailLaunchState();
    }

    private void HandleGameExited(GameExitedEventArgs args)
    {
        SyncRunningFlags();
        Downloads.RefreshRunningState();

        if (_gameLauncher.GetRunningInstanceIds().Count == 0 &&
            _settingsStore.Current.WindowBehaviorOnLaunch != LauncherWindowBehavior.KeepOpen)
        {
            RestoreWindowRequested?.Invoke(this, EventArgs.Empty);
        }

        if (args.IsCrash)
        {
            _hasUnacknowledgedCrash = true;
            _lastCrashedInstanceId = args.InstanceId;
            _lastCrashExitCode = args.ExitCode;
            RefreshCompanionAndLogoState();
        }

        if (args.IsCrash && _settingsStore.Current.AutoOpenCrashAnalyzer)
        {
            StatusBannerText = string.Format(
                _localization.GetString("Loc.Launch.CrashExitFormat", "Minecraft завершился с кодом ошибки {0}. Подробности смотрите в Консоли игры."),
                args.ExitCode);
            _ = CrashAnalyzer.AnalyzeAndOpenAsync(args.InstanceId, args.ExitCode);
        }

        _ = ReloadLibraryAsync();
    }

    private void SyncRunningFlags()
    {
        var anySelectedRunning = SelectedInstance is not null && _gameLauncher.IsRunning(SelectedInstance.Id);
        var anyRunning = _gameLauncher.GetRunningInstanceIds().Count > 0;
        IsSelectedInstanceRunning = anySelectedRunning || anyRunning;
        SyncInstanceDetailLaunchState();
    }

    private void SyncInstanceDetailLaunchState()
    {
        InstanceDetail.UpdateLaunchState(
            IsLaunching ? _launchingInstanceId : null,
            _gameLauncher.GetRunningInstanceIds(),
            LaunchStatusText,
            LaunchProgressPercent,
            IsLaunchProgressIndeterminate);
    }

    public async Task OpenInstanceModsByIdAsync(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return;

        var inst = await _instanceRepository.GetInstanceByIdAsync(instanceId);
        if (inst is not null)
            await OpenInstanceDetailAsync(inst, initialTab: 0);
    }

    public async Task OpenInstanceModBisectByIdAsync(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return;

        var inst = await _instanceRepository.GetInstanceByIdAsync(instanceId);
        if (inst is not null)
        {
            await OpenInstanceDetailAsync(inst, initialTab: 0);
            if (!InstanceDetail.HasActiveBisect)
                InstanceDetail.RequestStartModBisectCommand.Execute(null);
        }
    }

    public async Task OpenInstanceDetailAsync(Instance instance, int initialTab = 0, NavSection? returnTo = null)
    {
        if (returnTo.HasValue)
            _instanceDetailReturnSection = returnTo.Value;

        var groups = await _instanceRepository.GetAllGroupsAsync();
        await InstanceDetail.LoadInstanceAsync(instance, groups, initialTab);
        SyncInstanceDetailLaunchState();
        ActiveSection = _instanceDetailReturnSection;
        CurrentPage = InstanceDetail;
    }

    public void OpenCatalogForInstance(Instance instance, ModContentType contentType)
    {
        Catalog.ApplyInstanceContext(instance, contentType);
        Navigate(NavSection.Catalog);
    }

    public bool DismissActiveModals()
    {
        if (SkinModLaunchModal.IsOpen) { SkinModLaunchModal.CloseCommand.Execute(null); return true; }
        if (IconEditor.IsOpen) { IconEditor.CloseCommand.Execute(null); return true; }
        if (CrashAnalyzer.IsOpen) { CrashAnalyzer.CloseCommand.Execute(null); return true; }
        if (Catalog.IsInstallModalOpen || Catalog.IsOptionalDepsModalOpen || Catalog.IsBlockedModalOpen || Catalog.IsAiModFinderOpen) { Catalog.CloseAllCatalogModalsCommand.Execute(null); return true; }
        if (InstanceDetail.IsUpgradeModalOpen) { InstanceDetail.CloseUpgradeModalCommand.Execute(null); return true; }
        if (InstanceDetail.IsModVersionModalOpen) { InstanceDetail.CloseModVersionModalCommand.Execute(null); return true; }
        if (InstanceDetail.IsDeleteInstanceConfirmOpen) { InstanceDetail.CancelDeleteInstanceCommand.Execute(null); return true; }
        if (InstanceDetail.IsModDeleteModalOpen) { InstanceDetail.CancelDeleteModsCommand.Execute(null); return true; }
        if (InstanceDetail.IsExportModalOpen) { InstanceDetail.CloseExportModalCommand.Execute(null); return true; }
        if (InstanceDetail.IsInstanceSettingsModalOpen) { InstanceDetail.CloseInstanceSettingsModalCommand.Execute(null); return true; }
        if (Servers.IsEditorModalOpen) { Servers.CloseEditorModalCommand.Execute(null); return true; }
        if (Accounts.IsOfflineModalOpen || Accounts.IsMicrosoftStubOpen || Accounts.IsElyByStubOpen) { Accounts.CloseSubModalsCommand.Execute(null); return true; }
        if (Accounts.IsOpen) { Accounts.CloseOverlayCommand.Execute(null); return true; }
        if (Screenshots.IsLightboxOpen) { Screenshots.CloseLightboxCommand.Execute(null); return true; }
        if (HomeInstances.IsImportModalOpen) { HomeInstances.CloseImportModalCommand.Execute(null); return true; }
        if (HomeInstances.IsDeleteConfirmOpen) { HomeInstances.CancelDeleteInstanceCommand.Execute(null); return true; }
        if (HomeInstances.IsCreateModalOpen) { HomeInstances.CloseCreateModalCommand.Execute(null); return true; }
        if (HomeInstances.IsGroupManagerOpen) { HomeInstances.CloseGroupManagerCommand.Execute(null); return true; }
        if (JoinServerModal.IsOpen) { JoinServerModal.CloseCommand.Execute(null); return true; }
        if (HomeShowcase.IsFriendsDrawerOpen) { HomeShowcase.CloseFriendsDrawerCommand.Execute(null); return true; }
        if (HomeShowcase.IsAddServerModalOpen) { HomeShowcase.CloseAddServerModalCommand.Execute(null); return true; }
        if (ServerHost.TryDismissActiveModal()) return true;
        if (Skins.IsEditorOpen) { Skins.CloseEditorCommand.Execute(null); return true; }
        return false;
    }

    private void SelectInstance(InstanceCardViewModel card)
    {
        foreach (var item in _instanceCards)
            item.IsSelected = item.Id == card.Id;

        SelectedInstance = card;
        _settingsStore.Current.LastSelectedInstanceId = card.Id;
        _ = _settingsStore.SaveAsync(_settingsStore.Current);
    }

    private void HandleAppearanceChanged(
        PixelTexture skin,
        PixelTexture? cape,
        SkinModelVariant variant,
        WriteableBitmap headPreview)
    {
        var previous = ActiveHeadPreview;
        ActiveHeadPreview = headPreview;
        HomeShowcase.UpdateAppearance(skin, cape, variant);
        Accounts.UpdateActiveAvatar(ActiveAccount?.Id, headPreview);
        if (previous is not null && !ReferenceEquals(previous, headPreview))
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { previous.Dispose(); } catch { /* ignore */ }
            }, DispatcherPriority.Background);
        }
    }

    private void HandleHomeModeSettingChanged(HomeScreenMode newMode)
    {
        HomeMode = newMode;
        if (ActiveSection == NavSection.Home && newMode == HomeScreenMode.InstancesGrid)
        {
            Navigate(NavSection.Instances);
            return;
        }
        OnPropertyChanged(nameof(ShowBottomLaunchBar));
    }

    private void RefreshSidebarStatus(LauncherSettings settings)
    {
        EnableWindowBlur = settings.EnableWindowBlur;
        EnableAnimations = settings.EnableAnimations;
        HomeShowcase.EnableAnimations = settings.EnableAnimations;
        Skins.EnableAnimations = settings.EnableAnimations;
        CompanionMode = settings.CompanionMode;
        ActiveSeason = _seasonalService.ActiveSeason;
        ShowDevServerHostNav = settings.DeveloperModeEnabled && settings.DevEnableLocalServerHost;
        HomeShowcase.ShowDevSocialTab = settings.DeveloperModeEnabled && settings.DevEnableSocialPrototype;
        HomeShowcase.CompactPlayInSidebar = settings.CompactPlayInSidebar;
        Catalog.IsAiAssistantEnabled = settings.AiAssistant.IsEnabled;
        if (!ShowDevServerHostNav && ActiveSection == NavSection.ServerHost)
            Navigate(NavSection.Home);
        SidebarRamSummary = L($"{settings.DefaultRamMb} МБ", $"{settings.DefaultRamMb} MB");
        SidebarProxySummary = settings.Proxy.Mode switch
        {
            ProxyMode.Direct => "Прямое",
            ProxyMode.Http => "HTTP прокси",
            ProxyMode.Socks5 => "SOCKS5 прокси",
            _ => "Системный"
        };
        RefreshCompanionAndLogoState();
    }

    private void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(ActiveAccountTypeLabel));
        OnPropertyChanged(nameof(SelectedInstanceName));
        OnPropertyChanged(nameof(CompanionTooltipText));
        SidebarRamSummary = L($"{_settingsStore.Current.DefaultRamMb} МБ", $"{_settingsStore.Current.DefaultRamMb} MB");
        Catalog.RefreshLocalization();
        HomeShowcase.RefreshLocalization();
        HomeInstances.RefreshLocalization();
        InstanceDetail.RefreshLocalization();
        Accounts.RefreshLocalization();
        HomeShowcase.UpdateInstances(_instanceCards, SelectedInstance, ActiveAccount, ActiveAccountTypeLabel);
        _ = ReloadAccountsAsync();
        _ = ReloadLibraryAsync();
        if (ActiveSection == NavSection.Screenshots)
            _ = Screenshots.RefreshAsync();
    }

    private Task ReloadAccountsAsync() => ReloadAccountsAsync(fastStartup: false);

    private async Task ReloadAccountsAsync(bool fastStartup)
    {
        var accounts = await _accountRepository.GetAllAsync();
        ActiveAccount = accounts.FirstOrDefault(a => a.IsActive) ?? accounts.FirstOrDefault();

        if (fastStartup)
        {
            await Skins.LoadActiveAppearanceFastAsync(ActiveAccount);
        }
        else
        {
            await Skins.LoadActiveAppearanceFastAsync(ActiveAccount);
            await Accounts.UpdateAccountsAsync(accounts, ActiveHeadPreview);
        }
    }

    private async Task ReloadLibraryAsync()
    {
        var groups = await _instanceRepository.GetAllGroupsAsync();
        var instances = await _instanceRepository.GetAllInstancesAsync();

        foreach (var inst in instances)
        {
            var resolvedFolder = _pathService.MigrateLegacyInstanceFolderIfNeeded(inst.Id, inst.Name, inst.FolderName);
            if (!string.Equals(inst.FolderName, resolvedFolder, StringComparison.Ordinal))
            {
                inst.FolderName = resolvedFolder;
                await _instanceRepository.UpsertInstanceAsync(inst);
            }
        }

        var groupLookup = groups.ToDictionary(g => g.Id, g => g.Name);
        var defaultRam = _settingsStore.Current.DefaultRamMb;

        var selectedId = SelectedInstance?.Id ?? _settingsStore.Current.LastSelectedInstanceId;

        var isEnglish = string.Equals(_localization.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
        var noGroupLabel = _localization.GetString("Loc.Instances.NoGroup", "Без коллекции");
        _instanceCards = instances
            .Select(inst =>
            {
                var groupName = inst.GroupId is not null && groupLookup.TryGetValue(inst.GroupId, out var name)
                    ? name
                    : noGroupLabel;
                return new InstanceCardViewModel(inst, groupName, defaultRam, isEnglish);
            })
            .ToList();

        var chosen = _instanceCards.FirstOrDefault(c => c.Id == selectedId) ?? _instanceCards.FirstOrDefault();
        foreach (var card in _instanceCards)
            card.IsSelected = chosen is not null && card.Id == chosen.Id;

        SelectedInstance = chosen;
        InstancesCount = _instanceCards.Count;

        HomeInstances.UpdateData(
            _instanceCards,
            groups,
            _localization.GetString("Loc.Instances.FilterAll", "Все сборки"),
            _localization.GetString("Loc.Instances.FilterPinned", "Избранные"));

        HomeShowcase.UpdateInstances(_instanceCards, SelectedInstance, ActiveAccount, ActiveAccountTypeLabel);
        Servers.UpdateInstances(instances);
    }
}
