using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.UI.ViewModels;

public sealed partial class SkinModLaunchModalViewModel : ViewModelBase
{
    private readonly ISkinModService _skinModService;
    private readonly Func<Instance, string?, int?, Task> _proceedLaunchAsync;

    private Instance? _pendingInstance;
    private Account? _pendingAccount;
    private SkinModCheckResult? _pendingCheck;
    private string? _pendingQuickPlayHost;
    private int? _pendingQuickPlayPort;
    private CancellationTokenSource? _installCts;
    private int _sessionGeneration;

    public SkinModLaunchModalViewModel(
        ISkinModService skinModService,
        Func<Instance, string?, int?, Task> proceedLaunchAsync)
    {
        _skinModService = skinModService;
        _proceedLaunchAsync = proceedLaunchAsync;
    }

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private bool _isVanillaWarning;
    [ObservableProperty] private bool _canInstallMod;
    [ObservableProperty] private bool _dontRemindAgain;

    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _instanceMeta = string.Empty;
    [ObservableProperty] private string _description = string.Empty;
    [ObservableProperty] private string? _secondaryHint;
    [ObservableProperty] private string _primaryButtonText = string.Empty;
    [ObservableProperty] private string _secondaryButtonText = string.Empty;
    [ObservableProperty] private string _dontRemindLabel = string.Empty;
    [ObservableProperty] private string? _installStatusText;
    [ObservableProperty] private string? _errorText;

    public bool HasSecondaryHint => !string.IsNullOrWhiteSpace(SecondaryHint);
    public bool HasErrorText => !string.IsNullOrWhiteSpace(ErrorText);

    partial void OnSecondaryHintChanged(string? value) => OnPropertyChanged(nameof(HasSecondaryHint));
    partial void OnErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasErrorText));

    public void Open(
        Instance instance,
        Account account,
        SkinModCheckResult check,
        string? quickPlayHost,
        int? quickPlayPort)
    {
        _sessionGeneration++;
        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = null;

        _pendingInstance = instance;
        _pendingAccount = account;
        _pendingCheck = check;
        _pendingQuickPlayHost = quickPlayHost;
        _pendingQuickPlayPort = quickPlayPort;

        IsInstalling = false;
        DontRemindAgain = false;
        InstallStatusText = null;
        ErrorText = null;

        var loaderLabel = instance.LoaderType == ModLoaderType.Vanilla
            ? "Vanilla"
            : instance.LoaderType.ToString();
        InstanceMeta = $"{instance.Name} · Minecraft {instance.MinecraftVersion} · {loaderLabel}";
        DontRemindLabel = L(
            "Больше не напоминать для этой сборки",
            "Do not remind me again for this instance");

        var isElyBy = check.AccountType == AccountType.ElyBy;

        if (check.Kind == SkinModRequirementKind.VanillaUnsupported)
        {
            IsVanillaWarning = true;
            CanInstallMod = false;

            if (isElyBy)
            {
                Title = L(
                    "Сборка на Vanilla: скин Ely.by может не отображаться",
                    "Vanilla instance: Ely.by skin may not show on servers");
                Description = L(
                    "На чистую Vanilla нельзя установить мод CustomSkinLoader. В одиночной игре и на серверах с поддержкой Ely.by скин работает через authlib-injector, но на обычных серверах без него скин отображаться не будет.",
                    "Vanilla cannot run mods like CustomSkinLoader. In singleplayer and Ely.by-enabled servers your skin works via authlib-injector, but on regular offline-mode servers it will not appear.");
                SecondaryHint = L(
                    "Для стабильной работы скинов везде создайте или переведите сборку на Fabric, Forge или NeoForge.",
                    "For reliable skins everywhere, use a Fabric, Forge, or NeoForge instance.");
            }
            else
            {
                Title = L(
                    "Сборка на Vanilla: скин в игре не отобразится",
                    "Vanilla instance: custom skin will not appear in-game");
                Description = L(
                    "Вы выбрали скин для оффлайн-аккаунта, но на чистую Vanilla нельзя установить мод CustomSkinLoader. В игре будет стандартный скин.",
                    "You picked a skin for an offline account, but Vanilla cannot run CustomSkinLoader. Minecraft will show the default skin instead.");
                SecondaryHint = L(
                    "Чтобы видеть выбранный скин в оффлайне, используйте сборку на Fabric, Forge или NeoForge, либо войдите через Microsoft или Ely.by.",
                    "To see your custom skin offline, use a Fabric, Forge, or NeoForge instance, or sign in with Microsoft or Ely.by.");
            }

            PrimaryButtonText = L("Всё равно играть", "Play anyway");
            SecondaryButtonText = L("Отмена", "Cancel");
        }
        else
        {
            IsVanillaWarning = false;
            CanInstallMod = true;
            var isDisabled = check.Kind == SkinModRequirementKind.DisabledOnModded;

            if (isElyBy)
            {
                Title = isDisabled
                    ? L("CustomSkinLoader отключён в этой сборке", "CustomSkinLoader is disabled in this instance")
                    : L("Установить CustomSkinLoader для Ely.by?", "Install CustomSkinLoader for Ely.by?");
                Description = isDisabled
                    ? L(
                        "В этой сборке найден отключённый CustomSkinLoader. Включить его и настроить загрузку скинов Ely.by перед запуском?",
                        "A disabled CustomSkinLoader mod was found in this instance. Enable it and configure Ely.by skins before launching?")
                    : L(
                        "Для стабильного отображения скинов и плащей Ely.by на обычных серверах нужен мод CustomSkinLoader. Лаунчер автоматически скачает совместимую версию с Modrinth и настроит его под Ely.by.",
                        "For Ely.by skins and capes to show reliably on regular servers, CustomSkinLoader is recommended. Wyden can download the matching version from Modrinth and configure Ely.by automatically.");
                SecondaryHint = null;
                PrimaryButtonText = isDisabled
                    ? L("Включить и играть", "Enable & play")
                    : L("Установить и играть", "Install & play");
                SecondaryButtonText = L("Играть без мода", "Play without mod");
            }
            else
            {
                Title = isDisabled
                    ? L("Включить CustomSkinLoader для оффлайн-скина?", "Enable CustomSkinLoader for offline skin?")
                    : L("Показать выбранный оффлайн-скин в игре?", "Show your offline skin in-game?");
                Description = isDisabled
                    ? L(
                        "В этой сборке отключён CustomSkinLoader. Включить его, чтобы ваш выбранный PNG-скин отображался в игре?",
                        "CustomSkinLoader is currently disabled in this instance. Enable it to apply your selected PNG skin in-game?")
                    : L(
                        "В оффлайн-режиме Minecraft сам не загружает пользовательские скины. Лаунчер может автоматически скачать CustomSkinLoader под вашу версию и загрузчик и применить выбранный скин локально.",
                        "Offline Minecraft does not load custom skins natively. Wyden can download CustomSkinLoader for your version and loader and apply your selected PNG skin locally.");
                SecondaryHint = L(
                    "Оффлайн-скин виден только вам (локально). Чтобы его видели другие игроки на сервере, войдите через Microsoft или Ely.by.",
                    "Offline skins are visible locally to you only. To let other players see your skin on servers, sign in with Microsoft or Ely.by.");
                PrimaryButtonText = isDisabled
                    ? L("Включить и играть", "Enable & play")
                    : L("Установить и играть", "Install & play");
                SecondaryButtonText = L("Играть без скина", "Play without skin");
            }
        }

        IsOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmPrimaryAsync()
    {
        if (IsInstalling || _pendingInstance is null || _pendingAccount is null || _pendingCheck is null)
            return;

        var generation = _sessionGeneration;
        var inst = _pendingInstance;
        var acc = _pendingAccount;
        var check = _pendingCheck;
        var host = _pendingQuickPlayHost;
        var port = _pendingQuickPlayPort;
        var isVanilla = IsVanillaWarning;

        if (DontRemindAgain && !string.IsNullOrWhiteSpace(check.SuppressionKey))
        {
            await _skinModService.DismissPromptAsync(check.SuppressionKey);
            if (_sessionGeneration != generation || !IsOpen)
                return;
        }

        if (isVanilla)
        {
            CloseInternal();
            await _proceedLaunchAsync(inst, host, port);
            return;
        }

        IsInstalling = true;
        ErrorText = null;
        InstallStatusText = L("Подготовка CustomSkinLoader...", "Preparing CustomSkinLoader...");
        _installCts?.Dispose();
        var cts = new CancellationTokenSource();
        _installCts = cts;

        try
        {
            var progress = new Progress<string>(msg =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (_sessionGeneration == generation)
                        InstallStatusText = msg;
                }));

            var result = await _skinModService.InstallOrEnableCustomSkinLoaderAsync(
                inst,
                acc,
                check.DisabledModEntry,
                progress,
                cts.Token);

            if (cts.IsCancellationRequested || _sessionGeneration != generation || !IsOpen)
                return;

            if (!result.Succeeded)
            {
                IsInstalling = false;
                InstallStatusText = null;
                ErrorText = result.ErrorMessage ?? L(
                    "Не удалось скачать CustomSkinLoader. Вы можете запустить игру без мода.",
                    "Could not install CustomSkinLoader. You can still launch without the mod.");
                return;
            }

            CloseInternal();
            await _proceedLaunchAsync(inst, host, port);
        }
        catch (OperationCanceledException)
        {
            if (_sessionGeneration == generation)
            {
                IsInstalling = false;
                InstallStatusText = null;
            }
        }
        catch (Exception ex)
        {
            if (_sessionGeneration == generation)
            {
                IsInstalling = false;
                InstallStatusText = null;
                ErrorText = L(
                    $"Ошибка установки CustomSkinLoader: {ex.Message}",
                    $"Failed to install CustomSkinLoader: {ex.Message}");
            }
        }
    }

    [RelayCommand]
    private async Task ConfirmSecondaryAsync()
    {
        if (IsInstalling)
            return;

        if (IsVanillaWarning)
        {
            Close();
            return;
        }

        if (_pendingInstance is null || _pendingCheck is null)
        {
            Close();
            return;
        }

        var generation = _sessionGeneration;
        var inst = _pendingInstance;
        var check = _pendingCheck;
        var host = _pendingQuickPlayHost;
        var port = _pendingQuickPlayPort;

        if (DontRemindAgain && !string.IsNullOrWhiteSpace(check.SuppressionKey))
        {
            await _skinModService.DismissPromptAsync(check.SuppressionKey);
            if (_sessionGeneration != generation || !IsOpen)
                return;
        }

        CloseInternal();
        await _proceedLaunchAsync(inst, host, port);
    }

    [RelayCommand]
    private void Close()
    {
        _installCts?.Cancel();
        CloseInternal();
    }

    private void CloseInternal()
    {
        _sessionGeneration++;
        IsOpen = false;
        IsInstalling = false;
        InstallStatusText = null;
        ErrorText = null;
        _pendingInstance = null;
        _pendingAccount = null;
        _pendingCheck = null;
        _pendingQuickPlayHost = null;
        _pendingQuickPlayPort = null;
    }
}
