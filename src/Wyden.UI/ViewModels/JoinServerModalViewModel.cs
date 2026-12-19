using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Rendering;

namespace Wyden.UI.ViewModels;

public sealed record JoinServerTarget(
    ServerEntry Model,
    IImage Icon,
    string DisplayAddress,
    string StatusText,
    string PingText,
    bool IsOnline,
    string VersionHint)
{
    public string Name => Model.Name;
    public bool HasVersionHint => !string.IsNullOrWhiteSpace(VersionHint);
}

public sealed partial class JoinServerModalViewModel : ViewModelBase
{
    private readonly IServerRepository _serverRepository;
    private readonly Action<ServerEntry, InstanceCardViewModel> _onConfirmJoin;
    private readonly Action _onCreateNewInstance;
    private readonly Func<Task> _onServerLinkUpdated;

    public JoinServerModalViewModel(
        IServerRepository serverRepository,
        Action<ServerEntry, InstanceCardViewModel> onConfirmJoin,
        Action onCreateNewInstance,
        Func<Task> onServerLinkUpdated)
    {
        _serverRepository = serverRepository;
        _onConfirmJoin = onConfirmJoin;
        _onCreateNewInstance = onCreateNewInstance;
        _onServerLinkUpdated = onServerLinkUpdated;
    }

    public ObservableCollection<JoinInstanceOption> Instances { get; } = [];

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private JoinServerTarget? _server;
    [ObservableProperty] private InstanceCardViewModel? _selectedInstance;

    public bool HasInstances => Instances.Count > 0;
    public bool CanConfirmJoin => Server is not null && SelectedInstance is not null;

    partial void OnServerChanged(JoinServerTarget? value) => OnPropertyChanged(nameof(CanConfirmJoin));
    partial void OnSelectedInstanceChanged(InstanceCardViewModel? value) => OnPropertyChanged(nameof(CanConfirmJoin));

    public void Open(
        JoinServerTarget target,
        IReadOnlyList<InstanceCardViewModel> allInstances,
        InstanceCardViewModel? activeInstance)
    {
        Server = target;

        var initial = allInstances.FirstOrDefault(i => i.Id == target.Model.LinkedInstanceId)
                      ?? activeInstance
                      ?? allInstances.FirstOrDefault();

        Instances.Clear();
        foreach (var inst in allInstances)
            Instances.Add(new JoinInstanceOption(inst, initial is not null && inst.Id == initial.Id));

        SelectedInstance = initial;
        OnPropertyChanged(nameof(HasInstances));
        OnPropertyChanged(nameof(CanConfirmJoin));
        IsOpen = true;
    }

    public void OpenFromQuickServer(
        QuickServerViewModel quickServer,
        IReadOnlyList<InstanceCardViewModel> allInstances,
        InstanceCardViewModel? activeInstance)
    {
        var target = new JoinServerTarget(
            quickServer.Model,
            quickServer.Icon,
            quickServer.DisplayAddress,
            quickServer.StatusText,
            quickServer.PingText,
            quickServer.IsOnline,
            quickServer.VersionHint);
        Open(target, allInstances, activeInstance);
    }

    public void OpenFromServerCard(
        ServerCardViewModel card,
        IReadOnlyList<InstanceCardViewModel> allInstances,
        InstanceCardViewModel? activeInstance)
    {
        IImage icon = card.Favicon ?? IsometricVoxelIconEngine.GetComposedIcon("slate", "grass", 96);
        var target = new JoinServerTarget(
            card.Model,
            icon,
            card.DisplayAddress,
            card.PlayersLabel,
            card.PingLabel,
            card.IsOnline,
            card.VersionLabel);
        Open(target, allInstances, activeInstance);
    }

    [RelayCommand]
    private void SelectInstance(JoinInstanceOption option)
    {
        SelectedInstance = option.Card;
        foreach (var item in Instances)
            item.IsSelected = item.Card.Id == option.Card.Id;
    }

    [RelayCommand]
    private void Close()
    {
        IsOpen = false;
        Server = null;
    }

    [RelayCommand]
    private void CreateInstance()
    {
        IsOpen = false;
        Server = null;
        _onCreateNewInstance();
    }

    [RelayCommand]
    private async Task ConfirmJoinAsync()
    {
        if (Server is null || SelectedInstance is null)
            return;

        var serverModel = Server.Model;
        var chosenInstance = SelectedInstance;

        if (!string.Equals(serverModel.LinkedInstanceId, chosenInstance.Id, StringComparison.Ordinal))
        {
            serverModel.LinkedInstanceId = chosenInstance.Id;
            try
            {
                await _serverRepository.UpsertAsync(serverModel);
                await _onServerLinkUpdated();
            }
            catch
            {
                // Launch even if link persistence fails transiently
            }
        }

        IsOpen = false;
        Server = null;
        _onConfirmJoin(serverModel, chosenInstance);
    }
}
