using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Localization;
using Wyden.UI.Services;

namespace Wyden.UI.ViewModels;

public sealed record LinkedInstanceOption(string? InstanceId, string DisplayName);

public sealed partial class ServerCardViewModel : ViewModelBase
{
    public ServerCardViewModel(ServerEntry model, string linkedInstanceName)
    {
        Model = model;
        _linkedInstanceName = linkedInstanceName;
        if (!string.IsNullOrWhiteSpace(model.LastIconBase64))
            Favicon = DecodeBase64Icon(model.LastIconBase64);
        if (!string.IsNullOrWhiteSpace(model.LastMotd))
            Motd = model.LastMotd;
    }

    public ServerEntry Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string Address => Model.Address;
    public int Port => Model.Port;
    public string DisplayAddress => Model.Port == 25565 ? Model.Address : $"{Model.Address}:{Model.Port}";

    private long _lastLatencyMs;
    [ObservableProperty] private bool _isPinging = true;
    [ObservableProperty] private bool _isOnline;
    [ObservableProperty] private string _playersLabel = "—";
    [ObservableProperty] private string _pingLabel = "—";
    [ObservableProperty] private string _versionLabel = string.Empty;
    [ObservableProperty] private string _motd = string.Empty;
    [ObservableProperty] private string _linkedInstanceName;
    [ObservableProperty] private Bitmap? _favicon;

    public bool HasVersion => !string.IsNullOrWhiteSpace(VersionLabel);
    public bool HasMotd => !string.IsNullOrWhiteSpace(Motd);

    partial void OnVersionLabelChanged(string value) => OnPropertyChanged(nameof(HasVersion));
    partial void OnMotdChanged(string value) => OnPropertyChanged(nameof(HasMotd));

    public void ApplyPingResult(ServerPingResult result, bool isEnglish = false)
    {
        IsPinging = false;
        IsOnline = result.IsOnline;

        if (result.IsOnline)
        {
            _lastLatencyMs = result.LatencyMs;
            PlayersLabel = $"{result.OnlinePlayers:N0} / {result.MaxPlayers:N0}";
            PingLabel = isEnglish ? $"{result.LatencyMs} ms" : $"{result.LatencyMs} мс";
            VersionLabel = result.VersionName ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(result.MotdPlain))
                Motd = result.MotdPlain;
            if (!string.IsNullOrWhiteSpace(result.FaviconBase64))
                Favicon = DecodeBase64Icon(result.FaviconBase64);
        }
        else
        {
            PlayersLabel = isEnglish ? "Offline" : "Оффлайн";
            PingLabel = "—";
            if (string.IsNullOrWhiteSpace(Motd) && !string.IsNullOrWhiteSpace(result.ErrorMessage))
                Motd = result.ErrorMessage;
        }
    }

    public void RefreshLocalizedLabels(bool isEnglish)
    {
        if (IsPinging)
            return;

        if (IsOnline)
            PingLabel = isEnglish ? $"{_lastLatencyMs} ms" : $"{_lastLatencyMs} мс";
        else
            PlayersLabel = isEnglish ? "Offline" : "Оффлайн";
    }

    private static Bitmap? DecodeBase64Icon(string base64OrDataUri)
    {
        try
        {
            var raw = base64OrDataUri;
            var comma = raw.IndexOf(',');
            if (comma >= 0) raw = raw[(comma + 1)..];
            var bytes = Convert.FromBase64String(raw.Trim());
            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }
}

public sealed partial class ServersViewModel : ViewModelBase
{
    private readonly IServerRepository _serverRepository;
    private readonly IServerPinger _serverPinger;
    private readonly IPlatformDialogService _dialogService;
    private readonly ILocalizationService _localization;
    private readonly Action<ServerCardViewModel> _onJoinServerRequested;
    private readonly Func<Task> _onServersChanged;

    private List<ServerCardViewModel> _allCards = [];
    private List<Instance> _availableInstances = [];
    private string? _editingServerId;
    private bool _hasLoadedOnce;

    public ServersViewModel(
        IServerRepository serverRepository,
        IServerPinger serverPinger,
        IPlatformDialogService dialogService,
        ILocalizationService localization,
        Action<ServerCardViewModel> onJoinServerRequested,
        Func<Task> onServersChanged)
    {
        _serverRepository = serverRepository;
        _serverPinger = serverPinger;
        _dialogService = dialogService;
        _localization = localization;
        _onJoinServerRequested = onJoinServerRequested;
        _onServersChanged = onServersChanged;
        _localization.LanguageChanged += (_, _) => Dispatcher.UIThread.Post(RefreshCardLocalizations);
    }

    private void RefreshCardLocalizations()
    {
        var isEn = string.Equals(_localization.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
        RebuildLinkedInstanceOptions();
        foreach (var card in _allCards)
        {
            card.RefreshLocalizedLabels(isEn);
            card.LinkedInstanceName = ResolveLinkedInstanceName(card.Model.LinkedInstanceId);
        }
    }

    public ObservableCollection<ServerCardViewModel> FilteredServers { get; } = [];
    public ObservableCollection<LinkedInstanceOption> LinkedInstanceOptions { get; } = [];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private string? _statusMessage;

    partial void OnStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("servers-status", () => StatusMessage = null, 4000);
        else
            CancelAutoClear("servers-status");
    }

    // Add / Edit server modal
    [ObservableProperty] private bool _isEditorModalOpen;
    [ObservableProperty] private string _editorModalTitle = "Добавить сервер";
    [ObservableProperty] private string _draftName = string.Empty;
    [ObservableProperty] private string _draftAddress = string.Empty;
    [ObservableProperty] private LinkedInstanceOption? _draftLinkedInstance;
    [ObservableProperty] private string? _draftError;

    partial void OnSearchQueryChanged(string value) => ApplyFilter();

    public void UpdateInstances(IReadOnlyList<Instance> instances)
    {
        _availableInstances = instances.ToList();
        RebuildLinkedInstanceOptions();

        foreach (var card in _allCards)
            card.LinkedInstanceName = ResolveLinkedInstanceName(card.Model.LinkedInstanceId);
    }

    public async Task EnsureLoadedAsync()
    {
        if (!_hasLoadedOnce)
        {
            _hasLoadedOnce = true;
            await LoadAndPingAsync();
        }
    }

    public async Task ReloadFromDbAsync()
    {
        if (!_hasLoadedOnce)
            return;

        var entries = await _serverRepository.GetAllAsync();
        var existingById = _allCards.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var updatedCards = new List<ServerCardViewModel>(entries.Count);
        var newlyAdded = new List<ServerCardViewModel>();

        foreach (var entry in entries)
        {
            if (existingById.TryGetValue(entry.Id, out var existing) &&
                string.Equals(existing.Name, entry.Name, StringComparison.Ordinal) &&
                string.Equals(existing.Address, entry.Address, StringComparison.OrdinalIgnoreCase) &&
                existing.Port == entry.Port)
            {
                existing.Model.SortOrder = entry.SortOrder;
                existing.Model.LinkedInstanceId = entry.LinkedInstanceId;
                existing.LinkedInstanceName = ResolveLinkedInstanceName(entry.LinkedInstanceId);
                updatedCards.Add(existing);
            }
            else
            {
                var created = new ServerCardViewModel(entry, ResolveLinkedInstanceName(entry.LinkedInstanceId));
                updatedCards.Add(created);
                newlyAdded.Add(created);
            }
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _allCards = updatedCards;
            ApplyFilter();
        });

        if (newlyAdded.Count > 0)
            _ = PingCardsAsync(newlyAdded);
    }

    private async Task PingCardsAsync(IReadOnlyList<ServerCardViewModel> cards)
    {
        using var gate = new SemaphoreSlim(6, 6);
        var tasks = cards.Select(async card =>
        {
            await gate.WaitAsync();
            try
            {
                var res = await _serverPinger.PingAsync(card.Address, card.Port);
                if (res.IsOnline)
                {
                    var changed = false;
                    if (!string.IsNullOrWhiteSpace(res.FaviconBase64) && card.Model.LastIconBase64 != res.FaviconBase64)
                    {
                        card.Model.LastIconBase64 = res.FaviconBase64;
                        changed = true;
                    }
                    if (!string.IsNullOrWhiteSpace(res.MotdPlain) && card.Model.LastMotd != res.MotdPlain)
                    {
                        card.Model.LastMotd = res.MotdPlain;
                        changed = true;
                    }
                    if (changed)
                        await _serverRepository.UpsertAsync(card.Model);
                }

                var isEn = string.Equals(_localization.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
                await Dispatcher.UIThread.InvokeAsync(() => card.ApplyPingResult(res, isEn));
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
    }

    [RelayCommand]
    public async Task LoadAndPingAsync()
    {
        if (IsRefreshing) return;
        IsRefreshing = true;

        try
        {
            var entries = await _serverRepository.GetAllAsync();
            _allCards = entries
                .Select(e => new ServerCardViewModel(e, ResolveLinkedInstanceName(e.LinkedInstanceId)))
                .ToList();

            ApplyFilter();

            using var gate = new SemaphoreSlim(6, 6);
            var pingTasks = _allCards.Select(async card =>
            {
                await gate.WaitAsync();
                try
                {
                    var res = await _serverPinger.PingAsync(card.Address, card.Port);
                    if (res.IsOnline)
                    {
                        var changed = false;
                        if (!string.IsNullOrWhiteSpace(res.FaviconBase64) && card.Model.LastIconBase64 != res.FaviconBase64)
                        {
                            card.Model.LastIconBase64 = res.FaviconBase64;
                            changed = true;
                        }
                        if (!string.IsNullOrWhiteSpace(res.MotdPlain) && card.Model.LastMotd != res.MotdPlain)
                        {
                            card.Model.LastMotd = res.MotdPlain;
                            changed = true;
                        }
                        if (changed)
                            await _serverRepository.UpsertAsync(card.Model);
                    }

                    var isEn = string.Equals(_localization.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
                await Dispatcher.UIThread.InvokeAsync(() => card.ApplyPingResult(res, isEn));
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(pingTasks);
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    [RelayCommand]
    private void OpenAddServerModal()
    {
        _editingServerId = null;
        EditorModalTitle = _localization.GetString("Loc.Servers.AddModalTitle", "Добавить сервер");
        DraftName = string.Empty;
        DraftAddress = string.Empty;
        DraftError = null;
        RebuildLinkedInstanceOptions();
        DraftLinkedInstance = LinkedInstanceOptions.FirstOrDefault();
        IsEditorModalOpen = true;
    }

    [RelayCommand]
    private void OpenEditServerModal(ServerCardViewModel card)
    {
        _editingServerId = card.Id;
        EditorModalTitle = _localization.GetString("Loc.Servers.EditModalTitle", "Редактировать сервер");
        DraftName = card.Name;
        DraftAddress = card.DisplayAddress;
        DraftError = null;
        RebuildLinkedInstanceOptions();
        DraftLinkedInstance = LinkedInstanceOptions.FirstOrDefault(o =>
            string.Equals(o.InstanceId, card.Model.LinkedInstanceId, StringComparison.OrdinalIgnoreCase))
            ?? LinkedInstanceOptions.FirstOrDefault();
        IsEditorModalOpen = true;
    }

    [RelayCommand]
    private void CloseEditorModal() => IsEditorModalOpen = false;

    [RelayCommand]
    private async Task SaveServerAsync()
    {
        var rawAddr = DraftAddress.Trim();
        if (string.IsNullOrWhiteSpace(rawAddr))
        {
            DraftError = _localization.GetString("Loc.Showcase.AddServerErrAddress", "Укажите IP-адрес или домен сервера.");
            return;
        }

        var host = rawAddr;
        var port = 25565;
        var colon = rawAddr.LastIndexOf(':');
        if (colon > 0 && int.TryParse(rawAddr[(colon + 1)..], out var parsedPort) && parsedPort is > 0 and <= 65535)
        {
            host = rawAddr[..colon].Trim();
            port = parsedPort;
        }

        var name = string.IsNullOrWhiteSpace(DraftName) ? host : DraftName.Trim();
        var existing = _editingServerId is not null
            ? _allCards.FirstOrDefault(c => c.Id == _editingServerId)?.Model
            : null;

        var entry = existing ?? new ServerEntry { SortOrder = _allCards.Count };
        entry.Name = name;
        entry.Address = host;
        entry.Port = port;
        entry.LinkedInstanceId = DraftLinkedInstance?.InstanceId;

        await _serverRepository.UpsertAsync(entry);
        IsEditorModalOpen = false;
        StatusMessage = $"Сервер «{entry.Name}» сохранён.";

        await _onServersChanged();
        await LoadAndPingAsync();
    }

    [RelayCommand]
    private async Task DeleteServerAsync(ServerCardViewModel card)
    {
        await _serverRepository.DeleteAsync(card.Id);
        _allCards.Remove(card);
        ApplyFilter();
        StatusMessage = $"Сервер «{card.Name}» удалён.";
        await _onServersChanged();
    }

    [RelayCommand]
    private async Task CopyServerAddressAsync(ServerCardViewModel card)
    {
        await _dialogService.CopyTextToClipboardAsync(card.DisplayAddress);
        StatusMessage = $"Адрес «{card.DisplayAddress}» скопирован в буфер обмена.";
    }

    public void RefreshLinkedInstanceLabels()
    {
        foreach (var card in _allCards)
            card.LinkedInstanceName = ResolveLinkedInstanceName(card.Model.LinkedInstanceId);
    }

    [RelayCommand]
    private void JoinServer(ServerCardViewModel card)
    {
        _onJoinServerRequested(card);
    }

    public bool MoveServerLive(string draggedId, string targetId)
    {
        if (string.IsNullOrWhiteSpace(draggedId) ||
            string.IsNullOrWhiteSpace(targetId) ||
            string.Equals(draggedId, targetId, StringComparison.Ordinal))
            return false;

        var fromIndex = -1;
        var toIndex = -1;
        for (var i = 0; i < FilteredServers.Count; i++)
        {
            if (FilteredServers[i].Id == draggedId) fromIndex = i;
            if (FilteredServers[i].Id == targetId) toIndex = i;
        }

        if (fromIndex < 0 || toIndex < 0 || fromIndex == toIndex)
            return false;

        var item = FilteredServers[fromIndex];
        FilteredServers.RemoveAt(fromIndex);
        FilteredServers.Insert(toIndex, item);
        return true;
    }

    public async Task CommitServerReorderAsync()
    {
        var visibleSet = new HashSet<string>(FilteredServers.Select(c => c.Id), StringComparer.Ordinal);
        var merged = new List<ServerCardViewModel>(FilteredServers);
        foreach (var hidden in _allCards.OrderBy(c => c.Model.SortOrder))
        {
            if (!visibleSet.Contains(hidden.Id))
                merged.Add(hidden);
        }

        var updates = new List<(string ServerId, int SortOrder)>(merged.Count);
        for (var i = 0; i < merged.Count; i++)
        {
            merged[i].Model.SortOrder = i;
            updates.Add((merged[i].Id, i));
        }

        _allCards = merged;
        await _serverRepository.UpdateSortOrdersAsync(updates);
        await _onServersChanged();
    }

    private void ApplyFilter()
    {
        IEnumerable<ServerCardViewModel> q = _allCards;
        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var term = SearchQuery.Trim();
            q = q.Where(s =>
                s.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                s.DisplayAddress.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                s.Motd.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        FilteredServers.Clear();
        foreach (var item in q)
            FilteredServers.Add(item);
    }

    private void RebuildLinkedInstanceOptions()
    {
        LinkedInstanceOptions.Clear();
        LinkedInstanceOptions.Add(new LinkedInstanceOption(
            null,
            _localization.GetString("Loc.Servers.UseActiveInstance", "Использовать активную сборку")));

        foreach (var inst in _availableInstances)
            LinkedInstanceOptions.Add(new LinkedInstanceOption(inst.Id, $"{inst.Name} ({inst.MinecraftVersion})"));
    }

    private string ResolveLinkedInstanceName(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return _localization.GetString("Loc.Servers.ActiveInstanceBadge", "Активная сборка");

        var found = _availableInstances.FirstOrDefault(i => i.Id == instanceId);
        return found is not null
            ? $"{found.Name} · {found.MinecraftVersion}"
            : _localization.GetString("Loc.Servers.ActiveInstanceBadge", "Активная сборка");
    }
}
