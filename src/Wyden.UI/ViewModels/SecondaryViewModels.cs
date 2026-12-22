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
