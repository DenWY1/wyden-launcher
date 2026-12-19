using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Storage;
using Wyden.UI.Localization;
using Wyden.UI.Rendering;
using Wyden.UI.Services;

namespace Wyden.UI.ViewModels;

public sealed partial class AccountRowViewModel : ViewModelBase
{
    public AccountRowViewModel(Account account, WriteableBitmap avatar, string offlineLabel = "Оффлайн")
    {
        Model = account;
        _avatar = avatar;
        _offlineLabel = offlineLabel;
    }

    private string _offlineLabel;
    public Account Model { get; }

    [ObservableProperty]
    private WriteableBitmap _avatar;

    public string Id => Model.Id;
    public string Username => Model.Username;
    public string Uuid => Model.Uuid;
    public bool IsActive => Model.IsActive;
    public AccountType AccountType => Model.AccountType;
    public bool IsMicrosoft => AccountType == AccountType.Microsoft;
    public bool IsElyBy => AccountType == AccountType.ElyBy;
    public bool IsOnlineAccount => AccountType is AccountType.Microsoft or AccountType.ElyBy or AccountType.CustomYggdrasil;

    public bool IsSessionExpired =>
        AccountType == AccountType.Microsoft &&
        Model.TokenExpiresAt.HasValue &&
        Model.TokenExpiresAt.Value <= DateTimeOffset.UtcNow;

    public string ProviderLabel => AccountType switch
    {
        AccountType.Microsoft => "Microsoft",
        AccountType.ElyBy => "Ely.by",
        AccountType.CustomYggdrasil => "Yggdrasil",
        _ => _offlineLabel
    };

    public string CapabilitiesSummary
    {
        get
        {
            if (IsSessionExpired)
            {
                return L(
                    "Сессия истекла — обновится при запуске или нажмите «Обновить»",
                    "Session expired — auto-refreshes on launch or click Refresh");
            }

            return AccountType switch
            {
                AccountType.Microsoft => L(
                    "Лицензионные серверы · Скины и плащи синхронизируются",
                    "Licensed servers · Skins and capes sync automatically"),
                AccountType.ElyBy => L(
                    "authlib-injector · Скины и плащи с ely.by",
                    "authlib-injector · Skins and capes from ely.by"),
                AccountType.CustomYggdrasil => L(
                    $"authlib-injector · {FormatHost(Model.AuthServerUrl)}",
                    $"authlib-injector · {FormatHost(Model.AuthServerUrl)}"),
                _ => L(
                    "Одиночная игра и оффлайн-серверы · Без скина в игре",
                    "Singleplayer & offline-mode servers · No in-game skin")
            };
        }
    }

    public void RefreshLocalization(string offlineLabel)
    {
        _offlineLabel = offlineLabel;
        OnPropertyChanged(nameof(ProviderLabel));
        OnPropertyChanged(nameof(CapabilitiesSummary));
    }

    private static string FormatHost(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            return uri.Host;
        return string.IsNullOrWhiteSpace(url) ? "Yggdrasil" : url;
    }
}

public sealed partial class AccountsViewModel : ViewModelBase
{
    private readonly IAccountRepository _accountRepository;
    private readonly ISkinRepository _skinRepository;
    private readonly IPathService _pathService;
    private readonly IMicrosoftAuthService _microsoftAuth;
    private readonly IYggdrasilAuthService _yggdrasilAuth;
    private readonly IPlatformDialogService _dialogService;
    private readonly ILocalizationService _localization;
    private readonly Func<Task> _onAccountsChanged;

    private CancellationTokenSource? _msAuthCts;

    public AccountsViewModel(
        IAccountRepository accountRepository,
        ISkinRepository skinRepository,
        IPathService pathService,
        IMicrosoftAuthService microsoftAuth,
        IYggdrasilAuthService yggdrasilAuth,
        IPlatformDialogService dialogService,
        ILocalizationService localization,
        Func<Task> onAccountsChanged)
    {
        _accountRepository = accountRepository;
        _skinRepository = skinRepository;
        _pathService = pathService;
        _microsoftAuth = microsoftAuth;
        _yggdrasilAuth = yggdrasilAuth;
        _dialogService = dialogService;
        _localization = localization;
        _onAccountsChanged = onAccountsChanged;
    }

    public ObservableCollection<AccountRowViewModel> Accounts { get; } = [];

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _newOfflineUsername = string.Empty;
    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private bool _isStatusError;

    partial void OnStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !IsStatusError)
            ScheduleAutoClear("accounts-status", () => StatusMessage = null, 4000);
        else
            CancelAutoClear("accounts-status");
    }
    [ObservableProperty] private bool _isRefreshingAccount;
    [ObservableProperty] private int _savedAccountsCount;

    // Sub-modals for provider login flows
    [ObservableProperty] private bool _isOfflineModalOpen;
    [ObservableProperty] private bool _isMicrosoftStubOpen;
    [ObservableProperty] private bool _isElyByStubOpen;

    // Live Microsoft Device Code Flow state
    [ObservableProperty] private bool _isMicrosoftBusy;
    [ObservableProperty] private string _microsoftUserCode = string.Empty;
    [ObservableProperty] private string _microsoftVerificationUri = "https://www.microsoft.com/link";
    [ObservableProperty] private string _microsoftModeLabel = "Live Device Code";
    [ObservableProperty] private string _microsoftStatusText = string.Empty;
    [ObservableProperty] private string? _microsoftErrorText;
    [ObservableProperty] private bool _isMicrosoftCodeCopied;

    public bool HasMicrosoftCode => !string.IsNullOrWhiteSpace(MicrosoftUserCode);
    public bool HasMicrosoftError => !string.IsNullOrWhiteSpace(MicrosoftErrorText);

    partial void OnMicrosoftUserCodeChanged(string value) => OnPropertyChanged(nameof(HasMicrosoftCode));
    partial void OnMicrosoftErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasMicrosoftError));

    // Live Ely.by / Custom Yggdrasil Flow state
    [ObservableProperty] private bool _isElyByPreset = true;
    [ObservableProperty] private string _elyByCustomUrl = IYggdrasilAuthService.ElyByApiUrl;
    [ObservableProperty] private string _yggdrasilLogin = string.Empty;
    [ObservableProperty] private string _yggdrasilPassword = string.Empty;
    [ObservableProperty] private string _yggdrasilTotpCode = string.Empty;
    [ObservableProperty] private bool _isYggdrasilBusy;
    [ObservableProperty] private string? _yggdrasilErrorText;

    public bool IsCustomYggdrasilPreset => !IsElyByPreset;
    public bool HasYggdrasilError => !string.IsNullOrWhiteSpace(YggdrasilErrorText);

    partial void OnIsElyByPresetChanged(bool value) => OnPropertyChanged(nameof(IsCustomYggdrasilPreset));
    partial void OnYggdrasilErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasYggdrasilError));

    public void RefreshLocalization()
    {
        var offlineLabel = _localization.GetString("Loc.Account.Offline", L("Оффлайн", "Offline"));
        foreach (var row in Accounts)
            row.RefreshLocalization(offlineLabel);
    }

    public void UpdateActiveAvatar(string? activeAccountId, WriteableBitmap? headPreview)
    {
        if (headPreview is null || string.IsNullOrWhiteSpace(activeAccountId))
            return;

        var row = Accounts.FirstOrDefault(a => a.Id == activeAccountId);
        if (row is not null)
            row.Avatar = headPreview;
    }

    public async Task UpdateAccountsAsync(IReadOnlyList<Account> accounts, WriteableBitmap? activeAccountHead = null)
    {
        var savedSkins = await _skinRepository.GetAllAsync();
        var skinLookup = savedSkins.ToDictionary(s => s.Id, s => s.FilePath);
        var defaultSteve = BuiltInMinecraftTextures.CreateSteveSkin();
        var defaultAlex = BuiltInMinecraftTextures.CreateAlexSkin();
        var offlineLabel = _localization.GetString("Loc.Account.Offline", "Оффлайн");
        var accountSkinsDir = Path.Combine(_pathService.CacheDirectory, "account-skins");

        Accounts.Clear();
        foreach (var acc in accounts)
        {
            WriteableBitmap avatar;
            if (acc.IsActive && activeAccountHead is not null)
            {
                avatar = activeAccountHead;
            }
            else
            {
                PixelTexture? resolvedTex = null;

                if (acc.AccountType != AccountType.Offline)
                {
                    var cachedOnlinePath = Path.Combine(accountSkinsDir, $"{acc.Id}.png");
                    if (File.Exists(cachedOnlinePath))
                        resolvedTex = PixelTexture.TryLoadSkinFromFile(cachedOnlinePath);
                }

                if (resolvedTex is null)
                {
                    if (acc.ActiveSkinId == "builtin:alex")
                    {
                        resolvedTex = defaultAlex;
                    }
                    else if (!string.IsNullOrWhiteSpace(acc.ActiveSkinId) &&
                             skinLookup.TryGetValue(acc.ActiveSkinId, out var path) &&
                             PixelTexture.TryLoadSkinFromFile(path) is { } customTex)
                    {
                        resolvedTex = customTex;
                    }
                    else
                    {
                        resolvedTex = defaultSteve;
                    }
                }

                avatar = resolvedTex.CreateHeadPreview(72);
            }

            Accounts.Add(new AccountRowViewModel(acc, avatar, offlineLabel));
        }

        SavedAccountsCount = Accounts.Count;
    }

    [RelayCommand]
    private void OpenOverlay()
    {
        StatusMessage = null;
        IsStatusError = false;
        CloseSubModals();
        IsOpen = true;
    }

    [RelayCommand]
    private void CloseOverlay()
    {
        CloseSubModals();
        IsOpen = false;
    }

    [RelayCommand]
    private void OpenMicrosoftModal()
    {
        CloseSubModals();
        MicrosoftUserCode = string.Empty;
        MicrosoftVerificationUri = "https://www.microsoft.com/link";
        MicrosoftStatusText = string.Empty;
        MicrosoftErrorText = null;
        IsMicrosoftCodeCopied = false;
        IsMicrosoftStubOpen = true;
        _ = StartMicrosoftDeviceFlowAsync();
    }

    [RelayCommand]
    private async Task StartMicrosoftDeviceFlowAsync()
    {
        CancelMicrosoftAuth();
        var cts = new CancellationTokenSource();
        _msAuthCts = cts;

        IsMicrosoftBusy = true;
        MicrosoftUserCode = string.Empty;
        MicrosoftErrorText = null;
        IsMicrosoftCodeCopied = false;
        MicrosoftStatusText = L("Запрос кода устройства Microsoft...", "Requesting Microsoft device code...");

        try
        {
            var account = await _microsoftAuth.AuthenticateWithDeviceCodeAsync(
                async prompt =>
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        MicrosoftUserCode = prompt.UserCode;
                        MicrosoftVerificationUri = prompt.VerificationUri;
                        MicrosoftModeLabel = prompt.IsCustomAzureMode
                            ? "Custom Azure App (Entra ID)"
                            : "Microsoft Live Device Code";
                        MicrosoftStatusText = L(
                            "Код готов — подтвердите вход в открывшемся окне браузера...",
                            "Code ready — confirm sign-in in your browser...");
                    });

                    // Automatically open system browser (zero WebView!)
                    try { _dialogService.OpenUrlInBrowser(prompt.VerificationUri); } catch { /* user can click button */ }
                },
                status => Dispatcher.UIThread.Post(() => MicrosoftStatusText = status),
                cts.Token);

            IsMicrosoftStubOpen = false;
            IsStatusError = false;
            StatusMessage = L($"Вход Microsoft выполнен: {account.Username}", $"Signed in with Microsoft: {account.Username}");
            await _onAccountsChanged();
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly by closing dialog
        }
        catch (Exception ex)
        {
            MicrosoftErrorText = ex.Message;
            MicrosoftStatusText = string.Empty;
        }
        finally
        {
            if (_msAuthCts == cts)
                IsMicrosoftBusy = false;
        }
    }

    [RelayCommand]
    private async Task CopyMicrosoftCodeAsync()
    {
        if (string.IsNullOrWhiteSpace(MicrosoftUserCode))
            return;

        await _dialogService.CopyTextToClipboardAsync(MicrosoftUserCode);
        IsMicrosoftCodeCopied = true;
        await Task.Delay(2200);
        IsMicrosoftCodeCopied = false;
    }

    [RelayCommand]
    private void OpenMicrosoftVerificationUrl()
    {
        if (!string.IsNullOrWhiteSpace(MicrosoftVerificationUri))
            _dialogService.OpenUrlInBrowser(MicrosoftVerificationUri);
    }

    [RelayCommand]
    private void OpenElyByModal()
    {
        CloseSubModals();
        IsElyByPreset = true;
        ElyByCustomUrl = IYggdrasilAuthService.ElyByApiUrl;
        YggdrasilLogin = string.Empty;
        YggdrasilPassword = string.Empty;
        YggdrasilTotpCode = string.Empty;
        YggdrasilErrorText = null;
        IsElyByStubOpen = true;
    }

    [RelayCommand]
    private void SetYggdrasilPreset(string preset)
    {
        IsElyByPreset = string.Equals(preset, "elyby", StringComparison.OrdinalIgnoreCase);
        if (IsElyByPreset)
            ElyByCustomUrl = IYggdrasilAuthService.ElyByApiUrl;
        else if (string.Equals(ElyByCustomUrl, IYggdrasilAuthService.ElyByApiUrl, StringComparison.OrdinalIgnoreCase))
            ElyByCustomUrl = string.Empty;
        YggdrasilErrorText = null;
    }

    [RelayCommand]
    private async Task SignInYggdrasilAsync()
    {
        if (IsYggdrasilBusy)
            return;

        YggdrasilErrorText = null;
        IsYggdrasilBusy = true;

        try
        {
            var creds = new YggdrasilCredentials(
                AuthServerUrl: IsElyByPreset ? IYggdrasilAuthService.ElyByApiUrl : ElyByCustomUrl,
                UsernameOrEmail: YggdrasilLogin,
                Password: YggdrasilPassword,
                TotpCode: YggdrasilTotpCode,
                IsElyByPreset: IsElyByPreset);

            var account = await _yggdrasilAuth.AuthenticateAsync(creds);

            YggdrasilPassword = string.Empty;
            YggdrasilTotpCode = string.Empty;
            IsElyByStubOpen = false;
            IsStatusError = false;
            var label = account.AccountType == AccountType.ElyBy ? "Ely.by" : "Yggdrasil";
            StatusMessage = L($"Вход {label} выполнен: {account.Username}", $"Signed in with {label}: {account.Username}");
            await _onAccountsChanged();
        }
        catch (Exception ex)
        {
            YggdrasilErrorText = ex.Message;
        }
        finally
        {
            IsYggdrasilBusy = false;
        }
    }

    [RelayCommand]
    private void OpenOfflineModal()
    {
        CloseSubModals();
        NewOfflineUsername = string.Empty;
        IsStatusError = false;
        StatusMessage = null;
        IsOfflineModalOpen = true;
    }

    [RelayCommand]
    private void CloseSubModals()
    {
        CancelMicrosoftAuth();
        IsOfflineModalOpen = false;
        IsMicrosoftStubOpen = false;
        IsElyByStubOpen = false;
        YggdrasilPassword = string.Empty;
        YggdrasilTotpCode = string.Empty;
    }

    private void CancelMicrosoftAuth()
    {
        if (_msAuthCts is null) return;
        try { _msAuthCts.Cancel(); } catch { /* ignore */ }
        _msAuthCts.Dispose();
        _msAuthCts = null;
        IsMicrosoftBusy = false;
    }

    [RelayCommand]
    private void CloseAllModals()
    {
        if (IsOfflineModalOpen || IsMicrosoftStubOpen || IsElyByStubOpen)
        {
            CloseSubModals();
            return;
        }

        IsOpen = false;
    }

    [RelayCommand]
    private async Task AddOfflineAccountAsync()
    {
        var nick = NewOfflineUsername.Trim();
        if (nick.Length is < 3 or > 16 || !Regex.IsMatch(nick, "^[A-Za-z0-9_]{3,16}$"))
        {
            IsStatusError = true;
            StatusMessage = L(
                "Ник должен содержать 3–16 латинских букв, цифр или «_» без пробелов.",
                "Username must be 3–16 letters, numbers, or '_' with no spaces.");
            return;
        }

        // Reuse existing offline account with the same nickname instead of creating duplicates
        var existingAll = await _accountRepository.GetAllAsync();
        var duplicate = existingAll.FirstOrDefault(a =>
            a.AccountType == AccountType.Offline &&
            string.Equals(a.Username, nick, StringComparison.OrdinalIgnoreCase));

        if (duplicate is not null)
        {
            duplicate.Username = nick;
            duplicate.LastUsedAt = DateTimeOffset.UtcNow;
            await _accountRepository.UpsertAsync(duplicate);
            await _accountRepository.SetActiveAsync(duplicate.Id);

            NewOfflineUsername = string.Empty;
            IsStatusError = false;
            StatusMessage = L(
                $"Профиль «{nick}» уже существует — выбран активным.",
                $"Offline profile \"{nick}\" already exists — switched to active.");
            IsOfflineModalOpen = false;
            await _onAccountsChanged();
            return;
        }

        var account = new Account
        {
            Username = nick,
            Uuid = SqliteLauncherDatabase.GenerateOfflineUuid(nick),
            AccountType = AccountType.Offline,
            IsActive = true,
            LastUsedAt = DateTimeOffset.UtcNow
        };

        await _accountRepository.UpsertAsync(account);
        await _accountRepository.SetActiveAsync(account.Id);

        NewOfflineUsername = string.Empty;
        IsStatusError = false;
        StatusMessage = string.Format(
            _localization.GetString("Loc.Accounts.CreatedFormat", "Оффлайн-профиль «{0}» создан и выбран активным."),
            nick);
        IsOfflineModalOpen = false;
        await _onAccountsChanged();
    }

    [RelayCommand]
    private async Task ActivateAccountAsync(AccountRowViewModel row)
    {
        await _accountRepository.SetActiveAsync(row.Id);
        IsStatusError = false;
        StatusMessage = string.Format(
            _localization.GetString("Loc.Accounts.SwitchedFormat", "Активный аккаунт переключён на «{0}»."),
            row.Username);
        await _onAccountsChanged();
    }

    [RelayCommand]
    private async Task RefreshAccountSessionAsync(AccountRowViewModel row)
    {
        if (IsRefreshingAccount || !row.IsOnlineAccount)
            return;

        IsRefreshingAccount = true;
        IsStatusError = false;
        StatusMessage = string.Format(
            _localization.GetString("Loc.Accounts.RefreshingFormat", "Обновление сессии «{0}»..."),
            row.Username);

        try
        {
            Account refreshed = row.AccountType == AccountType.Microsoft
                ? await _microsoftAuth.RefreshAsync(row.Model)
                : await _yggdrasilAuth.RefreshAccountAsync(row.Model);

            await _accountRepository.UpsertAsync(refreshed);
            IsStatusError = false;
            StatusMessage = string.Format(
                _localization.GetString("Loc.Accounts.RefreshedFormat", "Сессия аккаунта «{0}» успешно обновлена."),
                refreshed.Username);
            await _onAccountsChanged();
        }
        catch (Exception ex)
        {
            IsStatusError = true;
            StatusMessage = ex.Message;
        }
        finally
        {
            IsRefreshingAccount = false;
        }
    }

    [RelayCommand]
    private async Task DeleteAccountAsync(AccountRowViewModel row)
    {
        if (Accounts.Count <= 1)
        {
            IsStatusError = true;
            StatusMessage = _localization.GetString("Loc.Accounts.ErrDeleteLast", "Нельзя удалить единственный аккаунт.");
            return;
        }

        var wasActive = row.IsActive;
        await _accountRepository.DeleteAsync(row.Id);
        if (wasActive)
        {
            var remaining = await _accountRepository.GetAllAsync();
            var fallback = remaining.FirstOrDefault();
            if (fallback is not null)
                await _accountRepository.SetActiveAsync(fallback.Id);
        }

        IsStatusError = false;
        StatusMessage = string.Format(
            _localization.GetString("Loc.Accounts.DeletedFormat", "Аккаунт «{0}» удалён."),
            row.Username);
        await _onAccountsChanged();
    }
}

public sealed class LocalHostLogEntry
{
    public LocalHostLogEntry(string timestamp, string level, string message)
    {
        Timestamp = timestamp;
        Level = level;
        Message = message;
    }

    public string Timestamp { get; }
    public string Level { get; }
    public string Message { get; }
    public string FormattedLine => $"[{Timestamp} {Level}] {Message}";
    public bool IsWarn => string.Equals(Level, "WARN", StringComparison.OrdinalIgnoreCase);
    public bool IsError => string.Equals(Level, "ERROR", StringComparison.OrdinalIgnoreCase);
}

public sealed partial class LocalHostedServerViewModel : ViewModelBase
{
    public LocalHostedServerViewModel(
        string name,
        string core,
        string minecraftVersion,
        int ramMb,
        int port)
    {
        Id = Guid.NewGuid().ToString("N");
        _name = name;
        _core = core;
        _minecraftVersion = minecraftVersion;
        _ramMb = ramMb;
        _port = port;
        _motd = $"Локальный сервер {name}";
    }

    public string Id { get; }
    public ObservableCollection<LocalHostLogEntry> ConsoleLogs { get; } = [];

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _core;
    [ObservableProperty] private string _minecraftVersion;
    [ObservableProperty] private int _ramMb;
    [ObservableProperty] private int _port;
    [ObservableProperty] private bool _isOnline;
    [ObservableProperty] private string _cpuUsageText = "0.0%";
    [ObservableProperty] private string _ramUsedText = "0 МБ";
    [ObservableProperty] private string _diskUsedText = "0 МБ";
    [ObservableProperty] private string _jvmArgs = "-XX:+UseG1GC -XX:+ParallelRefProcEnabled -XX:MaxGCPauseMillis=200";
    [ObservableProperty] private string _javaProfile = "Авто (Eclipse Temurin)";

    // server.properties visual model
    [ObservableProperty] private string _motd;
    [ObservableProperty] private int _maxPlayers = 20;
    [ObservableProperty] private int _gamemodeIndex; // 0=Survival, 1=Creative, 2=Adventure
    [ObservableProperty] private int _difficultyIndex = 2; // 0=Peaceful, 1=Easy, 2=Normal, 3=Hard
    [ObservableProperty] private int _viewDistance = 10;
    [ObservableProperty] private bool _onlineMode = true;
    [ObservableProperty] private bool _pvpEnabled = true;
    [ObservableProperty] private bool _whitelistEnabled;
    [ObservableProperty] private bool _commandBlocksEnabled;
    [ObservableProperty] private bool _autoRestartOnCrash = true;

    public string AddressDisplay => $"localhost:{Port}";
    public string CoreVersionLabel => $"{Core} · {MinecraftVersion}";
    public string RamLimitDisplay => $"{RamMb / 1024.0:0.#} ГБ";
    public string RamMetricsDisplay => $"{RamUsedText} / {RamLimitDisplay}";

    partial void OnPortChanged(int value) => OnPropertyChanged(nameof(AddressDisplay));
    partial void OnCoreChanged(string value) => OnPropertyChanged(nameof(CoreVersionLabel));
    partial void OnMinecraftVersionChanged(string value) => OnPropertyChanged(nameof(CoreVersionLabel));
    partial void OnRamMbChanged(int value)
    {
        OnPropertyChanged(nameof(RamLimitDisplay));
        OnPropertyChanged(nameof(RamMetricsDisplay));
    }
    partial void OnRamUsedTextChanged(string value) => OnPropertyChanged(nameof(RamMetricsDisplay));

    public override string ToString() => Name;
}

public sealed partial class ServerHostViewModel : ViewModelBase
{
    public IReadOnlyList<string> AvailableServerCores { get; } =
        ["Paper", "Purpur", "Fabric Server", "NeoForge Server", "Forge Server", "Vanilla Server"];

    public IReadOnlyList<string> AvailableVersions { get; } =
        ["1.21.4", "1.21.1", "1.20.4", "1.20.1", "1.19.4", "1.16.5", "1.12.2"];

    public IReadOnlyList<string> AvailableJavaProfiles { get; } =
        ["Авто (Eclipse Temurin)", "Java 21 (Temurin)", "Java 17 (Temurin)", "Java 8 (Temurin)"];

    public ObservableCollection<LocalHostedServerViewModel> LocalServers { get; } = [];
    public ObservableCollection<LocalHostLogEntry> FilteredConsoleLogs { get; } = [];

    // Navigation: 0=Console, 1=Settings, 2=Files, 3=Backups, 4=Plugins, 5=Versions, 6=Players, 7=Startup, 8=Properties
    [ObservableProperty] private int _activeNavIndex;
    [ObservableProperty] private LocalHostedServerViewModel? _selectedServer;
    [ObservableProperty] private int _consoleFilterIndex; // 0=All, 1=Info, 2=Warn/Err
    [ObservableProperty] private string _consoleCommandInput = string.Empty;
    [ObservableProperty] private string? _panelNotice;

    partial void OnPanelNoticeChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("host-notice", () => PanelNotice = null, 4000);
        else
            CancelAutoClear("host-notice");
    }

    // Create Local Server Modal
    [ObservableProperty] private bool _isCreateStubModalOpen;
    [ObservableProperty] private string _draftServerName = "Мой сервер 1.21.4";
    [ObservableProperty] private string _selectedServerCore = "Paper";
    [ObservableProperty] private string _selectedVersion = "1.21.4";
    [ObservableProperty] private int _draftRamMb = 4096;
    [ObservableProperty] private string _draftPortText = "25565";
    [ObservableProperty] private bool _draftAcceptEula = true;

    public event EventHandler? ConsoleOutputAppended;

    public bool HasLocalServers => LocalServers.Count > 0;
    public bool HasSelectedServer => SelectedServer is not null;
    public bool IsSelectedOnline => SelectedServer?.IsOnline == true;
    public bool IsSelectedOffline => SelectedServer is null || !SelectedServer.IsOnline;
    public bool CanStartSelected => SelectedServer is { IsOnline: false };
    public bool CanRestartOrStopSelected => SelectedServer is { IsOnline: true };

    public string HeaderServerName => SelectedServer?.Name ?? "Локальный сервер не выбран";
    public string HeaderAddress => SelectedServer?.AddressDisplay ?? "localhost:25565";
    public string HeaderCoreVersion => SelectedServer?.CoreVersionLabel ?? "Paper · 1.21.4";
    public string HeaderCpu => SelectedServer?.CpuUsageText ?? "0.0%";
    public string HeaderRam => SelectedServer?.RamMetricsDisplay ?? "0 МБ / 4 ГБ";
    public string HeaderDisk => SelectedServer?.DiskUsedText ?? "0 МБ";

    public bool IsNavConsole => ActiveNavIndex == 0;
    public bool IsNavSettings => ActiveNavIndex == 1;
    public bool IsNavFiles => ActiveNavIndex == 2;
    public bool IsNavBackups => ActiveNavIndex == 3;
    public bool IsNavPlugins => ActiveNavIndex == 4;
    public bool IsNavVersions => ActiveNavIndex == 5;
    public bool IsNavPlayers => ActiveNavIndex == 6;
    public bool IsNavStartup => ActiveNavIndex == 7;
    public bool IsNavProperties => ActiveNavIndex == 8;

    public bool IsConsoleFilterAll => ConsoleFilterIndex == 0;
    public bool IsConsoleFilterInfo => ConsoleFilterIndex == 1;
    public bool IsConsoleFilterWarn => ConsoleFilterIndex == 2;
    public bool HasConsoleLogs => FilteredConsoleLogs.Count > 0;

    public string DraftRamDisplay => L($"{DraftRamMb} МБ ({DraftRamMb / 1024.0:0.#} ГБ)", $"{DraftRamMb} MB ({DraftRamMb / 1024.0:0.#} GB)");

    partial void OnDraftRamMbChanged(int value) => OnPropertyChanged(nameof(DraftRamDisplay));

    partial void OnActiveNavIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsNavConsole));
        OnPropertyChanged(nameof(IsNavSettings));
        OnPropertyChanged(nameof(IsNavFiles));
        OnPropertyChanged(nameof(IsNavBackups));
        OnPropertyChanged(nameof(IsNavPlugins));
        OnPropertyChanged(nameof(IsNavVersions));
        OnPropertyChanged(nameof(IsNavPlayers));
        OnPropertyChanged(nameof(IsNavStartup));
        OnPropertyChanged(nameof(IsNavProperties));
    }

    partial void OnConsoleFilterIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsConsoleFilterAll));
        OnPropertyChanged(nameof(IsConsoleFilterInfo));
        OnPropertyChanged(nameof(IsConsoleFilterWarn));
        RebuildFilteredConsole();
    }

    partial void OnSelectedServerChanged(LocalHostedServerViewModel? value)
    {
        NotifyServerStateProperties();
        RebuildFilteredConsole();
    }

    [RelayCommand]
    private void SelectNav(string idxStr)
    {
        if (int.TryParse(idxStr, out var idx))
            ActiveNavIndex = Math.Clamp(idx, 0, 8);
    }

    [RelayCommand]
    private void SelectConsoleFilter(string idxStr)
    {
        if (int.TryParse(idxStr, out var idx))
            ConsoleFilterIndex = Math.Clamp(idx, 0, 2);
    }

    [RelayCommand]
    private void OpenCreateServerStub()
    {
        PanelNotice = null;
        DraftServerName = $"Local {SelectedServerCore} {SelectedVersion}";
        IsCreateStubModalOpen = true;
    }

    [RelayCommand]
    private void CloseCreateServerStub() => IsCreateStubModalOpen = false;

    [RelayCommand]
    private void SendConsoleCommand()
    {
        ConsoleCommandInput = string.Empty;
    }

    [RelayCommand]
    private void ClearHostConsole()
    {
        if (SelectedServer is null) return;
        SelectedServer.ConsoleLogs.Clear();
        RebuildFilteredConsole();
    }

    [RelayCommand]
    private void ApplyHostJvmPreset(string preset)
    {
        if (SelectedServer is null) return;
        SelectedServer.JvmArgs = preset switch
        {
            "Aikar" => "-XX:+UseG1GC -XX:+ParallelRefProcEnabled -XX:MaxGCPauseMillis=200 -XX:+UnlockExperimentalVMOptions -XX:+DisableExplicitGC -XX:G1NewSizePercent=30 -XX:G1MaxNewSizePercent=40",
            "ZGC" => "-XX:+UseZGC -XX:+ZGenerational",
            _ => "-XX:+UseG1GC -XX:+UnlockExperimentalVMOptions"
        };
    }

    private void RebuildFilteredConsole()
    {
        FilteredConsoleLogs.Clear();
        if (SelectedServer is not null)
        {
            foreach (var entry in SelectedServer.ConsoleLogs)
            {
                if (ConsoleFilterIndex == 1 && (entry.IsWarn || entry.IsError)) continue;
                if (ConsoleFilterIndex == 2 && !entry.IsWarn && !entry.IsError) continue;
                FilteredConsoleLogs.Add(entry);
            }
        }

        OnPropertyChanged(nameof(HasConsoleLogs));
        ConsoleOutputAppended?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyServerStateProperties()
    {
        OnPropertyChanged(nameof(HasSelectedServer));
        OnPropertyChanged(nameof(IsSelectedOnline));
        OnPropertyChanged(nameof(IsSelectedOffline));
        OnPropertyChanged(nameof(CanStartSelected));
        OnPropertyChanged(nameof(CanRestartOrStopSelected));
        OnPropertyChanged(nameof(HeaderServerName));
        OnPropertyChanged(nameof(HeaderAddress));
        OnPropertyChanged(nameof(HeaderCoreVersion));
        OnPropertyChanged(nameof(HeaderCpu));
        OnPropertyChanged(nameof(HeaderRam));
        OnPropertyChanged(nameof(HeaderDisk));
    }
}
