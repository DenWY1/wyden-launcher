using System.Collections.ObjectModel;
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

public sealed partial class QuickServerViewModel : ViewModelBase
{
    private readonly ILocalizationService _localization;
    private ServerPingResult? _lastResult;

    public QuickServerViewModel(ServerEntry model, IImage fallbackIcon, ILocalizationService localization)
    {
        Model = model;
        _localization = localization;
        _icon = DecodeFavicon(model.LastIconBase64) ?? fallbackIcon;
        _statusText = _localization.GetString("Loc.Showcase.ServerPinging", "Проверка...");
    }

    public ServerEntry Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string Address => Model.Address;
    public int Port => Model.Port;
    public string DisplayAddress => Port == 25565 ? Address : $"{Address}:{Port}";

    [ObservableProperty] private IImage _icon;
    [ObservableProperty] private bool _isPinging = true;
    [ObservableProperty] private bool _isOnline;
    [ObservableProperty] private int _onlinePlayers;
    [ObservableProperty] private int _maxPlayers;
    [ObservableProperty] private int _latencyMs;
    [ObservableProperty] private string _statusText;
    [ObservableProperty] private string _pingText = "—";
    [ObservableProperty] private string _versionHint = string.Empty;
    [ObservableProperty] private string _motd = string.Empty;

    public bool IsOffline => !IsPinging && !IsOnline;
    public bool IsLowPing => IsOnline && LatencyMs is > 0 and <= 90;
    public bool IsMediumPing => IsOnline && LatencyMs is > 90 and <= 180;
    public bool IsHighPing => IsOnline && LatencyMs > 180;
    public bool HasVersionHint => !string.IsNullOrWhiteSpace(VersionHint);

    public void RefreshLocalization()
    {
        if (IsPinging)
        {
            StatusText = _localization.GetString("Loc.Showcase.ServerPinging", "Проверка...");
            return;
        }

        if (_lastResult is not null)
            ApplyPingResult(_lastResult);
    }

    public void MarkPinging()
    {
        IsPinging = true;
        StatusText = _localization.GetString("Loc.Showcase.ServerPinging", "Проверка...");
        PingText = "...";
        NotifyDerived();
    }

    public void ApplyPingResult(ServerPingResult result)
    {
        _lastResult = result;
        IsPinging = false;
        IsOnline = result.IsOnline;

        if (result.IsOnline)
        {
            OnlinePlayers = result.OnlinePlayers;
            MaxPlayers = result.MaxPlayers;
            LatencyMs = result.LatencyMs;
            var onlineWord = _localization.GetString("Loc.Showcase.ServerOnlineWord", "онлайн");
            var msUnit = _localization.GetString("Loc.Common.Ms", "мс");
            StatusText = MaxPlayers > 0
                ? $"{OnlinePlayers:N0} / {MaxPlayers:N0}"
                : $"{OnlinePlayers:N0} {onlineWord}";
            PingText = $"{LatencyMs} {msUnit}";
            VersionHint = result.VersionName ?? string.Empty;
            Motd = result.MotdPlain ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(result.FaviconBase64))
            {
                var decoded = DecodeFavicon(result.FaviconBase64);
                if (decoded is not null)
                    Icon = decoded;
            }
        }
        else
        {
            OnlinePlayers = 0;
            MaxPlayers = 0;
            LatencyMs = 0;
            StatusText = _localization.GetString("Loc.Showcase.ServerOffline", "Оффлайн");
            PingText = "—";
            VersionHint = string.Empty;
        }

        NotifyDerived();
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(IsOffline));
        OnPropertyChanged(nameof(IsLowPing));
        OnPropertyChanged(nameof(IsMediumPing));
        OnPropertyChanged(nameof(IsHighPing));
        OnPropertyChanged(nameof(HasVersionHint));
    }

    public static Bitmap? DecodeFavicon(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
            return null;

        try
        {
            var bytes = Convert.FromBase64String(base64);
            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }
}

public sealed partial class JoinInstanceOption : ViewModelBase
{
    public JoinInstanceOption(InstanceCardViewModel card, bool isSelected = false)
    {
        Card = card;
        _isSelected = isSelected;
    }

    public InstanceCardViewModel Card { get; }

    [ObservableProperty]
    private bool _isSelected;
}

public enum SocialFriendStatus
{
    Online = 0,
    InGame = 1,
    DoNotDisturb = 2,
    Offline = 3
}

public sealed class SocialChatMessageViewModel : ViewModelBase
{
    public SocialChatMessageViewModel(
        string senderName,
        string text,
        string timeLabel,
        bool isOutgoing,
        WriteableBitmap avatar,
        bool isInviteCard = false,
        string? inviteInstanceName = null)
    {
        SenderName = senderName;
        Text = text;
        TimeLabel = timeLabel;
        IsOutgoing = isOutgoing;
        Avatar = avatar;
        IsInviteCard = isInviteCard;
        InviteInstanceName = inviteInstanceName;
    }

    public string SenderName { get; }
    public string Text { get; }
    public string TimeLabel { get; }
    public bool IsOutgoing { get; }
    public bool IsIncoming => !IsOutgoing;
    public WriteableBitmap Avatar { get; }
    public bool IsInviteCard { get; }
    public string? InviteInstanceName { get; }
}

public sealed partial class SocialFriendViewModel : ViewModelBase
{
    public SocialFriendViewModel(
        string id,
        string username,
        string friendCode,
        SocialFriendStatus status,
        string activityText,
        WriteableBitmap avatar,
        int unreadCount = 0)
    {
        Id = id;
        Username = username;
        FriendCode = friendCode;
        _status = status;
        _activityText = activityText;
        Avatar = avatar;
        _unreadCount = unreadCount;
    }

    public string Id { get; }
    public string Username { get; }
    public string FriendCode { get; }
    public WriteableBitmap Avatar { get; }
    public ObservableCollection<SocialChatMessageViewModel> Messages { get; } = [];

    [ObservableProperty] private SocialFriendStatus _status;
    [ObservableProperty] private string _activityText;
    [ObservableProperty] private int _unreadCount;
    [ObservableProperty] private bool _isSelected;

    public bool IsOnlineOrInGame => Status is SocialFriendStatus.Online or SocialFriendStatus.InGame;
    public bool IsDnd => Status == SocialFriendStatus.DoNotDisturb;
    public bool IsOffline => Status == SocialFriendStatus.Offline;
    public bool HasUnread => UnreadCount > 0;
    public double RowOpacity => IsOffline ? 0.62 : 1.0;

    partial void OnStatusChanged(SocialFriendStatus value)
    {
        OnPropertyChanged(nameof(IsOnlineOrInGame));
        OnPropertyChanged(nameof(IsDnd));
        OnPropertyChanged(nameof(IsOffline));
        OnPropertyChanged(nameof(RowOpacity));
    }

    partial void OnUnreadCountChanged(int value) => OnPropertyChanged(nameof(HasUnread));
}

public sealed class SocialFriendRequestViewModel : ViewModelBase
{
    public SocialFriendRequestViewModel(
        string id,
        string username,
        string friendCode,
        string subtitle,
        WriteableBitmap avatar,
        bool isIncoming)
    {
        Id = id;
        Username = username;
        FriendCode = friendCode;
        Subtitle = subtitle;
        Avatar = avatar;
        IsIncoming = isIncoming;
    }

    public string Id { get; }
    public string Username { get; }
    public string FriendCode { get; }
    public string Subtitle { get; }
    public WriteableBitmap Avatar { get; }
    public bool IsIncoming { get; }
}

public sealed partial class HomeShowcaseViewModel : ViewModelBase
{
    private readonly IPathService _pathService;
    private readonly ISettingsStore _settingsStore;
    private readonly IPlatformDialogService _dialogService;
    private readonly IServerRepository _serverRepository;
    private readonly IServerPinger _serverPinger;
    private readonly ILocalizationService _localization;
    private readonly Action<InstanceCardViewModel> _onSelectInstance;
    private readonly Action _onPlayRequested;
    private readonly Action _onNavigateInstances;
    private readonly Action<int> _onOpenActiveInstanceTab;
    private readonly Action _onOpenActiveInstanceCatalog;
    private readonly Action _onCreateNewInstance;
    private readonly Action _onImportInstances;
    private readonly Action _onOpenCatalog;
    private readonly Action _onOpenAccounts;
    private readonly Action _onNavigateSkins;
    private readonly Action _onImportSkinDirectly;
    private readonly Func<Task> _onToggleCape;
    private readonly Action _onNavigateServers;
    private readonly Action _onOpenConsole;
    private readonly Action _onCancelOrStop;
    private readonly Action<QuickServerViewModel> _onRequestJoinServer;
    private readonly Func<Task> _onServersMutated;

    public HomeShowcaseViewModel(
        IPathService pathService,
        ISettingsStore settingsStore,
        IPlatformDialogService dialogService,
        IServerRepository serverRepository,
        IServerPinger serverPinger,
        ILocalizationService localization,
        Action<InstanceCardViewModel> onSelectInstance,
        Action onPlayRequested,
        Action onNavigateInstances,
        Action<int> onOpenActiveInstanceTab,
        Action onOpenActiveInstanceCatalog,
        Action onCreateNewInstance,
        Action onImportInstances,
        Action onOpenCatalog,
        Action onOpenAccounts,
        Action onNavigateSkins,
        Action onImportSkinDirectly,
        Func<Task> onToggleCape,
        Action onNavigateServers,
        Action onOpenConsole,
        Action onCancelOrStop,
        Action<QuickServerViewModel> onRequestJoinServer,
        Func<Task> onServersMutated)
    {
        _pathService = pathService;
        _settingsStore = settingsStore;
        _dialogService = dialogService;
        _serverRepository = serverRepository;
        _serverPinger = serverPinger;
        _localization = localization;
        _onSelectInstance = onSelectInstance;
        _onPlayRequested = onPlayRequested;
        _onNavigateInstances = onNavigateInstances;
        _onOpenActiveInstanceTab = onOpenActiveInstanceTab;
        _onOpenActiveInstanceCatalog = onOpenActiveInstanceCatalog;
        _onCreateNewInstance = onCreateNewInstance;
        _onImportInstances = onImportInstances;
        _onOpenCatalog = onOpenCatalog;
        _onOpenAccounts = onOpenAccounts;
        _onNavigateSkins = onNavigateSkins;
        _onImportSkinDirectly = onImportSkinDirectly;
        _onToggleCape = onToggleCape;
        _onNavigateServers = onNavigateServers;
        _onOpenConsole = onOpenConsole;
        _onCancelOrStop = onCancelOrStop;
        _onRequestJoinServer = onRequestJoinServer;
        _onServersMutated = onServersMutated;
    }

    private bool _devSocialSeeded;
    private int _friendCodeSalt;

    public ObservableCollection<InstanceCardViewModel> QuickInstances { get; } = [];
    public ObservableCollection<QuickServerViewModel> QuickServers { get; } = [];
    public ObservableCollection<SocialFriendViewModel> DevFriends { get; } = [];
    public ObservableCollection<SocialFriendViewModel> BlockedFriends { get; } = [];
    public ObservableCollection<SocialFriendRequestViewModel> IncomingFriendRequests { get; } = [];
    public ObservableCollection<SocialFriendRequestViewModel> OutgoingFriendRequests { get; } = [];

    // Dev Mode Social Prototype (TitleBar Friends Drawer + standalone native SocialChatWindow)
    public event EventHandler? OpenSocialChatWindowRequested;
    public event EventHandler? CloseSocialChatWindowRequested;
    public event EventHandler? ChatMessagesUpdated;

    [ObservableProperty] private bool _showDevSocialTab;
    [ObservableProperty] private bool _isFriendsDrawerOpen;
    [ObservableProperty] private bool _isChatAddFriendView;
    [ObservableProperty] private int _addFriendSubTabIndex; // 0=Добавить, 1=Входящие, 2=Отправленные, 3=Заблокированные
    [ObservableProperty] private int _mySocialStatusIndex; // 0 = В сети, 1 = Не беспокоить, 2 = Невидимка
    [ObservableProperty] private WriteableBitmap? _myAvatar;
    [ObservableProperty] private string _myFriendCode = "WYN-4821";
    [ObservableProperty] private bool _isMyCodeCopied;
    [ObservableProperty] private SocialFriendViewModel? _selectedFriend;
    [ObservableProperty] private string _chatDraftText = string.Empty;
    [ObservableProperty] private string _addFriendCodeDraft = string.Empty;
    [ObservableProperty] private string? _socialNoticeText;

    public bool IsMyStatusOnline => MySocialStatusIndex == 0;
    public bool IsMyStatusDnd => MySocialStatusIndex == 1;
    public bool IsMyStatusInvisible => MySocialStatusIndex == 2;
    public bool HasSelectedFriend => SelectedFriend is not null;
    public bool ShowActiveChatPane => !IsChatAddFriendView && SelectedFriend is not null;
    public bool ShowAddFriendPane => IsChatAddFriendView || SelectedFriend is null;
    public bool HasDevFriends => DevFriends.Count > 0;
    public bool HasBlockedFriends => BlockedFriends.Count > 0;
    public bool HasIncomingRequests => IncomingFriendRequests.Count > 0;
    public bool HasOutgoingRequests => OutgoingFriendRequests.Count > 0;
    public int IncomingRequestsCount => IncomingFriendRequests.Count;
    public bool HasSocialAlerts => IncomingFriendRequests.Count > 0 || DevFriends.Any(f => f.UnreadCount > 0);

    public bool IsAddSubTabAdd => AddFriendSubTabIndex == 0;
    public bool IsAddSubTabIncoming => AddFriendSubTabIndex == 1;
    public bool IsAddSubTabOutgoing => AddFriendSubTabIndex == 2;
    public bool IsAddSubTabBlocked => AddFriendSubTabIndex == 3;

    public string IncomingTabLabel => IncomingFriendRequests.Count > 0
        ? string.Format(_localization.GetString("Loc.Social.IncomingCountFormat", "Входящие запросы ({0})"), IncomingFriendRequests.Count)
        : _localization.GetString("Loc.Social.IncomingTab", "Входящие запросы");

    public string OutgoingTabLabel => OutgoingFriendRequests.Count > 0
        ? string.Format(_localization.GetString("Loc.Social.OutgoingCountFormat", "Отправленные ({0})"), OutgoingFriendRequests.Count)
        : _localization.GetString("Loc.Social.OutgoingTab", "Отправленные");

    public string BlockedSectionLabel => string.Format(
        _localization.GetString("Loc.Social.BlockedCountFormat", "Заблокированные ({0})"),
        BlockedFriends.Count);

    public string MySocialStatusLabel => MySocialStatusIndex switch
    {
        1 => _localization.GetString("Loc.Social.StatusDnd", "Не беспокоить"),
        2 => _localization.GetString("Loc.Social.StatusInvisible", "Невидимка"),
        _ => _localization.GetString("Loc.Social.StatusOnline", "В сети")
    };

    public string OnlineFriendsBadge => DevFriends.Count(f => f.Status != SocialFriendStatus.Offline).ToString();

    partial void OnShowDevSocialTabChanged(bool value)
    {
        if (value)
        {
            EnsureDevSocialSeeded();
        }
        else
        {
            IsFriendsDrawerOpen = false;
            CloseSocialChatWindowRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnAddFriendSubTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsAddSubTabAdd));
        OnPropertyChanged(nameof(IsAddSubTabIncoming));
        OnPropertyChanged(nameof(IsAddSubTabOutgoing));
        OnPropertyChanged(nameof(IsAddSubTabBlocked));
    }

    partial void OnIsChatAddFriendViewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowActiveChatPane));
        OnPropertyChanged(nameof(ShowAddFriendPane));
    }

    partial void OnMySocialStatusIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsMyStatusOnline));
        OnPropertyChanged(nameof(IsMyStatusDnd));
        OnPropertyChanged(nameof(IsMyStatusInvisible));
        OnPropertyChanged(nameof(MySocialStatusLabel));
        NotifyFriendsMeta();
    }

    partial void OnSelectedFriendChanged(SocialFriendViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedFriend));
        OnPropertyChanged(nameof(ShowActiveChatPane));
        OnPropertyChanged(nameof(ShowAddFriendPane));
    }

    [ObservableProperty] private InstanceCardViewModel? _selectedInstance;
    [ObservableProperty] private string _accountUsername = "Player";
    [ObservableProperty] private string _greetingText = "Привет, Player!";
    [ObservableProperty] private string _accountTypeLabel = "Оффлайн";
    [ObservableProperty] private bool _isOfflineAccount = true;
    [ObservableProperty] private string _lastSessionSubtitle = "Выберите сборку и нажмите «Играть»";
    [ObservableProperty] private string _capeStatusLabel = "Плащ: выкл";
    [ObservableProperty] private bool _isCapeEquipped;
    [ObservableProperty] private bool _isTogglingCape;

    [ObservableProperty] private PixelTexture? _skinTexture;
    [ObservableProperty] private PixelTexture? _capeTexture;
    [ObservableProperty] private bool _isSlimModel;
    [ObservableProperty] private bool _isWalkingAnimation;
    [ObservableProperty] private bool _autoRotate;
    [ObservableProperty] private bool _isRefreshingServers;

    // Live launch & running status for Home Launch Dock / Compact Right Panel
    [ObservableProperty] private bool _compactPlayInSidebar;
    [ObservableProperty] private bool _isLaunching;
    [ObservableProperty] private bool _isGameRunning;
    [ObservableProperty] private string _launchStatusText = string.Empty;
    [ObservableProperty] private double _launchProgressPercent;
    [ObservableProperty] private bool _isLaunchProgressIndeterminate;

    public bool ShowBottomPlayDock => !CompactPlayInSidebar;
    public bool HasSelectedInstance => SelectedInstance is not null;
    public bool HasQuickInstances => QuickInstances.Count > 0;
    public bool IsIdlePlayState => !IsLaunching && !IsGameRunning;
    public bool ShowConsoleShortcut => IsLaunching || IsGameRunning;

    partial void OnSelectedInstanceChanged(InstanceCardViewModel? value) => OnPropertyChanged(nameof(HasSelectedInstance));

    partial void OnCompactPlayInSidebarChanged(bool value) => OnPropertyChanged(nameof(ShowBottomPlayDock));

    partial void OnIsLaunchingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsIdlePlayState));
        OnPropertyChanged(nameof(ShowConsoleShortcut));
    }

    partial void OnIsGameRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(IsIdlePlayState));
        OnPropertyChanged(nameof(ShowConsoleShortcut));
    }

    // Всплывающее окно «Добавить сервер»
    [ObservableProperty] private bool _isAddServerModalOpen;
    [ObservableProperty] private string _newServerName = string.Empty;
    [ObservableProperty] private string _newServerAddress = string.Empty;
    [ObservableProperty] private string _newServerPortText = "25565";
    [ObservableProperty] private string? _addServerError;

    public bool IsIdleAnimation => !IsWalkingAnimation;
    public bool HasQuickServers => QuickServers.Count > 0;

    partial void OnIsWalkingAnimationChanged(bool value) => OnPropertyChanged(nameof(IsIdleAnimation));

    public async Task InitializeServersAsync(bool allowInitialSeed = true)
    {
        var saved = await _serverRepository.GetAllAsync();

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var existingById = QuickServers.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
            QuickServers.Clear();
            var fallback = IsometricVoxelIconEngine.GetComposedIcon("slate", "grass", 96);
            foreach (var entry in saved)
            {
                if (existingById.TryGetValue(entry.Id, out var prev) &&
                    string.Equals(prev.Address, entry.Address, StringComparison.OrdinalIgnoreCase) &&
                    prev.Port == entry.Port &&
                    string.Equals(prev.Name, entry.Name, StringComparison.Ordinal))
                {
                    QuickServers.Add(prev);
                }
                else
                {
                    QuickServers.Add(new QuickServerViewModel(entry, fallback, _localization));
                }
            }

            OnPropertyChanged(nameof(HasQuickServers));
        });

        _ = RefreshUnpingedOrAllServersAsync();
    }

    public Task ReloadServersFromDbAsync() => InitializeServersAsync(allowInitialSeed: false);

    private async Task RefreshUnpingedOrAllServersAsync()
    {
        var toPing = QuickServers.Where(s => s.IsPinging).ToList();
        if (toPing.Count == 0)
            return;

        var tasks = toPing.Select(PingSingleServerAsync);
        await Task.WhenAll(tasks);
    }

    public void RefreshLocalization()
    {
        GreetingText = string.Format(_localization.GetString("Loc.Showcase.GreetingFormat", "Привет, {0}!"), AccountUsername);
        CapeStatusLabel = CapeTexture is not null
            ? _localization.GetString("Loc.Showcase.CapeOn", "Плащ: вкл")
            : _localization.GetString("Loc.Showcase.CapeOff", "Плащ: выкл");
        LastSessionSubtitle = BuildLastSessionSubtitle(SelectedInstance);

        foreach (var s in QuickServers)
            s.RefreshLocalization();

        OnPropertyChanged(nameof(MySocialStatusLabel));
        NotifyFriendsMeta();
    }

    [RelayCommand]
    private async Task RefreshAllServersAsync()
    {
        if (IsRefreshingServers || QuickServers.Count == 0)
            return;

        IsRefreshingServers = true;
        try
        {
            var snapshot = QuickServers.ToList();
            foreach (var item in snapshot)
                item.MarkPinging();

            var tasks = snapshot.Select(PingSingleServerAsync);
            await Task.WhenAll(tasks);
        }
        finally
        {
            IsRefreshingServers = false;
        }
    }

    private async Task PingSingleServerAsync(QuickServerViewModel vm)
    {
        var result = await _serverPinger.PingAsync(vm.Address, vm.Port);
        vm.ApplyPingResult(result);

        if (result.IsOnline && (!string.IsNullOrWhiteSpace(result.FaviconBase64) || !string.IsNullOrWhiteSpace(result.MotdPlain)))
        {
            vm.Model.LastMotd = result.MotdPlain;
            if (!string.IsNullOrWhiteSpace(result.FaviconBase64))
                vm.Model.LastIconBase64 = result.FaviconBase64;
            try
            {
                await _serverRepository.UpsertAsync(vm.Model);
            }
            catch
            {
                // Ignore transient DB write errors during background ping cache update
            }
        }
    }

    public void UpdateInstances(
        IReadOnlyList<InstanceCardViewModel> instances,
        InstanceCardViewModel? selected,
        Account? activeAccount,
        string accountTypeLabel)
    {
        QuickInstances.Clear();
        foreach (var item in instances
            .OrderByDescending(i => i.Model.LastPlayedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(i => i.Model.CreatedAt)
            .Take(8))
        {
            QuickInstances.Add(item);
        }

        SelectedInstance = selected;
        OnPropertyChanged(nameof(HasQuickInstances));
        OnPropertyChanged(nameof(HasSelectedInstance));
        AccountUsername = activeAccount?.Username ?? "Player";
        MyFriendCode = $"WYN-{Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(AccountUsername)) % 9000 + 1000}";
        IsOfflineAccount = activeAccount is null || activeAccount.AccountType == AccountType.Offline;
        GreetingText = string.Format(_localization.GetString("Loc.Showcase.GreetingFormat", "Привет, {0}!"), AccountUsername);
        AccountTypeLabel = accountTypeLabel;
        LastSessionSubtitle = BuildLastSessionSubtitle(selected);
    }

    private string BuildLastSessionSubtitle(InstanceCardViewModel? instance)
    {
        if (instance is null)
            return _localization.GetString("Loc.Showcase.CreateFirstHint", "Создайте сборку, чтобы начать игру");

        return instance.Model.LastPlayedAt.HasValue
            ? string.Format(_localization.GetString("Loc.Showcase.LastLaunchShortFormat", "Последний запуск: {0}"), instance.LastPlayedShortLabel)
            : string.Empty;
    }

    public void UpdateAppearance(PixelTexture skin, PixelTexture? cape, SkinModelVariant variant)
    {
        SkinTexture = skin;
        CapeTexture = cape;
        IsSlimModel = variant == SkinModelVariant.Slim;
        IsCapeEquipped = cape is not null;
        MyAvatar = skin.CreateHeadPreview(56);
        CapeStatusLabel = cape is not null
            ? _localization.GetString("Loc.Showcase.CapeOn", "Плащ: вкл")
            : _localization.GetString("Loc.Showcase.CapeOff", "Плащ: выкл");
    }

    [RelayCommand]
    private void SelectQuickInstance(InstanceCardViewModel card) => _onSelectInstance(card);

    [RelayCommand]
    private void ToggleWalking() => IsWalkingAnimation = !IsWalkingAnimation;

    [RelayCommand]
    private void SetPoseIdle() => IsWalkingAnimation = false;

    [RelayCommand]
    private void SetPoseWalk() => IsWalkingAnimation = true;

    [RelayCommand]
    private void ToggleAutoRotate() => AutoRotate = !AutoRotate;

    [RelayCommand]
    private void Play() => _onPlayRequested();

    [RelayCommand]
    private void CancelOrStop() => _onCancelOrStop();

    [RelayCommand]
    private void OpenConsole() => _onOpenConsole();

    [RelayCommand]
    private void OpenFolder()
    {
        if (SelectedInstance is null) return;
        _dialogService.OpenFolderInExplorer(_pathService.GetInstanceGameDirectory(SelectedInstance.Model.EffectiveFolderKey));
    }

    [RelayCommand]
    private void OpenMods() => _onOpenActiveInstanceTab(0);

    [RelayCommand]
    private void OpenResourcePacks() => _onOpenActiveInstanceTab(1);

    [RelayCommand]
    private void OpenShaders() => _onOpenActiveInstanceTab(2);

    [RelayCommand]
    private void OpenInstanceSettings() => _onOpenActiveInstanceTab(5);

    [RelayCommand]
    private void OpenActiveInstanceCatalog() => _onOpenActiveInstanceCatalog();

    [RelayCommand]
    private void OpenAllInstances() => _onNavigateInstances();

    [RelayCommand]
    private void CreateNewInstance() => _onCreateNewInstance();

    [RelayCommand]
    private void ImportInstances() => _onImportInstances();

    [RelayCommand]
    private void OpenCatalog() => _onOpenCatalog();

    [RelayCommand]
    private void OpenAccounts() => _onOpenAccounts();

    [RelayCommand]
    private void OpenSkins() => _onNavigateSkins();

    [RelayCommand]
    private void ImportSkinDirectly() => _onImportSkinDirectly();

    [RelayCommand]
    private async Task ToggleCapeAsync()
    {
        if (IsTogglingCape)
            return;

        IsTogglingCape = true;
        try
        {
            await _onToggleCape();
        }
        finally
        {
            IsTogglingCape = false;
        }
    }

    [RelayCommand]
    private void OpenServers() => _onNavigateServers();

    // --- Делегирование в единое глобальное окно входа на сервер ---

    [RelayCommand]
    private void OpenJoinServerModal(QuickServerViewModel server)
    {
        IsAddServerModalOpen = false;
        _onRequestJoinServer(server);
    }

    // --- Всплывающее окно «Добавить сервер» ---

    [RelayCommand]
    private void OpenAddServerModal()
    {
        NewServerName = string.Empty;
        NewServerAddress = string.Empty;
        NewServerPortText = "25565";
        AddServerError = null;
        IsAddServerModalOpen = true;
    }

    [RelayCommand]
    private void CloseAddServerModal() => IsAddServerModalOpen = false;

    [RelayCommand]
    private async Task ConfirmAddServerAsync()
    {
        var addr = NewServerAddress.Trim();
        if (string.IsNullOrWhiteSpace(addr))
        {
            AddServerError = _localization.GetString("Loc.Showcase.AddServerErrAddress", "Укажите IP-адрес или домен сервера.");
            return;
        }

        var port = 25565;
        if (addr.Contains(':'))
        {
            var split = addr.Split(':');
            addr = split[0].Trim();
            if (split.Length > 1 && int.TryParse(split[1].Trim(), out var parsedInline) && parsedInline is > 0 and <= 65535)
                port = parsedInline;
        }
        else if (int.TryParse(NewServerPortText.Trim(), out var parsedPort) && parsedPort is > 0 and <= 65535)
        {
            port = parsedPort;
        }

        var name = string.IsNullOrWhiteSpace(NewServerName) ? addr : NewServerName.Trim();
        var model = new ServerEntry
        {
            Name = name,
            Address = addr,
            Port = port,
            SortOrder = QuickServers.Count
        };

        await _serverRepository.UpsertAsync(model);
        if (!_settingsStore.Current.HasSeededDefaultServers)
        {
            _settingsStore.Current.HasSeededDefaultServers = true;
            await _settingsStore.SaveAsync(_settingsStore.Current);
        }

        var fallback = IsometricVoxelIconEngine.GetComposedIcon("slate", "grass", 96);
        var vm = new QuickServerViewModel(model, fallback, _localization);
        QuickServers.Add(vm);
        OnPropertyChanged(nameof(HasQuickServers));
        IsAddServerModalOpen = false;

        _ = PingSingleServerAsync(vm);
        _ = _onServersMutated();
    }

    [RelayCommand]
    private async Task RemoveQuickServerAsync(QuickServerViewModel server)
    {
        QuickServers.Remove(server);
        OnPropertyChanged(nameof(HasQuickServers));
        await _serverRepository.DeleteAsync(server.Id);
        await _onServersMutated();
    }

    /// <summary>
    /// Перемещает карточку сервера в реальном времени во время перетаскивания (для плавной FLIP-анимации).
    /// </summary>
    public bool MoveServerLive(string draggedId, string targetId)
    {
        if (string.IsNullOrWhiteSpace(draggedId) ||
            string.IsNullOrWhiteSpace(targetId) ||
            string.Equals(draggedId, targetId, StringComparison.Ordinal))
            return false;

        var fromIndex = -1;
        var toIndex = -1;
        for (var i = 0; i < QuickServers.Count; i++)
        {
            if (QuickServers[i].Id == draggedId) fromIndex = i;
            if (QuickServers[i].Id == targetId) toIndex = i;
        }

        if (fromIndex < 0 || toIndex < 0 || fromIndex == toIndex)
            return false;

        var item = QuickServers[fromIndex];
        QuickServers.RemoveAt(fromIndex);
        QuickServers.Insert(toIndex, item);
        return true;
    }

    /// <summary>
    /// Сохраняет новый порядок серверов в SQLite и синхронизирует вкладку «Серверы».
    /// </summary>
    public async Task CommitServerReorderAsync()
    {
        var updates = new List<(string ServerId, int SortOrder)>(QuickServers.Count);
        for (var i = 0; i < QuickServers.Count; i++)
        {
            QuickServers[i].Model.SortOrder = i;
            updates.Add((QuickServers[i].Id, i));
        }

        await _serverRepository.UpdateSortOrdersAsync(updates);
        await _onServersMutated();
    }

    // Social panel and chat window commands

    [RelayCommand]
    private void ToggleFriendsDrawer()
    {
        if (!ShowDevSocialTab) return;
        EnsureDevSocialSeeded();
        IsFriendsDrawerOpen = !IsFriendsDrawerOpen;
    }

    [RelayCommand]
    private void CloseFriendsDrawer()
    {
        IsFriendsDrawerOpen = false;
    }

    [RelayCommand]
    private void OpenChatWindow()
    {
        if (!ShowDevSocialTab) return;
        EnsureDevSocialSeeded();
        if (SelectedFriend is null && DevFriends.Count > 0)
        {
            SelectedFriend = DevFriends[0];
            SelectedFriend.IsSelected = true;
            SelectedFriend.UnreadCount = 0;
        }

        IsChatAddFriendView = SelectedFriend is null;
        IsFriendsDrawerOpen = false;
        OpenSocialChatWindowRequested?.Invoke(this, EventArgs.Empty);
        ChatMessagesUpdated?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void CycleMySocialStatus()
    {
        MySocialStatusIndex = (MySocialStatusIndex + 1) % 3;
    }

    [RelayCommand]
    private void OpenAddFriendModal()
    {
        if (!ShowDevSocialTab) return;
        EnsureDevSocialSeeded();
        SocialNoticeText = null;
        AddFriendCodeDraft = string.Empty;
        IsMyCodeCopied = false;
        AddFriendSubTabIndex = 0;
        IsChatAddFriendView = true;
        IsFriendsDrawerOpen = false;
        OpenSocialChatWindowRequested?.Invoke(this, EventArgs.Empty);
        ChatMessagesUpdated?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenBlockedListInChat()
    {
        if (!ShowDevSocialTab) return;
        EnsureDevSocialSeeded();
        SocialNoticeText = null;
        AddFriendSubTabIndex = 3;
        IsChatAddFriendView = true;
        IsFriendsDrawerOpen = false;
        OpenSocialChatWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenIncomingRequestsInChat()
    {
        if (!ShowDevSocialTab) return;
        EnsureDevSocialSeeded();
        SocialNoticeText = null;
        AddFriendSubTabIndex = 1;
        IsChatAddFriendView = true;
        IsFriendsDrawerOpen = false;
        OpenSocialChatWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void SelectAddFriendSubTab(string idxStr)
    {
        if (int.TryParse(idxStr, out var idx))
            AddFriendSubTabIndex = Math.Clamp(idx, 0, 3);
    }

    [RelayCommand]
    private void ToggleChatAddFriendView()
    {
        if (IsChatAddFriendView && SelectedFriend is not null)
        {
            IsChatAddFriendView = false;
            SocialNoticeText = null;
        }
        else
        {
            SocialNoticeText = null;
            AddFriendCodeDraft = string.Empty;
            IsMyCodeCopied = false;
            AddFriendSubTabIndex = 0;
            IsChatAddFriendView = true;
        }
    }

    [RelayCommand]
    private void ReturnToActiveChat()
    {
        if (SelectedFriend is not null)
        {
            IsChatAddFriendView = false;
            SocialNoticeText = null;
        }
    }

    [RelayCommand]
    private async Task CopyMyFriendCodeAsync()
    {
        await _dialogService.CopyTextToClipboardAsync(MyFriendCode);
        IsMyCodeCopied = true;
        await Task.Delay(2000);
        IsMyCodeCopied = false;
    }

    [RelayCommand]
    private void RegenerateMyFriendCode()
    {
        _friendCodeSalt++;
        var seed = HashCode.Combine(AccountUsername.ToLowerInvariant(), _friendCodeSalt, Environment.TickCount);
        var num = Math.Abs(seed) % 9000 + 1000;
        MyFriendCode = $"WYN-{num}";
        IsMyCodeCopied = false;
        SocialNoticeText = string.Format(
            _localization.GetString("Loc.Social.CodeRegeneratedFormat", "Новый код друга: {0}"),
            MyFriendCode);
    }

    [RelayCommand]
    private async Task ShareMyFriendCodeAsync()
    {
        var inviteText = string.Format(
            _localization.GetString("Loc.Social.ShareInviteTextFormat", "Добавь меня в Wyden! Код друга: {0} ({1})"),
            MyFriendCode,
            AccountUsername);
        await _dialogService.CopyTextToClipboardAsync(inviteText);
        SocialNoticeText = _localization.GetString("Loc.Social.ShareCopiedNotice", "Приглашение с вашим кодом скопировано в буфер обмена.");
    }

    [RelayCommand]
    private void AddFriendByCode()
    {
        var raw = AddFriendCodeDraft.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        var isFriendCode = raw.StartsWith("WYN-", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("DXN-", StringComparison.OrdinalIgnoreCase);
        var cleanName = isFriendCode
            ? $"Player_{raw[4..]}"
            : raw;
        var code = isFriendCode
            ? raw.ToUpperInvariant()
            : $"WYN-{Math.Abs(raw.GetHashCode()) % 9000 + 1000}";

        var avatar = BuiltInMinecraftTextures.CreateSteveSkin().CreateHeadPreview(56);
        var outgoing = new SocialFriendRequestViewModel(
            Guid.NewGuid().ToString("N"),
            cleanName,
            code,
            _localization.GetString("Loc.Social.RequestSentJustNow", "Запрос отправлен · только что"),
            avatar,
            isIncoming: false);

        OutgoingFriendRequests.Insert(0, outgoing);
        NotifyFriendsMeta();
        AddFriendCodeDraft = string.Empty;
        SocialNoticeText = string.Format(
            _localization.GetString("Loc.Social.RequestSentConfirmFormat", "Запрос в друзья отправлен игроку {0}."),
            cleanName);
    }

    [RelayCommand]
    private void AcceptIncomingRequest(SocialFriendRequestViewModel req)
    {
        if (!IncomingFriendRequests.Remove(req))
            return;

        PromoteRequestToFriend(req);
    }

    [RelayCommand]
    private void DeclineIncomingRequest(SocialFriendRequestViewModel req)
    {
        IncomingFriendRequests.Remove(req);
        NotifyFriendsMeta();
    }

    [RelayCommand]
    private void CancelOutgoingRequest(SocialFriendRequestViewModel req)
    {
        OutgoingFriendRequests.Remove(req);
        NotifyFriendsMeta();
    }

    [RelayCommand]
    private void AcceptOutgoingRequestDemo(SocialFriendRequestViewModel req)
    {
        if (!OutgoingFriendRequests.Remove(req))
            return;

        PromoteRequestToFriend(req);
    }

    private void PromoteRequestToFriend(SocialFriendRequestViewModel req)
    {
        var added = new SocialFriendViewModel(
            req.Id,
            req.Username,
            req.FriendCode,
            SocialFriendStatus.Online,
            _localization.GetString("Loc.Social.ActivityInLauncher", "В лаунчере"),
            req.Avatar);
        added.Messages.Add(new SocialChatMessageViewModel(
            req.Username,
            _localization.GetString("Loc.Social.DemoAddedGreeting", "Привет! Добавил тебя в друзья, зови играть."),
            DateTime.Now.ToString("HH:mm"),
            isOutgoing: false,
            avatar: req.Avatar));

        DevFriends.Insert(0, added);
        NotifyFriendsMeta();
        SocialNoticeText = string.Format(
            _localization.GetString("Loc.Social.AddedConfirmFormat", "{0} добавлен(а) в список друзей."),
            req.Username);
    }

    [RelayCommand]
    private void OpenFriendChat(SocialFriendViewModel friend)
    {
        foreach (var f in DevFriends)
            f.IsSelected = ReferenceEquals(f, friend);

        friend.UnreadCount = 0;
        SelectedFriend = friend;
        IsChatAddFriendView = false;
        SocialNoticeText = null;
        IsFriendsDrawerOpen = false;
        NotifyFriendsMeta();
        OpenSocialChatWindowRequested?.Invoke(this, EventArgs.Empty);
        ChatMessagesUpdated?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RemoveFriend(SocialFriendViewModel? friend)
    {
        var target = friend ?? SelectedFriend;
        if (target is null) return;

        DevFriends.Remove(target);
        BlockedFriends.Remove(target);

        if (ReferenceEquals(SelectedFriend, target))
        {
            SelectedFriend = DevFriends.FirstOrDefault();
            if (SelectedFriend is not null)
                SelectedFriend.IsSelected = true;
            else
                IsChatAddFriendView = true;
        }

        NotifyFriendsMeta();
    }

    [RelayCommand]
    private void BlockFriend(SocialFriendViewModel? friend)
    {
        var target = friend ?? SelectedFriend;
        if (target is null) return;

        DevFriends.Remove(target);
        target.IsSelected = false;
        target.UnreadCount = 0;
        if (!BlockedFriends.Contains(target))
            BlockedFriends.Insert(0, target);

        if (ReferenceEquals(SelectedFriend, target))
        {
            SelectedFriend = DevFriends.FirstOrDefault();
            if (SelectedFriend is not null)
                SelectedFriend.IsSelected = true;
            else
                IsChatAddFriendView = true;
        }

        NotifyFriendsMeta();
    }

    [RelayCommand]
    private void UnblockFriend(SocialFriendViewModel friend)
    {
        if (BlockedFriends.Remove(friend))
        {
            DevFriends.Add(friend);
            NotifyFriendsMeta();
        }
    }

    private void NotifyFriendsMeta()
    {
        OnPropertyChanged(nameof(OnlineFriendsBadge));
        OnPropertyChanged(nameof(HasDevFriends));
        OnPropertyChanged(nameof(HasBlockedFriends));
        OnPropertyChanged(nameof(HasIncomingRequests));
        OnPropertyChanged(nameof(HasOutgoingRequests));
        OnPropertyChanged(nameof(IncomingRequestsCount));
        OnPropertyChanged(nameof(HasSocialAlerts));
        OnPropertyChanged(nameof(IncomingTabLabel));
        OnPropertyChanged(nameof(OutgoingTabLabel));
        OnPropertyChanged(nameof(BlockedSectionLabel));
    }

    [RelayCommand]
    private void SendChatMessage()
    {
        if (SelectedFriend is null)
            return;

        var text = ChatDraftText.Trim();
        if (string.IsNullOrWhiteSpace(text))
            return;

        var target = SelectedFriend;
        ChatDraftText = string.Empty;
        var myAv = MyAvatar ?? BuiltInMinecraftTextures.CreateSteveSkin().CreateHeadPreview(56);
        target.Messages.Add(new SocialChatMessageViewModel(
            AccountUsername,
            text,
            DateTime.Now.ToString("HH:mm"),
            isOutgoing: true,
            avatar: myAv));
        ChatMessagesUpdated?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void InviteFriendToActiveInstance()
    {
        if (SelectedFriend is null)
            return;

        var packName = SelectedInstance?.Name ?? "Vanilla 1.21.4";
        var ver = SelectedInstance?.FullVersionSummary ?? "1.21.4";
        var myAv = MyAvatar ?? BuiltInMinecraftTextures.CreateSteveSkin().CreateHeadPreview(56);
        SelectedFriend.Messages.Add(new SocialChatMessageViewModel(
            AccountUsername,
            ver,
            DateTime.Now.ToString("HH:mm"),
            isOutgoing: true,
            avatar: myAv,
            isInviteCard: true,
            inviteInstanceName: packName));
        ChatMessagesUpdated?.Invoke(this, EventArgs.Empty);
    }

    private void EnsureDevSocialSeeded()
    {
        if (_devSocialSeeded)
            return;
        _devSocialSeeded = true;

        MyAvatar ??= BuiltInMinecraftTextures.CreateSteveSkin().CreateHeadPreview(56);
        NotifyFriendsMeta();
    }
}
