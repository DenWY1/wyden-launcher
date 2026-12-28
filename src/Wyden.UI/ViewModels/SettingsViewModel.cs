using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Helpers;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Localization;
using Wyden.UI.Services;
using Wyden.UI.Themes;

namespace Wyden.UI.ViewModels;

public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsStore _settingsStore;
    private readonly IPathService _pathService;
    private readonly IHttpClientFactoryService _httpFactory;
    private readonly ISecretProtector _secretProtector;
    private readonly IContentCatalogService _catalogService;
    private readonly IInstanceRepository _instanceRepository;
    private readonly ISettingsSyncService _settingsSync;
    private readonly IJavaManager _javaManager;
    private readonly IUpdateCheckService _updateCheckService;
    private readonly IPresenceService _presenceService;
    private readonly IThemeManager _themeManager;
    private readonly ILocalizationService _localization;
    private readonly IPlatformDialogService _dialogService;
    private readonly Action<HomeScreenMode> _onHomeModeChanged;
    private readonly Action _onOpenServerHostPanel;

    private SyncProfile _syncProfile = new();
    private bool _isLoading;
    private bool _javaScannedOnce;
    private bool _storageScannedOnce;

    private static readonly Regex Sha512HexRegex = new(@"\b[0-9a-fA-F]{128}\b", RegexOptions.Compiled);

    public SettingsViewModel(
        ISettingsStore settingsStore,
        IPathService pathService,
        IHttpClientFactoryService httpFactory,
        ISecretProtector secretProtector,
        IContentCatalogService catalogService,
        IInstanceRepository instanceRepository,
        ISettingsSyncService settingsSync,
        IJavaManager javaManager,
        IUpdateCheckService updateCheckService,
        IPresenceService presenceService,
        IThemeManager themeManager,
        ILocalizationService localization,
        IPlatformDialogService dialogService,
        Action<HomeScreenMode> onHomeModeChanged,
        Action onOpenServerHostPanel)
    {
        _settingsStore = settingsStore;
        _pathService = pathService;
        _httpFactory = httpFactory;
        _secretProtector = secretProtector;
        _catalogService = catalogService;
        _instanceRepository = instanceRepository;
        _settingsSync = settingsSync;
        _javaManager = javaManager;
        _updateCheckService = updateCheckService;
        _presenceService = presenceService;
        _themeManager = themeManager;
        _localization = localization;
        _dialogService = dialogService;
        _onHomeModeChanged = onHomeModeChanged;
        _onOpenServerHostPanel = onOpenServerHostPanel;
        _localization.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(DefaultRamDisplay));
            OnPropertyChanged(nameof(MaxDownloadsDisplay));
            OnPropertyChanged(nameof(CurseForgeKeyFormatHint));
            RefreshDiscordRpcStatusText();
        };
    }

    public ObservableCollection<JavaRuntimeRowViewModel> DetectedJavaRuntimes { get; } = [];

    // Active Category Tab (0=Appearance, 1=Game&Java, 2=Sync, 3=Network&Paths, 4=Integrations&AI, 5=Developer, 6=About)
    [ObservableProperty] private int _activeTabIndex;

    public bool IsTabAppearance => ActiveTabIndex == 0;
    public bool IsTabGame => ActiveTabIndex == 1;
    public bool IsTabSync => ActiveTabIndex == 2;
    public bool IsTabNetwork => ActiveTabIndex == 3;
    public bool IsTabIntegrations => ActiveTabIndex == 4;
    public bool IsTabDeveloper => ActiveTabIndex == 5;
    public bool IsTabAbout => ActiveTabIndex == 6;

    public SettingsViewModel? ActiveAppearanceTab => IsTabAppearance ? this : null;
    public SettingsViewModel? ActiveGameTab => IsTabGame ? this : null;
    public SettingsViewModel? ActiveSyncTab => IsTabSync ? this : null;
    public SettingsViewModel? ActiveNetworkTab => IsTabNetwork ? this : null;
    public SettingsViewModel? ActiveIntegrationsTab => IsTabIntegrations ? this : null;
    public SettingsViewModel? ActiveDeveloperTab => IsTabDeveloper ? this : null;
    public SettingsViewModel? ActiveAboutTab => IsTabAbout ? this : null;

    // About, Updates & Diagnostics
    public string CurrentLauncherVersion => LauncherDiagnostics.CurrentVersion;
    public string BrandVersionLabel => $"WYDEN {CurrentLauncherVersion}";
    public string RuntimeInfoLabel => $".NET {Environment.Version.Major}.{Environment.Version.Minor} · Avalonia (Skia) · Windows x64";
    public string LauncherLogFilePath => LauncherDiagnostics.LogFilePath;

    [ObservableProperty] private bool _isCheckingUpdates;
    [ObservableProperty] private bool _isUpdateAvailable;
    [ObservableProperty] private bool _isDownloadingUpdate;
    [ObservableProperty] private double _updateDownloadProgress;
    [ObservableProperty] private string? _latestVersionAvailable;
    [ObservableProperty] private string? _updateDownloadUrl;
    [ObservableProperty] private string? _updateReleaseNotesUrl;
    [ObservableProperty] private string? _updateStatusMessage;
    [ObservableProperty] private bool _updateStatusIsError;
    [ObservableProperty] private string? _aboutActionStatusMessage;

    private LauncherUpdateInfo? _latestUpdateInfo;

    public string UpdateTitleBarTooltip => !string.IsNullOrWhiteSpace(LatestVersionAvailable)
        ? L($"Доступно обновление Wyden {LatestVersionAvailable}", $"Wyden {LatestVersionAvailable} update available")
        : L("Доступно обновление", "Update available");

    partial void OnLatestVersionAvailableChanged(string? value) => OnPropertyChanged(nameof(UpdateTitleBarTooltip));

    partial void OnAboutActionStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("about-status", () => AboutActionStatusMessage = null, 3500);
        else
            CancelAutoClear("about-status");
    }

    partial void OnActiveTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsTabAppearance));
        OnPropertyChanged(nameof(IsTabGame));
        OnPropertyChanged(nameof(IsTabSync));
        OnPropertyChanged(nameof(IsTabNetwork));
        OnPropertyChanged(nameof(IsTabIntegrations));
        OnPropertyChanged(nameof(IsTabDeveloper));
        OnPropertyChanged(nameof(IsTabAbout));
        OnPropertyChanged(nameof(ActiveAppearanceTab));
        OnPropertyChanged(nameof(ActiveGameTab));
        OnPropertyChanged(nameof(ActiveSyncTab));
        OnPropertyChanged(nameof(ActiveNetworkTab));
        OnPropertyChanged(nameof(ActiveIntegrationsTab));
        OnPropertyChanged(nameof(ActiveDeveloperTab));
        OnPropertyChanged(nameof(ActiveAboutTab));

        if (value == 1 && !_javaScannedOnce)
        {
            _javaScannedOnce = true;
            _ = ScanJavaRuntimesAsync();
        }
        else if (value == 3 && !_storageScannedOnce)
        {
            _storageScannedOnce = true;
            _ = RefreshStorageUsageAsync();
        }
        else if (value == 4)
        {
            RefreshDiscordRpcStatusText();
        }
    }

    [RelayCommand]
    private void SelectTab(string tabIndexStr)
    {
        if (int.TryParse(tabIndexStr, out var idx))
        {
            if (idx == 6)
                ActiveTabIndex = 6;
            else
                ActiveTabIndex = Math.Clamp(idx, 0, DeveloperModeEnabled ? 5 : 4);
        }
    }

    public async Task CheckForUpdatesSilentAsync()
    {
        try
        {
            var info = await _updateCheckService.CheckForUpdatesAsync(CurrentLauncherVersion);
            if (info.IsUpdateAvailable)
            {
                _latestUpdateInfo = info;
                IsUpdateAvailable = true;
                LatestVersionAvailable = info.LatestVersion;
                UpdateDownloadUrl = info.DownloadUrl ?? info.ReleaseNotesUrl;
                UpdateReleaseNotesUrl = info.ReleaseNotesUrl;
                UpdateStatusIsError = false;
                UpdateStatusMessage = L(
                    $"Доступна новая версия Wyden {info.LatestVersion}.",
                    $"A newer version Wyden {info.LatestVersion} is available.");
            }
        }
        catch
        {
            // Background startup check must never disturb the user
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsCheckingUpdates || IsDownloadingUpdate)
            return;

        IsCheckingUpdates = true;
        UpdateStatusIsError = false;
        UpdateStatusMessage = L("Проверка обновлений...", "Checking for updates...");
        try
        {
            var info = await _updateCheckService.CheckForUpdatesAsync(CurrentLauncherVersion);
            if (info.IsUpdateAvailable)
            {
                _latestUpdateInfo = info;
                IsUpdateAvailable = true;
                LatestVersionAvailable = info.LatestVersion;
                UpdateDownloadUrl = info.DownloadUrl ?? info.ReleaseNotesUrl;
                UpdateReleaseNotesUrl = info.ReleaseNotesUrl;
                UpdateStatusMessage = L(
                    $"Доступна новая версия Wyden {info.LatestVersion} (установлена {CurrentLauncherVersion}).",
                    $"New version Wyden {info.LatestVersion} is available (current: {CurrentLauncherVersion}).");
            }
            else if (info.IsReachable)
            {
                _latestUpdateInfo = null;
                IsUpdateAvailable = false;
                UpdateStatusMessage = L(
                    $"Установлена актуальная версия ({CurrentLauncherVersion}).",
                    $"You are running the latest version ({CurrentLauncherVersion}).");
            }
            else
            {
                IsUpdateAvailable = false;
                UpdateStatusIsError = true;
                UpdateStatusMessage = L(
                    "Не удалось связаться с сервером обновлений — проверьте подключение к интернету.",
                    "Could not reach update servers — check your internet connection.");
            }
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (IsDownloadingUpdate)
            return;

        var info = _latestUpdateInfo;
        var url = info?.DownloadUrl ?? UpdateDownloadUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            _dialogService.OpenUrlInBrowser("https://github.com/DenWY1/wyden-launcher/releases");
            return;
        }

        // If the release asset is not a Windows .exe installer (e.g. zip/HTML), open in browser
        if (info is null || !url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            _dialogService.OpenUrlInBrowser(url);
            return;
        }

        IsDownloadingUpdate = true;
        UpdateDownloadProgress = 0;
        UpdateStatusIsError = false;
        UpdateStatusMessage = L(
            $"Скачивание установщика Wyden {info.LatestVersion}...",
            $"Downloading Wyden {info.LatestVersion} installer...");

        try
        {
            var progress = new Progress<double>(pct =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    UpdateDownloadProgress = pct;
                    UpdateStatusMessage = pct >= 99.0
                        ? L("Проверка SHA-256 и подготовка установщика...", "Verifying SHA-256 and preparing installer...")
                        : L($"Скачивание обновления... {pct:0}%", $"Downloading update... {pct:0}%");
                });
            });

            var installerPath = await _updateCheckService.DownloadAndVerifyUpdateAsync(info, progress);

            UpdateStatusMessage = L("Запуск установщика обновления...", "Launching update installer...");
            // Release single-instance mutex before launching Inno Setup so AppMutex never triggers a lock dialog
            Program.InstanceGuard?.Dispose();
            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                UseShellExecute = true
            });

            // Exit current instance so Inno Setup can replace files without lock prompts.
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown(0);
        }
        catch (Exception ex)
        {
            UpdateStatusIsError = true;
            UpdateStatusMessage = L(
                $"Ошибка установки обновления: {ex.Message}",
                $"Update installation failed: {ex.Message}");
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    [RelayCommand]
    private void OpenReleaseNotes()
    {
        _dialogService.OpenUrlInBrowser(UpdateReleaseNotesUrl ?? "https://github.com/DenWY1/wyden-launcher/releases");
    }

    [RelayCommand]
    private void OpenUpdateDownload() => _ = InstallUpdateAsync();

    [RelayCommand]
    private void OpenLogsFolder()
    {
        Directory.CreateDirectory(_pathService.LogsDirectory);
        _dialogService.OpenFolderInExplorer(_pathService.LogsDirectory);
    }

    [RelayCommand]
    private void OpenWebsite()
    {
        _dialogService.OpenUrlInBrowser("https://wydenmc.net");
    }

    [RelayCommand]
    private async Task CopyDiagnosticsSummaryAsync()
    {
        var summary =
            $"Wyden Launcher {CurrentLauncherVersion}\n" +
            $"Runtime: .NET {Environment.Version}\n" +
            $"OS: {Environment.OSVersion}\n" +
            $"Logs: {LauncherLogFilePath}";
        await _dialogService.CopyTextToClipboardAsync(summary);
        AboutActionStatusMessage = L("Системная информация скопирована в буфер обмена.", "System info copied to clipboard.");
    }

    [ObservableProperty] private ThemePreset _selectedTheme = ThemePreset.PureOnyx;
    [ObservableProperty] private AccentPreset _selectedAccent = AccentPreset.Blue;
    [ObservableProperty] private HomeScreenMode _selectedHomeMode = HomeScreenMode.CharacterShowcase;
    [ObservableProperty] private bool _compactPlayInSidebar;
    [ObservableProperty] private bool _enableWindowBlur = true;
    [ObservableProperty] private bool _enableAnimations = true;
    [ObservableProperty] private bool _lowMemorySoftwareRender;
    [ObservableProperty] private CompanionDisplayMode _companionMode = CompanionDisplayMode.Always;
    [ObservableProperty] private bool _seasonalEffectsEnabled = true;
    [ObservableProperty] private string _selectedLanguage = "ru";

    public bool IsThemeNeutralCharcoal => SelectedTheme == ThemePreset.NeutralCharcoal;
    public bool IsThemePureOnyx => SelectedTheme == ThemePreset.PureOnyx;
    public bool IsThemeDeepNavy => SelectedTheme == ThemePreset.DeepNavy;

    public bool IsAccentBlue => SelectedAccent == AccentPreset.Blue;
    public bool IsAccentBrightBlue => SelectedAccent == AccentPreset.BrightBlue;
    public bool IsAccentSteelBlue => SelectedAccent == AccentPreset.SteelBlue;

    public bool IsHomeGrid => SelectedHomeMode == HomeScreenMode.InstancesGrid;
    public bool IsHomeShowcase => SelectedHomeMode == HomeScreenMode.CharacterShowcase;
    public bool IsPlayBarBottom => !CompactPlayInSidebar;
    public bool IsPlayBarRightPanel => CompactPlayInSidebar;

    public bool IsLanguageRu => SelectedLanguage == "ru";
    public bool IsLanguageEn => SelectedLanguage == "en";

    public bool IsCompanionAlways => CompanionMode == CompanionDisplayMode.Always;
    public bool IsCompanionEventsOnly => CompanionMode == CompanionDisplayMode.EventsOnly;
    public bool IsCompanionDisabled => CompanionMode == CompanionDisplayMode.Disabled;
    public bool ShowSoftwareRenderRestartHint => LowMemorySoftwareRender != Program.IsSoftwareRenderActive;

    public int MaxAllocatableRamMb => SystemMemoryHelper.MaxAllocatableRamMb;

    private CancellationTokenSource? _ramAutoSaveCts;

    [ObservableProperty] private int _defaultRamMb = SystemMemoryHelper.RecommendedDefaultRamMb;
    [ObservableProperty] private string _defaultWidthText = "1280";
    [ObservableProperty] private string _defaultHeightText = "720";
    [ObservableProperty] private bool _startFullscreen;
    [ObservableProperty] private string _defaultJvmArgs = "-XX:+UseG1GC";
    [ObservableProperty] private bool _autoDownloadJava = true;
    [ObservableProperty] private string _customJavaPath = string.Empty;
    [ObservableProperty] private int _windowBehaviorIndex;
    [ObservableProperty] private bool _autoOpenLogsOnLaunch;
    [ObservableProperty] private bool _autoOpenCrashAnalyzer = true;
    [ObservableProperty] private string _defaultPreLaunchCommand = string.Empty;
    [ObservableProperty] private string _defaultPostExitCommand = string.Empty;
    [ObservableProperty] private string? _defaultsStatusMessage;
    [ObservableProperty] private bool _isScanningJava;
    [ObservableProperty] private bool _isInstallingJava;
    [ObservableProperty] private string? _javaManagerStatus;

    partial void OnDefaultsStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) ScheduleAutoClear("defaults-status", () => DefaultsStatusMessage = null, 3800);
        else CancelAutoClear("defaults-status");
    }

    partial void OnJavaManagerStatusChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !IsScanningJava && !IsInstallingJava)
            ScheduleAutoClear("java-status", () => JavaManagerStatus = null, 4500);
        else
            CancelAutoClear("java-status");
    }

    public bool HasDetectedJavaRuntimes => DetectedJavaRuntimes.Count > 0;
    public bool HasCustomJavaPath => !string.IsNullOrWhiteSpace(CustomJavaPath);

    partial void OnCustomJavaPathChanged(string value) => OnPropertyChanged(nameof(HasCustomJavaPath));

    public string DefaultRamDisplay => L(
        $"{DefaultRamMb} МБ ({DefaultRamMb / 1024.0:0.#} ГБ)  ·  ПК: {SystemMemoryHelper.TotalSystemRamMb / 1024.0:0.#} ГБ",
        $"{DefaultRamMb} MB ({DefaultRamMb / 1024.0:0.#} GB)  ·  PC: {SystemMemoryHelper.TotalSystemRamMb / 1024.0:0.#} GB");

    [ObservableProperty] private bool _syncNewInstancesByDefault = true;
    [ObservableProperty] private bool _syncControlsAndAudio = true;
    [ObservableProperty] private bool _syncGraphicsAndUi = true;
    [ObservableProperty] private bool _syncGraphicsMods = true;
    [ObservableProperty] private bool _syncServerList;
    [ObservableProperty] private bool _isSyncingNow;
    [ObservableProperty] private string? _syncStatusMessage;

    partial void OnSyncStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !IsSyncingNow)
            ScheduleAutoClear("sync-status", () => SyncStatusMessage = null, 4000);
        else
            CancelAutoClear("sync-status");
    }

    [ObservableProperty] private string _rootDataPath = string.Empty;
    [ObservableProperty] private bool _moveExistingData = true;
    [ObservableProperty] private string? _pathStatusMessage;
    [ObservableProperty] private bool _isPathStatusError;
    [ObservableProperty] private bool _isRelocatingPath;

    partial void OnPathStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !IsPathStatusError && !IsRelocatingPath)
            ScheduleAutoClear("path-status", () => PathStatusMessage = null, 4500);
        else
            CancelAutoClear("path-status");
    }

    [ObservableProperty] private int _proxyModeIndex;
    [ObservableProperty] private string _proxyHost = string.Empty;
    [ObservableProperty] private string _proxyPortText = "8080";
    [ObservableProperty] private string _proxyUsername = string.Empty;
    [ObservableProperty] private string _proxyPassword = string.Empty;
    [ObservableProperty] private bool _isTestingProxy;
    [ObservableProperty] private string? _proxyStatusMessage;
    [ObservableProperty] private bool _isProxyStatusError;
    [ObservableProperty] private int _maxConcurrentDownloads = 6;
    [ObservableProperty] private bool _verifyDownloadHashes = true;

    partial void OnProxyStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !IsProxyStatusError && !IsTestingProxy)
            ScheduleAutoClear("proxy-status", () => ProxyStatusMessage = null, 4500);
        else
            CancelAutoClear("proxy-status");
    }

    public bool IsManualProxy => ProxyModeIndex is 2 or 3;
    public string MaxDownloadsDisplay => L($"{MaxConcurrentDownloads} потоков", $"{MaxConcurrentDownloads} threads");

    [ObservableProperty] private string _customMicrosoftClientId = string.Empty;
    [ObservableProperty] private bool _useCustomCurseForgeApiKey;
    [ObservableProperty] private string _curseForgeApiKey = string.Empty;
    [ObservableProperty] private bool _isTestingCurseForgeKey;
    [ObservableProperty] private string? _curseForgeTestMessage;
    [ObservableProperty] private bool _isCurseForgeTestError;

    partial void OnCurseForgeTestMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !IsCurseForgeTestError && !IsTestingCurseForgeKey)
            ScheduleAutoClear("cf-test-status", () => CurseForgeTestMessage = null, 5000);
        else
            CancelAutoClear("cf-test-status");
    }

    public bool ShowCustomCurseForgeKeyInput => DeveloperModeEnabled && UseCustomCurseForgeApiKey;

    partial void OnUseCustomCurseForgeApiKeyChanged(bool value)
    {
        CurseForgeTestMessage = null;
        OnPropertyChanged(nameof(ShowCustomCurseForgeKeyInput));
        if (!_isLoading)
            _ = PersistSettingsAsync(s => s.UseCustomCurseForgeApiKey = value);
    }

    public string? CurseForgeKeyFormatHint
    {
        get
        {
            var normalized = Wyden.Infrastructure.Catalog.CurseForgeCatalogProvider.NormalizeApiKey(CurseForgeApiKey);
            if (string.IsNullOrWhiteSpace(normalized))
                return null;

            var prefixOk = normalized.StartsWith("$2a$", StringComparison.Ordinal) ||
                           normalized.StartsWith("$2b$", StringComparison.Ordinal);
            var dollars = normalized.Count(c => c == '$');
            return normalized.Length == 60 && prefixOk && dollars >= 3
                ? L($"Ключ: {normalized.Length} симв. · формат $2a$10$ корректен", $"Key: {normalized.Length} chars · $2a$10$ format OK")
                : L($"Ключ: {normalized.Length} симв. · символов '$': {dollars} (ожидается 60 симв., префикс $2a$10$)", $"Key: {normalized.Length} chars · '$' count: {dollars} (expected 60 chars, $2a$10$ prefix)");
        }
    }

    partial void OnCurseForgeApiKeyChanged(string value)
    {
        OnPropertyChanged(nameof(CurseForgeKeyFormatHint));
    }
    [ObservableProperty] private bool _discordRpcEnabled = true;
    [ObservableProperty] private bool _discordRpcShowServerAddress;
    [ObservableProperty] private bool _isTestingDiscordRpc;
    [ObservableProperty] private string? _discordRpcStatusText;
    [ObservableProperty] private bool _isDiscordRpcConnected;
    [ObservableProperty] private bool _isDiscordRpcWarning;

    partial void OnDiscordRpcEnabledChanged(bool value)
    {
        if (!_isLoading)
            _ = PersistAndRefreshDiscordRpcAsync(s => s.DiscordRpcEnabled = value);
    }

    partial void OnDiscordRpcShowServerAddressChanged(bool value)
    {
        if (!_isLoading)
            _ = PersistAndRefreshDiscordRpcAsync(s => s.DiscordRpcShowServerAddress = value);
    }

    private async Task PersistAndRefreshDiscordRpcAsync(Action<LauncherSettings> mutate)
    {
        await PersistSettingsAsync(mutate);
        var status = await _presenceService.ReconnectAndVerifyAsync();
        RefreshDiscordRpcStatusText(status);
    }

    private void RefreshDiscordRpcStatusText(PresenceConnectionStatus? overrideStatus = null)
    {
        var st = overrideStatus ?? _presenceService.GetDiagnosticStatus();
        IsDiscordRpcConnected = st.State == PresenceDiagnosticState.Connected;
        IsDiscordRpcWarning = st.State is PresenceDiagnosticState.MissingApplicationId or PresenceDiagnosticState.Error or PresenceDiagnosticState.DiscordNotRunning;
        DiscordRpcStatusText = st.State switch
        {
            PresenceDiagnosticState.Disabled => L("Отключено.", "Disabled."),
            PresenceDiagnosticState.MissingApplicationId => L(
                "Укажите Discord Application ID (создаётся бесплатно в Discord Developer Portal → Applications), чтобы статус отображался в Discord.",
                "Enter a Discord Application ID (free in Discord Developer Portal → Applications) to show status in Discord."),
            PresenceDiagnosticState.Connected => string.IsNullOrWhiteSpace(st.Detail)
                ? L("Подключено к Discord: статус активен.", "Connected to Discord: Rich Presence is active.")
                : L($"Подключено к Discord ({st.Detail}): статус активен.", $"Connected to Discord ({st.Detail}): Rich Presence is active."),
            PresenceDiagnosticState.DiscordNotRunning => L("Клиент Discord не обнаружен (запустите Discord на ПК, лаунчер подключится автоматически).", "Discord desktop client not detected (launch Discord and Wyden will connect automatically)."),
            PresenceDiagnosticState.Error => L($"Ошибка Discord: {st.Detail}", $"Discord error: {st.Detail}"),
            _ => null
        };
    }

    [RelayCommand]
    private async Task TestDiscordRpcAsync()
    {
        if (IsTestingDiscordRpc) return;
        IsTestingDiscordRpc = true;
        try
        {
            await PersistSettingsAsync(s =>
            {
                s.DiscordRpcEnabled = DiscordRpcEnabled;
                s.DiscordRpcShowServerAddress = DiscordRpcShowServerAddress;
                s.DiscordRpcApplicationId = null;
            });
            var status = await _presenceService.ReconnectAndVerifyAsync();
            RefreshDiscordRpcStatusText(status);
        }
        finally
        {
            IsTestingDiscordRpc = false;
        }
    }
    [ObservableProperty] private bool _aiAssistantEnabled;
    [ObservableProperty] private string _aiEndpointUrl = "http://localhost:11434/v1";
    [ObservableProperty] private string _aiModelName = "qwen3:8b";
    [ObservableProperty] private string _aiApiKey = string.Empty;
    [ObservableProperty] private string? _integrationsStatusMessage;

    partial void OnIntegrationsStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("integrations-status", () => IntegrationsStatusMessage = null, 3800);
        else
            CancelAutoClear("integrations-status");
    }

    [ObservableProperty] private bool _developerModeEnabled;
    [ObservableProperty] private bool _devEnableLocalServerHost = true;
    [ObservableProperty] private bool _devEnableSocialPrototype = true;
    [ObservableProperty] private bool _devVerboseLaunchLogging;
    [ObservableProperty] private bool _devShowRawDiagnostics;
    [ObservableProperty] private bool _devExperimentalLoaderChannels;

    partial void OnDeveloperModeEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCustomCurseForgeKeyInput));
        if (!value && ActiveTabIndex == 5)
            ActiveTabIndex = 0;

        if (!_isLoading)
            _ = PersistSettingsAsync(s => s.DeveloperModeEnabled = value);
    }

    partial void OnDevEnableLocalServerHostChanged(bool value)
    {
        if (!_isLoading)
            _ = PersistSettingsAsync(s => s.DevEnableLocalServerHost = value);
    }

    partial void OnDevEnableSocialPrototypeChanged(bool value)
    {
        if (!_isLoading)
            _ = PersistSettingsAsync(s => s.DevEnableSocialPrototype = value);
    }

    partial void OnDevVerboseLaunchLoggingChanged(bool value)
    {
        if (!_isLoading)
            _ = PersistSettingsAsync(s => s.DevVerboseLaunchLogging = value);
    }

    partial void OnDevShowRawDiagnosticsChanged(bool value)
    {
        if (!_isLoading)
            _ = PersistSettingsAsync(s => s.DevShowRawDiagnostics = value);
    }

    partial void OnDevExperimentalLoaderChannelsChanged(bool value)
    {
        if (!_isLoading)
            _ = PersistSettingsAsync(s => s.DevExperimentalLoaderChannels = value);
    }

    [RelayCommand]
    private void OpenLocalServerHostPanel() => _onOpenServerHostPanel();

    partial void OnSelectedThemeChanged(ThemePreset value)
    {
        OnPropertyChanged(nameof(IsThemeNeutralCharcoal));
        OnPropertyChanged(nameof(IsThemePureOnyx));
        OnPropertyChanged(nameof(IsThemeDeepNavy));
    }

    partial void OnSelectedAccentChanged(AccentPreset value)
    {
        OnPropertyChanged(nameof(IsAccentBlue));
        OnPropertyChanged(nameof(IsAccentBrightBlue));
        OnPropertyChanged(nameof(IsAccentSteelBlue));
    }

    partial void OnSelectedHomeModeChanged(HomeScreenMode value)
    {
        OnPropertyChanged(nameof(IsHomeGrid));
        OnPropertyChanged(nameof(IsHomeShowcase));
    }

    partial void OnSelectedLanguageChanged(string value)
    {
        OnPropertyChanged(nameof(IsLanguageRu));
        OnPropertyChanged(nameof(IsLanguageEn));
    }

    partial void OnCompactPlayInSidebarChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPlayBarBottom));
        OnPropertyChanged(nameof(IsPlayBarRightPanel));
    }

    partial void OnEnableWindowBlurChanged(bool value)
    {
        if (!_isLoading)
            _ = PersistSettingsAsync(s => s.EnableWindowBlur = value);
    }

    partial void OnEnableAnimationsChanged(bool value)
    {
        if (!_isLoading)
            _ = PersistSettingsAsync(s => s.EnableAnimations = value);
    }

    partial void OnLowMemorySoftwareRenderChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSoftwareRenderRestartHint));
        if (!_isLoading)
            _ = PersistSettingsAsync(s => s.LowMemorySoftwareRender = value);
    }

    partial void OnCompanionModeChanged(CompanionDisplayMode value)
    {
        OnPropertyChanged(nameof(IsCompanionAlways));
        OnPropertyChanged(nameof(IsCompanionEventsOnly));
        OnPropertyChanged(nameof(IsCompanionDisabled));
    }

    partial void OnSeasonalEffectsEnabledChanged(bool value)
    {
        if (!_isLoading)
            _ = PersistSettingsAsync(s => s.SeasonalEffectsEnabled = value);
    }

    partial void OnProxyModeIndexChanged(int value) => OnPropertyChanged(nameof(IsManualProxy));
    partial void OnDefaultRamMbChanged(int value)
    {
        OnPropertyChanged(nameof(DefaultRamDisplay));
        if (!_isLoading)
            ScheduleDefaultRamAutoSave(value);
    }

    private void ScheduleDefaultRamAutoSave(int ramMb)
    {
        _ramAutoSaveCts?.Cancel();
        _ramAutoSaveCts?.Dispose();
        var cts = new CancellationTokenSource();
        _ramAutoSaveCts = cts;
        var clamped = SystemMemoryHelper.ClampRamMb(ramMb);
        _ = DebouncedSaveDefaultRamAsync(clamped, cts.Token);
    }

    private async Task DebouncedSaveDefaultRamAsync(int clampedMb, CancellationToken ct)
    {
        try
        {
            await Task.Delay(250, ct);
            await PersistSettingsAsync(s => s.DefaultRamMb = clampedMb);
        }
        catch (OperationCanceledException) { }
    }
    partial void OnMaxConcurrentDownloadsChanged(int value) => OnPropertyChanged(nameof(MaxDownloadsDisplay));

    public async Task LoadFromCurrentAsync()
    {
        _isLoading = true;
        try
        {
            var s = _settingsStore.Current;
            SelectedTheme = s.Theme;
            SelectedAccent = s.Accent;
            SelectedHomeMode = s.HomeMode;
            CompactPlayInSidebar = s.CompactPlayInSidebar;
            EnableWindowBlur = s.EnableWindowBlur;
            EnableAnimations = s.EnableAnimations;
            LowMemorySoftwareRender = s.LowMemorySoftwareRender;
            CompanionMode = s.CompanionMode;
            SeasonalEffectsEnabled = s.SeasonalEffectsEnabled;
            SelectedLanguage = s.Language;

            DefaultRamMb = SystemMemoryHelper.ClampRamMb(s.DefaultRamMb);
            DefaultWidthText = s.DefaultWindowWidth.ToString();
            DefaultHeightText = s.DefaultWindowHeight.ToString();
            StartFullscreen = s.StartFullscreen;
            DefaultJvmArgs = s.DefaultJvmArgs;
            AutoDownloadJava = s.AutoDownloadJava;
            CustomJavaPath = s.CustomJavaPath ?? string.Empty;
            WindowBehaviorIndex = (int)s.WindowBehaviorOnLaunch;
            AutoOpenLogsOnLaunch = s.AutoOpenLogsOnLaunch;
            AutoOpenCrashAnalyzer = s.AutoOpenCrashAnalyzer;
            DefaultPreLaunchCommand = s.DefaultPreLaunchCommand;
            DefaultPostExitCommand = s.DefaultPostExitCommand;

            RootDataPath = _pathService.RootDirectory;
            ProxyModeIndex = (int)s.Proxy.Mode;
            ProxyHost = s.Proxy.Host;
            ProxyPortText = s.Proxy.Port.ToString();
            ProxyUsername = s.Proxy.Username ?? string.Empty;
            ProxyPassword = _secretProtector.Unprotect(s.Proxy.EncryptedPasswordBase64) ?? string.Empty;
            MaxConcurrentDownloads = Math.Clamp(s.MaxConcurrentDownloads, 2, 16);
            VerifyDownloadHashes = s.VerifyDownloadHashes;

            SyncNewInstancesByDefault = s.SyncNewInstancesByDefault;
            _syncProfile = await _settingsStore.LoadSyncProfileAsync();
            SyncControlsAndAudio = _syncProfile.EnabledCategories.HasFlag(SyncCategories.ControlsAndAudio);
            SyncGraphicsAndUi = _syncProfile.EnabledCategories.HasFlag(SyncCategories.GraphicsAndUi);
            SyncServerList = _syncProfile.EnabledCategories.HasFlag(SyncCategories.ServerList);
            SyncGraphicsMods = _syncProfile.EnabledCategories.HasFlag(SyncCategories.GraphicsMods);

            CustomMicrosoftClientId = s.CustomMicrosoftClientId ?? string.Empty;
            UseCustomCurseForgeApiKey = s.UseCustomCurseForgeApiKey;
            CurseForgeApiKey = _secretProtector.Unprotect(s.EncryptedCurseForgeApiKeyBase64) ?? string.Empty;
            DiscordRpcEnabled = s.DiscordRpcEnabled;
            DiscordRpcShowServerAddress = s.DiscordRpcShowServerAddress;
            AiAssistantEnabled = s.AiAssistant.IsEnabled;
            AiEndpointUrl = s.AiAssistant.EndpointUrl;
            AiModelName = s.AiAssistant.ModelName;
            AiApiKey = _secretProtector.Unprotect(s.AiAssistant.EncryptedApiKeyBase64) ?? string.Empty;

            DeveloperModeEnabled = s.DeveloperModeEnabled;
            DevEnableLocalServerHost = s.DevEnableLocalServerHost;
            DevEnableSocialPrototype = s.DevEnableSocialPrototype;
            DevVerboseLaunchLogging = s.DevVerboseLaunchLogging;
            DevShowRawDiagnostics = s.DevShowRawDiagnostics;
            DevExperimentalLoaderChannels = s.DevExperimentalLoaderChannels;

            RefreshDiscordRpcStatusText();
        }
        finally
        {
            _isLoading = false;
        }
    }

    [RelayCommand]
    private async Task SelectPlayBarPositionAsync(string mode)
    {
        var right = string.Equals(mode, "right", StringComparison.OrdinalIgnoreCase);
        CompactPlayInSidebar = right;
        await PersistSettingsAsync(s => s.CompactPlayInSidebar = right);
    }

    [RelayCommand]
    private async Task SelectThemeAsync(string presetName)
    {
        if (!Enum.TryParse<ThemePreset>(presetName, out var preset)) return;
        SelectedTheme = preset;
        _themeManager.ApplyTheme(preset);
        await PersistSettingsAsync(s => s.Theme = preset);
    }

    [RelayCommand]
    private async Task SelectAccentAsync(string presetName)
    {
        if (!Enum.TryParse<AccentPreset>(presetName, out var preset)) return;
        SelectedAccent = preset;
        _themeManager.ApplyAccent(preset);
        await PersistSettingsAsync(s => s.Accent = preset);
    }

    [RelayCommand]
    private async Task SelectHomeModeAsync(string modeName)
    {
        if (!Enum.TryParse<HomeScreenMode>(modeName, out var mode)) return;
        SelectedHomeMode = mode;
        await PersistSettingsAsync(s => s.HomeMode = mode);
        _onHomeModeChanged(mode);
    }

    [RelayCommand]
    private async Task SelectLanguageAsync(string langCode)
    {
        SelectedLanguage = langCode == "en" ? "en" : "ru";
        _localization.SetLanguage(SelectedLanguage);
        RefreshDiscordRpcStatusText();
        await PersistSettingsAsync(s => s.Language = SelectedLanguage);
    }

    [RelayCommand]
    private async Task SelectCompanionModeAsync(string modeName)
    {
        if (!Enum.TryParse<CompanionDisplayMode>(modeName, out var mode)) return;
        CompanionMode = mode;
        await PersistSettingsAsync(s => s.CompanionMode = mode);
    }

    [RelayCommand]
    private void ApplyJvmPreset(string preset)
    {
        DefaultJvmArgs = preset switch
        {
            "ZGC" => "-XX:+UseZGC -XX:+ZGenerational",
            "Aikar" => "-XX:+UseG1GC -XX:+ParallelRefProcEnabled -XX:MaxGCPauseMillis=200 -XX:+UnlockExperimentalVMOptions -XX:+DisableExplicitGC",
            _ => "-XX:+UseG1GC -XX:MaxGCPauseMillis=50"
        };
    }

    [RelayCommand]
    private async Task BrowseJavaExeAsync()
    {
        var path = await _dialogService.PickExecutableFileAsync("Выберите javaw.exe");
        if (!string.IsNullOrWhiteSpace(path))
            CustomJavaPath = path;
    }

    [RelayCommand]
    private async Task SaveDefaultsAsync()
    {
        var width = int.TryParse(DefaultWidthText, out var w) && w is >= 640 and <= 7680 ? w : 1280;
        var height = int.TryParse(DefaultHeightText, out var h) && h is >= 480 and <= 4320 ? h : 720;

        DefaultWidthText = width.ToString();
        DefaultHeightText = height.ToString();

        await PersistSettingsAsync(s =>
        {
            s.DefaultRamMb = DefaultRamMb;
            s.DefaultWindowWidth = width;
            s.DefaultWindowHeight = height;
            s.StartFullscreen = StartFullscreen;
            s.DefaultJvmArgs = DefaultJvmArgs.Trim();
            s.AutoDownloadJava = AutoDownloadJava;
            s.CustomJavaPath = string.IsNullOrWhiteSpace(CustomJavaPath) ? null : CustomJavaPath.Trim();
            s.WindowBehaviorOnLaunch = (LauncherWindowBehavior)Math.Clamp(WindowBehaviorIndex, 0, 2);
            s.AutoOpenLogsOnLaunch = AutoOpenLogsOnLaunch;
            s.AutoOpenCrashAnalyzer = AutoOpenCrashAnalyzer;
            s.DefaultPreLaunchCommand = DefaultPreLaunchCommand.Trim();
            s.DefaultPostExitCommand = DefaultPostExitCommand.Trim();
        });

        DefaultsStatusMessage = L("Параметры запуска и Java сохранены.", "Launch and Java defaults saved.");
    }

    [RelayCommand]
    private async Task ScanJavaRuntimesAsync()
    {
        if (IsScanningJava) return;
        IsScanningJava = true;
        JavaManagerStatus = _localization.GetString("Loc.Settings.JavaScanning", "Поиск установленных версий Java...");

        try
        {
            var found = await _javaManager.GetAvailableRuntimesAsync();
            DetectedJavaRuntimes.Clear();
            foreach (var rt in found)
                DetectedJavaRuntimes.Add(new JavaRuntimeRowViewModel(rt));

            OnPropertyChanged(nameof(HasDetectedJavaRuntimes));
            JavaManagerStatus = DetectedJavaRuntimes.Count > 0
                ? string.Format(_localization.GetString("Loc.Settings.JavaFoundFormat", "Найдено версий Java: {0}"), DetectedJavaRuntimes.Count)
                : _localization.GetString("Loc.Settings.JavaNoneFound", "Установленные Java не найдены — при запуске игры нужная версия скачается автоматически.");
        }
        catch (Exception ex)
        {
            JavaManagerStatus = ex.Message;
        }
        finally
        {
            IsScanningJava = false;
        }
    }

    [RelayCommand]
    private async Task InstallManagedJavaAsync(string majorVersionStr)
    {
        if (IsInstallingJava || !int.TryParse(majorVersionStr, out var major))
            return;

        IsInstallingJava = true;
        JavaManagerStatus = L($"Загрузка Java {major}...", $"Downloading Java {major}...");
        string? finalStatus = null;
        try
        {
            var progress = new Progress<double>(p => JavaManagerStatus = $"Java {major}: {p:0}%");
            var rt = await _javaManager.EnsureJavaMajorVersionAsync(major, progress);
            await ScanJavaRuntimesAsync();
            finalStatus = L($"Java {rt.MajorVersion} ({rt.FullVersion}) готова к работе.", $"Java {rt.MajorVersion} ({rt.FullVersion}) is ready.");
        }
        catch (Exception ex)
        {
            finalStatus = L($"Ошибка установки Java {major}: {ex.Message}", $"Java {major} installation failed: {ex.Message}");
        }
        finally
        {
            IsInstallingJava = false;
            if (!string.IsNullOrWhiteSpace(finalStatus))
                JavaManagerStatus = finalStatus;
        }
    }

    [RelayCommand]
    private void SelectDetectedJava(JavaRuntimeRowViewModel row)
    {
        CustomJavaPath = row.ExecutablePath;
        DefaultsStatusMessage = null;
    }

    [RelayCommand]
    private void ClearCustomJavaPath()
    {
        CustomJavaPath = string.Empty;
    }

    [RelayCommand]
    private async Task SaveSyncSettingsAsync()
    {
        var flags = SyncCategories.None;
        if (SyncControlsAndAudio) flags |= SyncCategories.ControlsAndAudio;
        if (SyncGraphicsAndUi) flags |= SyncCategories.GraphicsAndUi;
        if (SyncServerList) flags |= SyncCategories.ServerList;
        if (SyncGraphicsMods) flags |= SyncCategories.GraphicsMods;

        // Always reload latest profile from disk so we never clobber MasterOptions captured during gameplay
        _syncProfile = await _settingsStore.LoadSyncProfileAsync();
        _syncProfile.EnableByDefaultForNewInstances = SyncNewInstancesByDefault;
        _syncProfile.EnabledCategories = flags;
        await _settingsStore.SaveSyncProfileAsync(_syncProfile);
        await PersistSettingsAsync(s => s.SyncNewInstancesByDefault = SyncNewInstancesByDefault);

        SyncStatusMessage = L("Профиль синхронизации настроек сохранён.", "Settings sync profile saved.");
    }

    [RelayCommand]
    private async Task SyncNowAllInstancesAsync()
    {
        if (IsSyncingNow) return;
        IsSyncingNow = true;
        try
        {
            await SaveSyncSettingsAsync();
            var allInstances = await _instanceRepository.GetAllInstancesAsync();
            var optedIn = allInstances
                .Where(i => i.SyncSettingsEnabled)
                .ToList();

            if (optedIn.Count == 0)
            {
                SyncStatusMessage = L(
                    "Нет сборок с включённой синхронизацией. Включите тумблер в настройках нужных сборок.",
                    "No instances have sync enabled. Toggle sync in the settings of instances you want to sync.");
                return;
            }

            // Pick the most recently played/modified instance that actually has options.txt as the pull source
            var pullSource = optedIn
                .Select(inst =>
                {
                    var optPath = Path.Combine(_pathService.GetInstanceGameDirectory(inst.EffectiveFolderKey), "options.txt");
                    var hasOptions = File.Exists(optPath);
                    var optWriteUtc = hasOptions ? new DateTimeOffset(File.GetLastWriteTimeUtc(optPath), TimeSpan.Zero) : DateTimeOffset.MinValue;
                    var effectiveStamp = inst.LastPlayedAt ?? optWriteUtc;
                    return (Instance: inst, HasOptions: hasOptions, Stamp: effectiveStamp);
                })
                .Where(x => x.HasOptions)
                .OrderByDescending(x => x.Stamp)
                .FirstOrDefault()
                .Instance;

            if (pullSource is not null)
                await _settingsSync.PullFromInstanceAsync(pullSource, _syncProfile);

            // Apply safely (line-by-line) to every opted-in instance
            foreach (var inst in optedIn)
                await _settingsSync.ApplyToInstanceAsync(inst, _syncProfile);

            SyncStatusMessage = L(
                $"Синхронизация выполнена: сборок {optedIn.Count}, ключей в профиле {_syncProfile.MasterOptions.Count}.",
                $"Sync complete: {optedIn.Count} instances, {_syncProfile.MasterOptions.Count} option keys.");
        }
        catch (Exception ex)
        {
            SyncStatusMessage = $"Ошибка синхронизации: {ex.Message}";
        }
        finally
        {
            IsSyncingNow = false;
        }
    }

    [RelayCommand]
    private async Task BrowseRootPathAsync()
    {
        var chosen = await _dialogService.PickFolderAsync("Выберите корневую папку данных Wyden", RootDataPath);
        if (!string.IsNullOrWhiteSpace(chosen))
            RootDataPath = chosen;
    }

    [RelayCommand]
    private void OpenRootFolder() => _dialogService.OpenFolderInExplorer(_pathService.RootDirectory);

    [RelayCommand]
    private async Task ApplyRootPathAsync()
    {
        if (IsRelocatingPath) return;

        IsRelocatingPath = true;
        PathStatusMessage = null;
        IsPathStatusError = false;

        try
        {
            await _pathService.RelocateRootAsync(RootDataPath, MoveExistingData);
            await _settingsStore.SaveAsync(_settingsStore.Current);
            RootDataPath = _pathService.RootDirectory;
            PathStatusMessage = $"Корневая папка обновлена: {_pathService.RootDirectory}";
        }
        catch (Exception ex)
        {
            IsPathStatusError = true;
            PathStatusMessage = ex.Message;
        }
        finally
        {
            IsRelocatingPath = false;
        }
    }

    [RelayCommand]
    private async Task SaveProxyAsync()
    {
        ProxyStatusMessage = null;
        IsProxyStatusError = false;

        if (!TryBuildProxySettings(out var proxy, out var validationError))
        {
            IsProxyStatusError = true;
            ProxyStatusMessage = validationError;
            return;
        }

        try
        {
            _httpFactory.ApplyProxySettings(proxy);
            await PersistSettingsAsync(s =>
            {
                s.Proxy = proxy;
                s.MaxConcurrentDownloads = Math.Clamp(MaxConcurrentDownloads, 2, 16);
                s.VerifyDownloadHashes = VerifyDownloadHashes;
            });
            ProxyStatusMessage = "Сетевые настройки и параметры загрузок сохранены.";
        }
        catch (Exception ex)
        {
            IsProxyStatusError = true;
            ProxyStatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task TestProxyAsync()
    {
        if (IsTestingProxy) return;

        ProxyStatusMessage = null;
        IsProxyStatusError = false;

        if (!TryBuildProxySettings(out var proxy, out var validationError))
        {
            IsProxyStatusError = true;
            ProxyStatusMessage = validationError;
            return;
        }

        IsTestingProxy = true;
        try
        {
            var result = await _httpFactory.TestConnectivityAsync(proxy);
            IsProxyStatusError = !result.Success;
            ProxyStatusMessage = result.Message;
        }
        finally
        {
            IsTestingProxy = false;
        }
    }

    [RelayCommand]
    private async Task TestCurseForgeKeyAsync()
    {
        string? normalized = null;
        if (UseCustomCurseForgeApiKey)
        {
            normalized = Wyden.Infrastructure.Catalog.CurseForgeCatalogProvider.NormalizeApiKey(CurseForgeApiKey);
            if (string.IsNullOrWhiteSpace(normalized))
            {
                IsCurseForgeTestError = true;
                CurseForgeTestMessage = "Введите CurseForge API Key перед проверкой.";
                return;
            }
            CurseForgeApiKey = normalized;
        }

        IsTestingCurseForgeKey = true;
        CurseForgeTestMessage = "Проверка CurseForge API (/v1/games/432 и /v1/mods/search)...";
        IsCurseForgeTestError = false;

        try
        {
            var diag = await _catalogService.VerifyCurseForgeKeyAsync(normalized);

            if (diag.SearchSucceeded && diag.GamesSucceeded)
            {
                if (UseCustomCurseForgeApiKey && !string.IsNullOrWhiteSpace(normalized))
                {
                    await PersistSettingsAsync(s =>
                    {
                        s.UseCustomCurseForgeApiKey = true;
                        s.EncryptedCurseForgeApiKeyBase64 = _secretProtector.Protect(normalized);
                    });
                }

                IsCurseForgeTestError = false;
                CurseForgeTestMessage = diag.Message;
            }
            else
            {
                IsCurseForgeTestError = true;
                CurseForgeTestMessage = diag.Message;
            }
        }
        catch (Exception ex)
        {
            IsCurseForgeTestError = true;
            CurseForgeTestMessage = $"Ошибка сети при проверке CurseForge API: {ex.Message}";
        }
        finally
        {
            IsTestingCurseForgeKey = false;
        }
    }

    [RelayCommand]
    private void SelectAiModelPreset(string modelName)
    {
        if (!string.IsNullOrWhiteSpace(modelName))
            AiModelName = modelName;
    }

    [RelayCommand]
    private async Task SaveIntegrationsAsync()
    {
        var normalizedCfKey = Wyden.Infrastructure.Catalog.CurseForgeCatalogProvider.NormalizeApiKey(CurseForgeApiKey);
        if (normalizedCfKey is not null)
            CurseForgeApiKey = normalizedCfKey;

        await PersistSettingsAsync(s =>
        {
            s.CustomMicrosoftClientId = string.IsNullOrWhiteSpace(CustomMicrosoftClientId) ? null : CustomMicrosoftClientId.Trim();
            s.UseCustomCurseForgeApiKey = UseCustomCurseForgeApiKey;
            s.EncryptedCurseForgeApiKeyBase64 = string.IsNullOrWhiteSpace(normalizedCfKey) ? null : _secretProtector.Protect(normalizedCfKey);
            s.DiscordRpcEnabled = DiscordRpcEnabled;
            s.DiscordRpcShowServerAddress = DiscordRpcShowServerAddress;
            s.DiscordRpcApplicationId = null;
            s.AiAssistant = new AiAssistantSettings
            {
                IsEnabled = AiAssistantEnabled,
                EndpointUrl = string.IsNullOrWhiteSpace(AiEndpointUrl) ? "http://localhost:11434/v1" : AiEndpointUrl.Trim(),
                ModelName = string.IsNullOrWhiteSpace(AiModelName) ? "qwen3:8b" : AiModelName.Trim(),
                EncryptedApiKeyBase64 = string.IsNullOrWhiteSpace(AiApiKey) ? null : _secretProtector.Protect(AiApiKey.Trim())
            };
        });

        var rpcStatus = await _presenceService.ReconnectAndVerifyAsync();
        RefreshDiscordRpcStatusText(rpcStatus);
        IntegrationsStatusMessage = L("Настройки интеграций и ИИ сохранены (ключи зашифрованы DPAPI).", "Integration and AI settings saved (keys encrypted with DPAPI).");
    }

    // Storage & unused cache cleanup (Tab 3: Network & Paths)
    [ObservableProperty] private bool _isScanningStorage;
    [ObservableProperty] private bool _isCleaningCache;
    [ObservableProperty] private string _storageInstancesText = "—";
    [ObservableProperty] private string _storageAssetsText = "—";
    [ObservableProperty] private string _storageJavaText = "—";
    [ObservableProperty] private string _storagePoolText = "—";
    [ObservableProperty] private string _storageBackupsText = "—";
    [ObservableProperty] private string _storageCacheText = "—";
    [ObservableProperty] private string _storageTotalText = "—";
    [ObservableProperty] private string? _storageStatusMessage;

    partial void OnStorageStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("storage-status", () => StorageStatusMessage = null, 5500);
        else
            CancelAutoClear("storage-status");
    }

    [RelayCommand]
    private async Task RefreshStorageUsageAsync()
    {
        if (IsScanningStorage) return;
        IsScanningStorage = true;
        try
        {
            var stats = await Task.Run(() =>
            {
                var instances = CalculateDirectorySize(_pathService.InstancesDirectory);
                var assets = CalculateDirectorySize(_pathService.AssetsDirectory)
                           + CalculateDirectorySize(_pathService.LibrariesDirectory)
                           + CalculateDirectorySize(_pathService.VersionsDirectory);
                var java = CalculateDirectorySize(_pathService.JavaDirectory);
                var pool = CalculateDirectorySize(_pathService.AssetPoolDirectory);
                var backups = CalculateDirectorySize(_pathService.BackupsDirectory);
                var cache = CalculateDirectorySize(_pathService.CacheDirectory);
                return (instances, assets, java, pool, backups, cache);
            });

            StorageInstancesText = FormatStorageSize(stats.instances);
            StorageAssetsText = FormatStorageSize(stats.assets);
            StorageJavaText = FormatStorageSize(stats.java);
            StoragePoolText = FormatStorageSize(stats.pool);
            StorageBackupsText = FormatStorageSize(stats.backups);
            StorageCacheText = FormatStorageSize(stats.cache);
            StorageTotalText = FormatStorageSize(stats.instances + stats.assets + stats.java + stats.pool + stats.backups + stats.cache);
        }
        catch (Exception ex)
        {
            StorageStatusMessage = ex.Message;
        }
        finally
        {
            IsScanningStorage = false;
        }
    }

    [RelayCommand]
    private async Task CleanUnusedCacheAsync()
    {
        if (IsCleaningCache || IsScanningStorage) return;
        IsCleaningCache = true;
        StorageStatusMessage = L("Анализ и очистка неиспользуемых файлов...", "Scanning and cleaning unused cache files...");
        try
        {
            var (deletedCount, freedBytes) = await Task.Run(ExecuteSafeUnusedCacheCleanup);
            await RefreshStorageUsageAsync();

            StorageStatusMessage = deletedCount > 0
                ? L($"Очищено: {FormatStorageSize(freedBytes)} (удалено файлов: {deletedCount}).",
                    $"Freed {FormatStorageSize(freedBytes)} ({deletedCount} unused files removed).")
                : L("Неиспользуемых файлов кэша не найдено — всё место занято активными сборками и снапшотами.",
                    "No unused cache files found — all files are referenced by active instances or snapshots.");
        }
        catch (Exception ex)
        {
            StorageStatusMessage = ex.Message;
        }
        finally
        {
            IsCleaningCache = false;
        }
    }

    private (int DeletedCount, long FreedBytes) ExecuteSafeUnusedCacheCleanup()
    {
        var deletedCount = 0;
        long freedBytes = 0;

        // Collect SHA-512 hashes referenced by instance snapshots.
        var snapshotReferencedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(_pathService.InstancesDirectory))
        {
            foreach (var instDir in Directory.EnumerateDirectories(_pathService.InstancesDirectory))
            {
                var snapDir = Path.Combine(instDir, ".wyden-snapshots");
                if (!Directory.Exists(snapDir)) continue;
                foreach (var jsonFile in Directory.EnumerateFiles(snapDir, "*.json"))
                {
                    try
                    {
                        var text = File.ReadAllText(jsonFile);
                        foreach (Match m in Sha512HexRegex.Matches(text))
                            snapshotReferencedHashes.Add(m.Value);
                    }
                    catch { /* ignore unreadable snapshot */ }
                }
            }
        }

        // Remove unreferenced pool files (hardlink count == 1 and not in snapshots).
        if (Directory.Exists(_pathService.AssetPoolDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(_pathService.AssetPoolDirectory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var name = Path.GetFileName(file);
                    if (snapshotReferencedHashes.Contains(name))
                        continue;

                    var linkCount = GetFileHardLinkCount(file);
                    if (linkCount != 1)
                        continue;

                    var len = new FileInfo(file).Length;
                    File.Delete(file);
                    deletedCount++;
                    freedBytes += len;
                }
                catch { /* skip locked file */ }
            }

            // Remove empty hash-prefix folders in pool/
            foreach (var subDir in Directory.EnumerateDirectories(_pathService.AssetPoolDirectory))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(subDir).Any())
                        Directory.Delete(subDir);
                }
                catch { /* ignore */ }
            }
        }

        // Clean disposable cache directories (keep account textures, verified SHA-1 cache, and block icons).
        string[] disposableDirs =
        [
            Path.Combine(_pathService.CacheDirectory, "pool-tmp"),
            Path.Combine(_pathService.CacheDirectory, "skin-thumbs"),
            _pathService.ContentIconsCacheDirectory
        ];

        foreach (var dir in disposableDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var len = new FileInfo(file).Length;
                    File.Delete(file);
                    deletedCount++;
                    freedBytes += len;
                }
                catch { /* skip locked file */ }
            }
        }

        return (deletedCount, freedBytes);
    }

    private string FormatStorageSize(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
            return L($"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} ГБ", $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB");
        if (bytes >= 1024L * 1024L)
            return L($"{bytes / (1024.0 * 1024.0):0.0} МБ", $"{bytes / (1024.0 * 1024.0):0.0} MB");
        if (bytes >= 1024L)
            return L($"{bytes / 1024.0:0} КБ", $"{bytes / 1024.0:0} KB");
        return L($"{bytes} Б", $"{bytes} B");
    }

    private static long CalculateDirectorySize(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return 0;

        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { /* ignore */ }
            }
        }
        catch { /* ignore inaccessible folder */ }
        return total;
    }

    public static int GetFileHardLinkCount(string path)
    {
        if (!OperatingSystem.IsWindows())
            return -1;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(fs.SafeFileHandle, out var info)
                ? (int)info.NumberOfLinks
                : -1;
        }
        catch
        {
            return -1;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    private bool TryBuildProxySettings(out ProxySettings proxy, out string? error)
    {
        var mode = (ProxyMode)Math.Clamp(ProxyModeIndex, 0, 3);
        var port = 8080;

        if (mode is ProxyMode.Http or ProxyMode.Socks5)
        {
            if (string.IsNullOrWhiteSpace(ProxyHost))
            {
                proxy = new ProxySettings();
                error = "Укажите адрес хоста прокси.";
                return false;
            }

            if (!int.TryParse(ProxyPortText, out port) || port is <= 0 or > 65535)
            {
                proxy = new ProxySettings();
                error = "Укажите корректный порт (1–65535).";
                return false;
            }
        }

        proxy = new ProxySettings
        {
            Mode = mode,
            Host = ProxyHost.Trim(),
            Port = port,
            Username = string.IsNullOrWhiteSpace(ProxyUsername) ? null : ProxyUsername.Trim(),
            EncryptedPasswordBase64 = string.IsNullOrEmpty(ProxyPassword) ? null : _secretProtector.Protect(ProxyPassword)
        };
        error = null;
        return true;
    }

    private async Task PersistSettingsAsync(Action<LauncherSettings> mutate)
    {
        if (_isLoading) return;
        var current = _settingsStore.Current;
        mutate(current);
        await _settingsStore.SaveAsync(current);
    }
}
