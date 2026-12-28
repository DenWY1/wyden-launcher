using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Rendering;
using Wyden.UI.Services;

namespace Wyden.UI.ViewModels;

public sealed partial class SkinEntryViewModel : ViewModelBase
{
    public SkinEntryViewModel(
        string id,
        string name,
        SkinModelVariant variant,
        PixelTexture texture,
        bool isBuiltIn,
        string? filePath = null,
        Bitmap? cachedFullBodyPreview = null)
    {
        Id = id;
        _name = name;
        _variant = variant;
        _texture = texture;
        IsBuiltIn = isBuiltIn;
        _filePath = filePath;

        _headPreview = texture.CreateHeadPreview(64);
        _fullBodyPreview = cachedFullBodyPreview
            ?? MinecraftCharacterRenderer.RenderFullBodyThumbnail(texture, null, variant == SkinModelVariant.Slim);
    }

    public string Id { get; }
    public bool IsBuiltIn { get; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private SkinModelVariant _variant;
    [ObservableProperty] private PixelTexture _texture;
    [ObservableProperty] private string? _filePath;
    [ObservableProperty] private WriteableBitmap _headPreview;
    [ObservableProperty] private Bitmap _fullBodyPreview;
    [ObservableProperty] private bool _isSelected;

    public string VariantLabel => Variant == SkinModelVariant.Slim
        ? L("Тонкие (Slim)", "Slim")
        : L("Широкие (Classic)", "Classic");

    public void RefreshLocalizedText() => OnPropertyChanged(nameof(VariantLabel));

    public void UpdateTextureAndVariant(PixelTexture newTexture, SkinModelVariant newVariant, string? newFilePath, string newName)
    {
        var oldHead = HeadPreview;
        var oldBody = FullBodyPreview;

        Texture = newTexture;
        Variant = newVariant;
        FilePath = newFilePath;
        Name = newName;
        HeadPreview = newTexture.CreateHeadPreview(64);
        FullBodyPreview = MinecraftCharacterRenderer.RenderFullBodyThumbnail(newTexture, null, newVariant == SkinModelVariant.Slim);
        OnPropertyChanged(nameof(VariantLabel));

        try { oldHead?.Dispose(); } catch { /* ignore */ }
        try { oldBody?.Dispose(); } catch { /* ignore */ }
    }

    public void DisposePreviews()
    {
        try { HeadPreview?.Dispose(); } catch { /* ignore */ }
        try { FullBodyPreview?.Dispose(); } catch { /* ignore */ }
    }
}

public sealed partial class CapeEntryViewModel : ViewModelBase
{
    public CapeEntryViewModel(string id, string name, PixelTexture? texture, string? cachedFilePath = null)
    {
        Id = id;
        _name = name;
        Texture = texture;
        CachedFilePath = cachedFilePath;
        Preview = texture?.CreateCapePreview(80, 128);
    }

    public string Id { get; }
    [ObservableProperty] private string _name;
    public PixelTexture? Texture { get; }
    public string? CachedFilePath { get; }
    public WriteableBitmap? Preview { get; }
    public bool HasTexture => Texture is not null;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isDraftSelected;

    public void DisposePreview()
    {
        try { Preview?.Dispose(); } catch { /* ignore */ }
    }
}

public sealed partial class SkinsViewModel : ViewModelBase
{
    private const string BuiltInSteveId = "builtin:steve";
    private const string BuiltInAlexId = "builtin:alex";

    private const string CapeNoneId = "";

    private readonly ISkinRepository _skinRepository;
    private readonly IAccountRepository _accountRepository;
    private readonly IPathService _pathService;
    private readonly IPlatformDialogService _dialogService;
    private readonly IMinecraftProfileService _profileService;
    private readonly Action<PixelTexture, PixelTexture?, SkinModelVariant, WriteableBitmap> _onAppearanceChanged;
    private readonly Action? _onOpenAccounts;

    private Account? _activeAccount;
    private SkinEntryViewModel? _editingSkinEntry;
    private string? _draftPendingPngSourcePath;
    private bool _isWardrobeLoaded;
    private string? _lastEquippedCapeId;
    private string? _syncedOnlineAccountKey;
    private Task? _inFlightSyncTask;
    private string? _inFlightSyncAccountId;

    public SkinsViewModel(
        ISkinRepository skinRepository,
        IAccountRepository accountRepository,
        IPathService pathService,
        IPlatformDialogService dialogService,
        IMinecraftProfileService profileService,
        Action<PixelTexture, PixelTexture?, SkinModelVariant, WriteableBitmap> onAppearanceChanged,
        Action? onOpenAccounts = null)
    {
        _skinRepository = skinRepository;
        _accountRepository = accountRepository;
        _pathService = pathService;
        _dialogService = dialogService;
        _profileService = profileService;
        _onAppearanceChanged = onAppearanceChanged;
        _onOpenAccounts = onOpenAccounts;

        if (Localization.LocalizationService.Current is { } loc)
            loc.LanguageChanged += (_, _) => RefreshLocalizedLabels();
    }

    private void RefreshLocalizedLabels()
    {
        foreach (var s in SavedSkins) s.RefreshLocalizedText();
        foreach (var s in DefaultSkins) s.RefreshLocalizedText();
        foreach (var c in Capes)
        {
            if (c.Id == CapeNoneId)
                c.Name = L("Без плаща", "No cape");
        }

        OnPropertyChanged(nameof(AccountBehaviorHint));
    }

    public ObservableCollection<SkinEntryViewModel> SavedSkins { get; } = [];
    public ObservableCollection<SkinEntryViewModel> DefaultSkins { get; } = [];
    public ObservableCollection<CapeEntryViewModel> Capes { get; } = [];

    // Main stage state
    [ObservableProperty] private PixelTexture? _activeSkinTexture;
    [ObservableProperty] private PixelTexture? _activeCapeTexture;
    [ObservableProperty] private bool _isSlimModel;
    [ObservableProperty] private bool _stageIsWalking;
    [ObservableProperty] private bool _stageAutoRotate;
    [ObservableProperty] private string _username = "Player";
    [ObservableProperty] private bool _isOfflineAccount = true;
    [ObservableProperty] private bool _isMicrosoftAccount;
    [ObservableProperty] private bool _isElyByAccount;
    [ObservableProperty] private bool _isOnlineAccount;
    [ObservableProperty] private bool _isSyncingProfile;
    [ObservableProperty] private string? _statusMessage;

    partial void OnStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("skins-status", () => StatusMessage = null, 4000);
        else
            CancelAutoClear("skins-status");
    }

    public bool IsClassicModel => !IsSlimModel;
    public bool HasRealCapes => IsOnlineAccount && Capes.Count > 1;

    public string AccountBehaviorHint => _activeAccount?.AccountType switch
    {
        AccountType.Microsoft => L(
            "Аккаунт Microsoft: выбранные скин и плащ синхронизируются напрямую с игрой.",
            "Microsoft account: skins and capes sync directly to your game profile."),
        AccountType.ElyBy => L(
            "Профиль Ely.by: скин и плащ загружаются с ely.by/skins (authlib-injector + CustomSkinLoader на сборках с модами).",
            "Ely.by profile: skins and capes come from ely.by/skins (authlib-injector + CustomSkinLoader on modded instances)."),
        AccountType.CustomYggdrasil => L(
            "Сторонний Yggdrasil: скин и плащ загружаются с вашего сервера авторизации.",
            "Custom Yggdrasil: skins and capes are loaded from your auth server."),
        _ => L(
            "Оффлайн-профиль: выбранный PNG-скин можно применить локально через CustomSkinLoader на сборках с модами (виден только вам).",
            "Offline profile: selected PNG skins can be applied locally via CustomSkinLoader on modded instances (visible only to you).")
    };

    [RelayCommand]
    private void OpenAccounts()
    {
        _onOpenAccounts?.Invoke();
    }

    partial void OnIsSlimModelChanged(bool value) => OnPropertyChanged(nameof(IsClassicModel));

    // Skin editor modal draft state
    [ObservableProperty] private bool _enableAnimations = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveEditorModal))] private bool _isEditorOpen;
    public SkinsViewModel? ActiveEditorModal => IsEditorOpen ? this : null;
    [ObservableProperty] private bool _isEditingBuiltIn;
    [ObservableProperty] private string _draftSkinName = string.Empty;
    [ObservableProperty] private PixelTexture? _draftSkinTexture;
    [ObservableProperty] private PixelTexture? _draftCapeTexture;
    [ObservableProperty] private string _draftCapeId = CapeNoneId;
    [ObservableProperty] private bool _draftIsSlim;
    [ObservableProperty] private bool _draftIsWalking;

    public bool DraftIsClassic => !DraftIsSlim;
    public bool DraftIsIdle => !DraftIsWalking;

    partial void OnDraftIsSlimChanged(bool value) => OnPropertyChanged(nameof(DraftIsClassic));
    partial void OnDraftIsWalkingChanged(bool value) => OnPropertyChanged(nameof(DraftIsIdle));

    public async Task LoadActiveAppearanceFastAsync(Account? activeAccount)
    {
        _activeAccount = activeAccount;
        UpdateAccountModeFlags(activeAccount);

        var savedFromDb = await _skinRepository.GetAllAsync();
        PixelTexture skinTex;
        SkinModelVariant defaultVariant = SkinModelVariant.Classic;

        var cachedOnlinePath = activeAccount is not null && activeAccount.AccountType != AccountType.Offline
            ? Path.Combine(_pathService.CacheDirectory, "account-skins", $"{activeAccount.Id}.png")
            : null;

        if (!string.IsNullOrWhiteSpace(cachedOnlinePath) &&
            File.Exists(cachedOnlinePath) &&
            PixelTexture.TryLoadSkinFromFile(cachedOnlinePath) is { } cachedOnlineTex)
        {
            skinTex = cachedOnlineTex;
            defaultVariant = activeAccount?.SkinVariant ?? SkinModelVariant.Classic;
        }
        else if (activeAccount?.ActiveSkinId == BuiltInAlexId)
        {
            skinTex = BuiltInMinecraftTextures.CreateAlexSkin();
            defaultVariant = SkinModelVariant.Slim;
        }
        else if (activeAccount?.ActiveSkinId == BuiltInSteveId)
        {
            skinTex = BuiltInMinecraftTextures.CreateSteveSkin();
        }
        else
        {
            var matched = savedFromDb.FirstOrDefault(s => s.Id == activeAccount?.ActiveSkinId)
                          ?? savedFromDb.FirstOrDefault();
            if (matched is not null && PixelTexture.TryLoadSkinFromFile(matched.FilePath) is { } loaded)
            {
                skinTex = loaded;
                defaultVariant = matched.Variant;
            }
            else
            {
                skinTex = BuiltInMinecraftTextures.CreateSteveSkin();
            }
        }

        PixelTexture? capeTex = activeAccount is not null && activeAccount.AccountType != AccountType.Offline
            ? TryLoadCachedActiveCape(activeAccount)
            : null;
        if (activeAccount is not null && activeAccount.AccountType != AccountType.Offline && !string.IsNullOrWhiteSpace(activeAccount.ActiveCapeId))
            _lastEquippedCapeId = activeAccount.ActiveCapeId;
        var variant = activeAccount?.SkinVariant ?? defaultVariant;

        ActiveSkinTexture = skinTex;
        ActiveCapeTexture = capeTex;
        IsSlimModel = variant == SkinModelVariant.Slim;

        _onAppearanceChanged(skinTex, capeTex, variant, skinTex.CreateHeadPreview(64));

        if (_isWardrobeLoaded)
            await LoadAsync(activeAccount);
        else if (activeAccount is not null && activeAccount.AccountType != AccountType.Offline)
            _ = SyncOnlineProfileInternalAsync(activeAccount, silent: true);
    }

    private void UpdateAccountModeFlags(Account? activeAccount)
    {
        Username = activeAccount?.Username ?? "Player";
        IsOfflineAccount = activeAccount is null || activeAccount.AccountType == AccountType.Offline;
        IsMicrosoftAccount = activeAccount?.AccountType == AccountType.Microsoft;
        IsElyByAccount = activeAccount?.AccountType == AccountType.ElyBy;
        IsOnlineAccount = activeAccount is not null && activeAccount.AccountType != AccountType.Offline;
        OnPropertyChanged(nameof(HasRealCapes));
        OnPropertyChanged(nameof(AccountBehaviorHint));
    }

    public async Task EnsureWardrobeLoadedAsync()
    {
        if (_isWardrobeLoaded)
            return;

        await LoadAsync(_activeAccount);
    }

    public void TrimWardrobeMemory()
    {
        if (!_isWardrobeLoaded || IsEditorOpen)
            return;

        var oldDefaults = DefaultSkins.ToList();
        var oldSaved = SavedSkins.ToList();
        DefaultSkins.Clear();
        SavedSkins.Clear();
        _isWardrobeLoaded = false;

        foreach (var d in oldDefaults) d.DisposePreviews();
        foreach (var s in oldSaved) s.DisposePreviews();
    }

    public async Task LoadAsync(Account? activeAccount)
    {
        _activeAccount = activeAccount;
        UpdateAccountModeFlags(activeAccount);

        if (activeAccount is null || activeAccount.AccountType == AccountType.Offline)
        {
            InitializeOnlinePlaceholderCapes();
        }
        else if (Capes.Count <= 1 || Capes.Any(c => c.Id.StartsWith("builtin:", StringComparison.Ordinal)))
        {
            if (!TryRestoreCachedAccountCapes(activeAccount))
                InitializeOnlinePlaceholderCapes();
        }

        var savedFromDb = await _skinRepository.GetAllAsync();
        var thumbCacheDir = Path.Combine(_pathService.CacheDirectory, "skin-thumbs");

        var (defaultEntries, savedEntries) = await Task.Run(() =>
        {
            Directory.CreateDirectory(thumbCacheDir);

            var steveTex = BuiltInMinecraftTextures.CreateSteveSkin();
            var alexTex = BuiltInMinecraftTextures.CreateAlexSkin();
            var defaults = new List<SkinEntryViewModel>
            {
                new(BuiltInSteveId, "Steve", SkinModelVariant.Classic, steveTex, true, cachedFullBodyPreview: LoadOrRenderSkinThumb(thumbCacheDir, "builtin-steve", SkinModelVariant.Classic, steveTex)),
                new(BuiltInAlexId, "Alex", SkinModelVariant.Slim, alexTex, true, cachedFullBodyPreview: LoadOrRenderSkinThumb(thumbCacheDir, "builtin-alex", SkinModelVariant.Slim, alexTex))
            };

            var saved = new List<SkinEntryViewModel>();
            foreach (var item in savedFromDb)
            {
                var tex = PixelTexture.TryLoadSkinFromFile(item.FilePath);
                if (tex is null)
                    continue;

                var thumbKey = ComputeFileThumbKey(item.FilePath);
                var thumb = LoadOrRenderSkinThumb(thumbCacheDir, thumbKey, item.Variant, tex);
                saved.Add(new SkinEntryViewModel(item.Id, item.Name, item.Variant, tex, false, item.FilePath, thumb));
            }

            return (defaults, saved);
        });

        var oldDefaults = DefaultSkins.ToList();
        var oldSaved = SavedSkins.ToList();

        DefaultSkins.Clear();
        foreach (var d in defaultEntries) DefaultSkins.Add(d);

        SavedSkins.Clear();
        foreach (var s in savedEntries) SavedSkins.Add(s);

        foreach (var d in oldDefaults) d.DisposePreviews();
        foreach (var s in oldSaved) s.DisposePreviews();

        _isWardrobeLoaded = true;

        var all = SavedSkins.Concat(DefaultSkins).ToList();
        var selectedSkin = all.FirstOrDefault(s => s.Id == activeAccount?.ActiveSkinId)
                           ?? SavedSkins.FirstOrDefault()
                           ?? DefaultSkins.First();

        var selectedCapeId = activeAccount?.ActiveCapeId ?? CapeNoneId;
        var selectedCape = Capes.FirstOrDefault(c => c.Id == selectedCapeId)
                           ?? Capes.First();

        // Preserve real cached online skin on Microsoft / Ely.by / Yggdrasil instead of overwriting with Steve
        var cachedOnlinePath = activeAccount is not null && activeAccount.AccountType != AccountType.Offline
            ? Path.Combine(_pathService.CacheDirectory, "account-skins", $"{activeAccount.Id}.png")
            : null;
        var cachedOnlineTex = !string.IsNullOrWhiteSpace(cachedOnlinePath) && File.Exists(cachedOnlinePath)
            ? PixelTexture.TryLoadSkinFromFile(cachedOnlinePath)
            : null;

        if (cachedOnlineTex is not null)
        {
            foreach (var item in SavedSkins) item.IsSelected = false;
            foreach (var item in DefaultSkins) item.IsSelected = false;
            foreach (var item in Capes) item.IsSelected = item.Id == selectedCape.Id;

            var variant = activeAccount?.SkinVariant ?? SkinModelVariant.Classic;
            ActiveSkinTexture = cachedOnlineTex;
            if (ActiveCapeTexture is null)
                ActiveCapeTexture = selectedCape.Texture;
            IsSlimModel = variant == SkinModelVariant.Slim;
            _onAppearanceChanged(cachedOnlineTex, ActiveCapeTexture, variant, cachedOnlineTex.CreateHeadPreview(64));
        }
        else if (activeAccount is not null && activeAccount.AccountType != AccountType.Offline && ActiveSkinTexture is not null)
        {
            foreach (var item in Capes) item.IsSelected = item.Id == selectedCape.Id;
        }
        else
        {
            ApplySelection(selectedSkin, selectedCape, activeAccount?.SkinVariant ?? selectedSkin.Variant);
        }

        if (activeAccount is not null && activeAccount.AccountType != AccountType.Offline)
        {
            var key = $"{activeAccount.Id}:{activeAccount.AccountType}";
            if (!string.Equals(_syncedOnlineAccountKey, key, StringComparison.Ordinal))
                _ = SyncOnlineProfileInternalAsync(activeAccount, silent: true);
        }
    }

    [RelayCommand]
    private async Task SyncOnlineProfileAsync()
    {
        if (_activeAccount is null || _activeAccount.AccountType == AccountType.Offline)
            return;

        await SyncOnlineProfileInternalAsync(_activeAccount, silent: false);
    }

    [RelayCommand]
    private void OpenElyBySkins()
    {
        _dialogService.OpenUrlInBrowser("https://ely.by/skins");
    }

    private Task SyncOnlineProfileInternalAsync(Account account, bool silent)
    {
        if (_inFlightSyncTask is { IsCompleted: false } existing &&
            string.Equals(_inFlightSyncAccountId, account.Id, StringComparison.Ordinal))
        {
            return existing;
        }

        _inFlightSyncAccountId = account.Id;
        var task = RunOnlineProfileSyncCoreAsync(account, silent);
        _inFlightSyncTask = task;
        return task;
    }

    private void ClearCapesAndDispose()
    {
        var prev = Capes.ToList();
        Capes.Clear();
        foreach (var c in prev)
            c.DisposePreview();
    }

    private async Task RunOnlineProfileSyncCoreAsync(Account account, bool silent)
    {
        IsSyncingProfile = true;

        try
        {
            var profile = await _profileService.FetchProfileAsync(account);
            if (profile is null || _activeAccount?.Id != account.Id)
                return;

            _syncedOnlineAccountKey = $"{account.Id}:{account.AccountType}";

            // Update Capes list with real owned capes (Microsoft) or active remote cape (Ely.by / Yggdrasil)
            if (account.AccountType == AccountType.Microsoft)
            {
                var msCapes = new List<CapeEntryViewModel>
                {
                    new(CapeNoneId, L("Без плаща", "No cape"), null)
                };

                foreach (var c in profile.Capes)
                {
                    var capeTex = !string.IsNullOrWhiteSpace(c.LocalCachedPath)
                        ? PixelTexture.TryLoadCapeFromFile(c.LocalCachedPath)
                        : null;
                    msCapes.Add(new CapeEntryViewModel(c.Id, c.Alias, capeTex, c.LocalCachedPath) { IsSelected = c.IsActive });
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ClearCapesAndDispose();
                    foreach (var item in msCapes) Capes.Add(item);
                    var activeCapeEntry = Capes.FirstOrDefault(c => c.IsSelected) ?? Capes.First();
                    activeCapeEntry.IsSelected = true;
                    ActiveCapeTexture = activeCapeEntry.Texture;
                    OnPropertyChanged(nameof(HasRealCapes));
                });
            }
            else if (account.AccountType is AccountType.ElyBy or AccountType.CustomYggdrasil)
            {
                var remoteCapes = new List<CapeEntryViewModel>
                {
                    new(CapeNoneId, L("Без плаща", "No cape"), null)
                };

                foreach (var c in profile.Capes)
                {
                    var capeTex = !string.IsNullOrWhiteSpace(c.LocalCachedPath)
                        ? PixelTexture.TryLoadCapeFromFile(c.LocalCachedPath)
                        : null;
                    remoteCapes.Add(new CapeEntryViewModel(c.Id, c.Alias, capeTex, c.LocalCachedPath) { IsSelected = c.IsActive });
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ClearCapesAndDispose();
                    foreach (var item in remoteCapes) Capes.Add(item);
                    var activeCapeEntry = Capes.FirstOrDefault(c => c.IsSelected) ?? Capes.First();
                    activeCapeEntry.IsSelected = true;
                    ActiveCapeTexture = activeCapeEntry.Texture;
                    OnPropertyChanged(nameof(HasRealCapes));
                });
            }

            // Persist per-account capes metadata + active cape PNG for instant startup on next launch
            PersistAccountCapesCache(account, profile.Capes);

            // Apply active online skin & cape to 3D showcase + persist deterministic per-account skin cache for Accounts modal
            var activeOnlineSkin = profile.Skins.FirstOrDefault(s => s.IsActive) ?? profile.Skins.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(activeOnlineSkin?.LocalCachedPath) && File.Exists(activeOnlineSkin.LocalCachedPath))
            {
                try
                {
                    var accSkinsDir = Path.Combine(_pathService.CacheDirectory, "account-skins");
                    Directory.CreateDirectory(accSkinsDir);
                    File.Copy(activeOnlineSkin.LocalCachedPath, Path.Combine(accSkinsDir, $"{account.Id}.png"), overwrite: true);
                }
                catch
                {
                    // Non-fatal cache write error
                }
            }

            PixelTexture? onlineSkinTex = !string.IsNullOrWhiteSpace(activeOnlineSkin?.LocalCachedPath)
                ? PixelTexture.TryLoadSkinFromFile(activeOnlineSkin.LocalCachedPath)
                : null;

            var activeOnlineCape = profile.Capes.FirstOrDefault(c => c.IsActive);
            PixelTexture? onlineCapeTex = !string.IsNullOrWhiteSpace(activeOnlineCape?.LocalCachedPath)
                ? PixelTexture.TryLoadCapeFromFile(activeOnlineCape.LocalCachedPath)
                : null;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var effectiveSkin = onlineSkinTex ?? ActiveSkinTexture ?? BuiltInMinecraftTextures.CreateSteveSkin();
                var effectiveVariant = activeOnlineSkin?.Variant ?? (IsSlimModel ? SkinModelVariant.Slim : SkinModelVariant.Classic);
                var effectiveCape = account.AccountType == AccountType.Microsoft
                    ? ActiveCapeTexture
                    : (onlineCapeTex ?? ActiveCapeTexture);

                if (activeOnlineCape is not null && !string.IsNullOrWhiteSpace(activeOnlineCape.Id))
                    _lastEquippedCapeId = activeOnlineCape.Id;

                ActiveSkinTexture = effectiveSkin;
                ActiveCapeTexture = effectiveCape;
                IsSlimModel = effectiveVariant == SkinModelVariant.Slim;
                _onAppearanceChanged(effectiveSkin, effectiveCape, effectiveVariant, effectiveSkin.CreateHeadPreview(64));

                if (!silent)
                {
                    StatusMessage = account.AccountType == AccountType.Microsoft
                        ? L($"Профиль Microsoft обновлён (плащей: {profile.Capes.Count}).", $"Microsoft profile synced (capes: {profile.Capes.Count}).")
                        : L($"Скин профиля {account.Username} обновлён с сервера.", $"Profile skin for {account.Username} synced.");
                }
            });

            // Persist synced variant & active cape on the account so next startup uses exact Slim/Classic model immediately
            var syncedVariant = activeOnlineSkin?.Variant ?? account.SkinVariant;
            var syncedCapeId = activeOnlineCape?.Id;
            if (account.SkinVariant != syncedVariant || !string.Equals(account.ActiveCapeId, syncedCapeId, StringComparison.Ordinal))
            {
                account.SkinVariant = syncedVariant;
                account.ActiveCapeId = syncedCapeId;
                await _accountRepository.UpsertAsync(account);
            }
        }
        catch (Exception ex)
        {
            if (!silent)
                StatusMessage = L($"Ошибка синхронизации профиля: {ex.Message}", $"Profile sync failed: {ex.Message}");
        }
        finally
        {
            IsSyncingProfile = false;
        }
    }

    [RelayCommand]
    private async Task SelectSkinAsync(SkinEntryViewModel entry)
    {
        var activeCape = Capes.FirstOrDefault(c => c.IsSelected) ?? Capes.First();
        ApplySelection(entry, activeCape, entry.Variant);
        StatusMessage = null;
        await SaveActiveAccountAppearanceAsync(entry.Id, activeCape.Id, entry.Variant);
        await UploadSkinToMicrosoftIfActiveAsync(entry, entry.Variant);
    }

    [RelayCommand]
    private async Task ImportSkinPngAsync()
    {
        var sourcePath = await _dialogService.PickPngFileAsync(L("Выберите PNG-файл скина Minecraft (64×64 или 64×32)", "Select Minecraft skin PNG (64×64 or 64×32)"));
        if (string.IsNullOrWhiteSpace(sourcePath))
            return;

        await ImportSkinFromPathAsync(sourcePath);
    }

    public async Task ImportSkinFromPathAsync(string sourcePath)
    {
        await EnsureWardrobeLoadedAsync();
        var parsed = PixelTexture.TryLoadSkinFromFile(sourcePath);
        if (parsed is null || parsed.Width < 64 || parsed.Height < 32)
        {
            StatusMessage = L("Не удалось прочитать PNG-скин (требуется формат 64×64 или 64×32).", "Invalid skin PNG (expected 64×64 or 64×32).");
            return;
        }

        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(_pathService.SkinsDirectory);
        var destPath = Path.Combine(_pathService.SkinsDirectory, $"{id}.png");
        File.Copy(sourcePath, destPath, overwrite: true);

        var name = Path.GetFileNameWithoutExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(name))
            name = L("Мой скин", "My Skin");

        var variant = IsSlimModel ? SkinModelVariant.Slim : SkinModelVariant.Classic;
        var model = new SkinItem
        {
            Id = id,
            Name = name,
            FilePath = destPath,
            Variant = variant,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await _skinRepository.UpsertAsync(model);

        var vm = new SkinEntryViewModel(model.Id, model.Name, model.Variant, parsed, isBuiltIn: false, destPath);
        SavedSkins.Insert(0, vm);

        var activeCape = Capes.FirstOrDefault(c => c.IsSelected) ?? Capes.First();
        ApplySelection(vm, activeCape, variant);
        await SaveActiveAccountAppearanceAsync(vm.Id, activeCape.Id, variant);
        StatusMessage = L($"Скин «{name}» добавлен и применён.", $"Skin \"{name}\" added and applied.");
        await UploadSkinToMicrosoftIfActiveAsync(vm, variant);
    }

    [RelayCommand]
    private async Task DeleteSkinAsync(SkinEntryViewModel entry)
    {
        if (entry.IsBuiltIn)
            return;

        await _skinRepository.DeleteAsync(entry.Id);
        if (!string.IsNullOrWhiteSpace(entry.FilePath) && File.Exists(entry.FilePath))
        {
            try { File.Delete(entry.FilePath); } catch { /* ignore */ }
        }

        var wasSelected = entry.IsSelected;
        SavedSkins.Remove(entry);
        entry.DisposePreviews();

        if (wasSelected)
        {
            var next = SavedSkins.FirstOrDefault() ?? DefaultSkins.FirstOrDefault();
            if (next is not null)
                await SelectSkinAsync(next);
        }
    }

    // Skin customization modal

    [RelayCommand]
    private void ToggleStageWalk() => StageIsWalking = !StageIsWalking;

    [RelayCommand]
    private void ToggleStageAutoRotate() => StageAutoRotate = !StageAutoRotate;

    [RelayCommand]
    private async Task SetActiveClassicAsync()
    {
        await ApplyActiveVariantAsync(SkinModelVariant.Classic);
    }

    [RelayCommand]
    private async Task SetActiveSlimAsync()
    {
        await ApplyActiveVariantAsync(SkinModelVariant.Slim);
    }

    private async Task ApplyActiveVariantAsync(SkinModelVariant variant)
    {
        var selectedLocalSkin = SavedSkins.Concat(DefaultSkins).FirstOrDefault(s => s.IsSelected);
        var activeCape = Capes.FirstOrDefault(c => c.IsSelected) ?? Capes.FirstOrDefault();

        if (selectedLocalSkin is not null)
        {
            if (!selectedLocalSkin.IsBuiltIn && selectedLocalSkin.FilePath is not null)
            {
                selectedLocalSkin.UpdateTextureAndVariant(selectedLocalSkin.Texture, variant, selectedLocalSkin.FilePath, selectedLocalSkin.Name);
                await _skinRepository.UpsertAsync(new SkinItem
                {
                    Id = selectedLocalSkin.Id,
                    Name = selectedLocalSkin.Name,
                    FilePath = selectedLocalSkin.FilePath,
                    Variant = variant,
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }

            if (activeCape is not null)
            {
                ApplySelection(selectedLocalSkin, activeCape, variant);
                await SaveActiveAccountAppearanceAsync(selectedLocalSkin.Id, activeCape.Id, variant);
            }
            await UploadSkinToMicrosoftIfActiveAsync(selectedLocalSkin, variant);
            return;
        }

        // Preserve currently active online synced skin instead of falling back to Steve
        var preservedSkin = ActiveSkinTexture ?? DefaultSkins.FirstOrDefault()?.Texture ?? BuiltInMinecraftTextures.CreateSteveSkin();
        var preservedCape = activeCape?.Texture ?? ActiveCapeTexture;
        IsSlimModel = variant == SkinModelVariant.Slim;
        _onAppearanceChanged(preservedSkin, preservedCape, variant, preservedSkin.CreateHeadPreview(64));

        if (_activeAccount is not null)
        {
            _activeAccount.SkinVariant = variant;
            await _accountRepository.UpsertAsync(_activeAccount);

            if (_activeAccount.AccountType == AccountType.Microsoft)
            {
                var cachedPath = Path.Combine(_pathService.CacheDirectory, "account-skins", $"{_activeAccount.Id}.png");
                await UploadSkinTextureToMicrosoftAsync(
                    _activeAccount.Username,
                    preservedSkin,
                    File.Exists(cachedPath) ? cachedPath : null,
                    variant);
            }
        }
    }

    [RelayCommand]
    private async Task SelectCapeDirectlyAsync(CapeEntryViewModel cape)
    {
        var selectedLocalSkin = SavedSkins.Concat(DefaultSkins).FirstOrDefault(s => s.IsSelected);
        var variant = IsSlimModel ? SkinModelVariant.Slim : SkinModelVariant.Classic;

        if (selectedLocalSkin is not null)
        {
            ApplySelection(selectedLocalSkin, cape, variant);
            await SaveActiveAccountAppearanceAsync(selectedLocalSkin.Id, cape.Id, variant);
            await SyncCapeToMicrosoftIfActiveAsync(cape);
            return;
        }

        // Keep the active online skin when toggling capes.
        foreach (var item in Capes)
            item.IsSelected = item.Id == cape.Id;

        if (!string.IsNullOrEmpty(cape.Id))
            _lastEquippedCapeId = cape.Id;

        var preservedSkin = ActiveSkinTexture ?? DefaultSkins.FirstOrDefault()?.Texture ?? BuiltInMinecraftTextures.CreateSteveSkin();
        ActiveSkinTexture = preservedSkin;
        ActiveCapeTexture = cape.Texture;
        IsSlimModel = variant == SkinModelVariant.Slim;
        _onAppearanceChanged(preservedSkin, cape.Texture, variant, preservedSkin.CreateHeadPreview(64));

        if (_activeAccount is not null)
        {
            _activeAccount.ActiveCapeId = string.IsNullOrEmpty(cape.Id) ? null : cape.Id;
            _activeAccount.SkinVariant = variant;
            await _accountRepository.UpsertAsync(_activeAccount);
        }

        await SyncCapeToMicrosoftIfActiveAsync(cape);
    }

    public async Task ToggleActiveCapeAsync()
    {
        if (_activeAccount is null || _activeAccount.AccountType == AccountType.Offline)
            return;

        // Wait for any in-flight startup profile sync before checking available capes
        if (_inFlightSyncTask is { IsCompleted: false } inflight)
        {
            try { await inflight; } catch { /* ignore */ }
        }

        await EnsureWardrobeLoadedAsync();
        if (_activeAccount?.AccountType == AccountType.Microsoft && Capes.Count <= 1)
            await SyncOnlineProfileInternalAsync(_activeAccount, silent: true);

        if (Capes.Count == 0)
            return;

        var current = Capes.FirstOrDefault(c => c.IsSelected);
        var hasActiveCape = ActiveCapeTexture is not null || (current is not null && !string.IsNullOrEmpty(current.Id));

        if (hasActiveCape)
        {
            if (current is not null && !string.IsNullOrEmpty(current.Id))
                _lastEquippedCapeId = current.Id;
            else if (!string.IsNullOrWhiteSpace(_activeAccount?.ActiveCapeId))
                _lastEquippedCapeId = _activeAccount.ActiveCapeId;

            var noneCape = Capes.FirstOrDefault(c => c.Id == CapeNoneId) ?? Capes.First();
            await SelectCapeDirectlyAsync(noneCape);
            return;
        }

        var restoreCape = (!string.IsNullOrWhiteSpace(_lastEquippedCapeId)
                ? Capes.FirstOrDefault(c => c.Id == _lastEquippedCapeId)
                : null)
            ?? Capes.FirstOrDefault(c => c.Id != CapeNoneId);

        if (restoreCape is not null)
            await SelectCapeDirectlyAsync(restoreCape);
    }

    [RelayCommand]
    private void OpenCustomizeActiveSkin()
    {
        var active = SavedSkins.Concat(DefaultSkins).FirstOrDefault(s => s.IsSelected)
                     ?? DefaultSkins.FirstOrDefault();
        if (active is not null)
            OpenCustomizeForSkin(active);
    }

    [RelayCommand]
    private void OpenCustomizeForSkin(SkinEntryViewModel entry)
    {
        _editingSkinEntry = entry;
        _draftPendingPngSourcePath = null;
        IsEditingBuiltIn = entry.IsBuiltIn;
        DraftSkinName = entry.Name;
        DraftSkinTexture = entry.Texture;
        DraftIsSlim = entry.Variant == SkinModelVariant.Slim;
        DraftIsWalking = false;

        var activeCape = Capes.FirstOrDefault(c => c.IsSelected) ?? Capes.First();
        SelectDraftCape(activeCape);
        IsEditorOpen = true;
    }

    [RelayCommand]
    private void CloseEditor()
    {
        IsEditorOpen = false;
        _editingSkinEntry = null;
        _draftPendingPngSourcePath = null;
    }

    [RelayCommand]
    private void SetDraftClassic() => DraftIsSlim = false;

    [RelayCommand]
    private void SetDraftSlim() => DraftIsSlim = true;

    [RelayCommand]
    private void SetDraftIdle() => DraftIsWalking = false;

    [RelayCommand]
    private void SetDraftWalk() => DraftIsWalking = true;

    [RelayCommand]
    private void SelectDraftCape(CapeEntryViewModel cape)
    {
        DraftCapeId = cape.Id;
        DraftCapeTexture = cape.Texture;
        foreach (var item in Capes)
            item.IsDraftSelected = item.Id == cape.Id;
    }

    [RelayCommand]
    private async Task ReplaceDraftTextureAsync()
    {
        var path = await _dialogService.PickPngFileAsync(L("Выберите новый PNG-файл текстуры скина", "Select new skin texture PNG"));
        if (string.IsNullOrWhiteSpace(path))
            return;

        var parsed = PixelTexture.TryLoadSkinFromFile(path);
        if (parsed is null || parsed.Width < 64 || parsed.Height < 32)
        {
            StatusMessage = L("Некорректный PNG-файл скина (требуется 64×64 или 64×32).", "Invalid skin PNG (expected 64×64 or 64×32).");
            return;
        }

        _draftPendingPngSourcePath = path;
        DraftSkinTexture = parsed;
    }

    [RelayCommand]
    private async Task SaveEditorAsync()
    {
        if (_editingSkinEntry is null || DraftSkinTexture is null)
        {
            CloseEditor();
            return;
        }

        var chosenVariant = DraftIsSlim ? SkinModelVariant.Slim : SkinModelVariant.Classic;
        var chosenCape = Capes.FirstOrDefault(c => c.Id == DraftCapeId) ?? Capes.First();
        var targetEntry = _editingSkinEntry;

        if (!targetEntry.IsBuiltIn)
        {
            var destPath = targetEntry.FilePath ?? Path.Combine(_pathService.SkinsDirectory, $"{targetEntry.Id}.png");
            if (!string.IsNullOrWhiteSpace(_draftPendingPngSourcePath) && File.Exists(_draftPendingPngSourcePath))
            {
                Directory.CreateDirectory(_pathService.SkinsDirectory);
                File.Copy(_draftPendingPngSourcePath, destPath, overwrite: true);
            }

            var updatedName = string.IsNullOrWhiteSpace(DraftSkinName) ? targetEntry.Name : DraftSkinName.Trim();
            targetEntry.UpdateTextureAndVariant(DraftSkinTexture, chosenVariant, destPath, updatedName);

            await _skinRepository.UpsertAsync(new SkinItem
            {
                Id = targetEntry.Id,
                Name = updatedName,
                FilePath = destPath,
                Variant = chosenVariant,
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
        else if (!string.IsNullOrWhiteSpace(_draftPendingPngSourcePath) && File.Exists(_draftPendingPngSourcePath))
        {
            // Replacing texture on a built-in skin creates a new saved custom skin
            var newId = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(_pathService.SkinsDirectory);
            var destPath = Path.Combine(_pathService.SkinsDirectory, $"{newId}.png");
            File.Copy(_draftPendingPngSourcePath, destPath, overwrite: true);
            var newName = Path.GetFileNameWithoutExtension(_draftPendingPngSourcePath);
            if (string.IsNullOrWhiteSpace(newName)) newName = L("Мой скин", "My Skin");

            await _skinRepository.UpsertAsync(new SkinItem
            {
                Id = newId,
                Name = newName,
                FilePath = destPath,
                Variant = chosenVariant,
                CreatedAt = DateTimeOffset.UtcNow
            });

            var created = new SkinEntryViewModel(newId, newName, chosenVariant, DraftSkinTexture, isBuiltIn: false, destPath);
            SavedSkins.Insert(0, created);
            targetEntry = created;
        }

        ApplySelection(targetEntry, chosenCape, chosenVariant);
        await SaveActiveAccountAppearanceAsync(targetEntry.Id, chosenCape.Id, chosenVariant);
        CloseEditor();
        await UploadSkinToMicrosoftIfActiveAsync(targetEntry, chosenVariant);
        await SyncCapeToMicrosoftIfActiveAsync(chosenCape);
    }

    private Task UploadSkinToMicrosoftIfActiveAsync(SkinEntryViewModel entry, SkinModelVariant variant) =>
        UploadSkinTextureToMicrosoftAsync(entry.Name, entry.Texture, entry.FilePath, variant);

    private async Task UploadSkinTextureToMicrosoftAsync(
        string displayName,
        PixelTexture texture,
        string? existingFilePath,
        SkinModelVariant variant)
    {
        if (_activeAccount is null || _activeAccount.AccountType == AccountType.Offline)
        {
            StatusMessage = L(
                $"Скин «{displayName}» выбран для 3D-превью (в игре скины работают с Microsoft или Ely.by).",
                $"Skin \"{displayName}\" selected for 3D preview (in-game skins require Microsoft or Ely.by).");
            return;
        }

        if (_activeAccount.AccountType == AccountType.ElyBy)
        {
            StatusMessage = L(
                "3D-превью обновлено. На аккаунте Ely.by смена скина в игре выполняется на сайте ely.by/skins.",
                "3D preview updated. To change your in-game Ely.by skin, upload it on ely.by/skins.");
            return;
        }

        if (_activeAccount.AccountType == AccountType.CustomYggdrasil)
        {
            StatusMessage = L(
                "3D-превью обновлено. Смена скина в игре выполняется на сайте вашего Yggdrasil-сервера.",
                "3D preview updated. In-game skins are managed on your Yggdrasil server.");
            return;
        }

        var targetAccount = _activeAccount;
        IsSyncingProfile = true;
        try
        {
            string uploadPath;
            string? tempFile = null;
            if (!string.IsNullOrWhiteSpace(existingFilePath) && File.Exists(existingFilePath))
            {
                uploadPath = existingFilePath;
            }
            else
            {
                var dir = Path.Combine(_pathService.CacheDirectory, "online-skins");
                Directory.CreateDirectory(dir);
                tempFile = Path.Combine(dir, $"upload-{Guid.NewGuid():N}.png");
                texture.SaveAsPng(tempFile);
                uploadPath = tempFile;
            }

            try
            {
                await _profileService.UploadSkinAsync(targetAccount, uploadPath, variant);
                try
                {
                    var accSkinsDir = Path.Combine(_pathService.CacheDirectory, "account-skins");
                    Directory.CreateDirectory(accSkinsDir);
                    var cachedAccSkinPath = Path.Combine(accSkinsDir, $"{targetAccount.Id}.png");
                    if (!string.Equals(Path.GetFullPath(uploadPath), Path.GetFullPath(cachedAccSkinPath), StringComparison.OrdinalIgnoreCase))
                        File.Copy(uploadPath, cachedAccSkinPath, overwrite: true);
                }
                catch { /* non-fatal cache update */ }

                StatusMessage = L($"Скин «{displayName}» синхронизирован с профилем Microsoft.", $"Skin \"{displayName}\" synced to your Microsoft profile.");
            }
            finally
            {
                if (tempFile is not null && File.Exists(tempFile))
                    try { File.Delete(tempFile); } catch { /* ignore */ }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = L($"Не удалось загрузить скин в Microsoft: {ex.Message}", $"Failed to upload skin to Microsoft: {ex.Message}");
        }
        finally
        {
            IsSyncingProfile = false;
        }
    }

    private async Task SyncCapeToMicrosoftIfActiveAsync(CapeEntryViewModel cape)
    {
        if (_activeAccount is null || _activeAccount.AccountType == AccountType.Offline)
        {
            StatusMessage = L(
                "Плащ обновлён для локального 3D-превью.",
                "Cape updated for local 3D preview.");
            return;
        }

        if (_activeAccount.AccountType == AccountType.ElyBy)
        {
            StatusMessage = L(
                "На аккаунте Ely.by плащ настраивается на сайте ely.by/skins.",
                "Ely.by capes are managed on ely.by/skins.");
            return;
        }

        if (_activeAccount.AccountType != AccountType.Microsoft)
            return;

        IsSyncingProfile = true;
        try
        {
            if (string.IsNullOrWhiteSpace(cape.Id))
            {
                await _profileService.HideCapeAsync(_activeAccount);
                PersistActiveCapeSelectionCache(_activeAccount, null);
                StatusMessage = L("Плащ скрыт в профиле Microsoft.", "Cape hidden on your Microsoft profile.");
            }
            else
            {
                await _profileService.SetActiveCapeAsync(_activeAccount, cape.Id);
                PersistActiveCapeSelectionCache(_activeAccount, cape);
                StatusMessage = L($"Плащ «{cape.Name}» применён в профиле Microsoft.", $"Cape \"{cape.Name}\" equipped on your Microsoft profile.");
            }
        }
        catch (Exception ex)
        {
            StatusMessage = L($"Не удалось обновить плащ Microsoft: {ex.Message}", $"Failed to update Microsoft cape: {ex.Message}");
        }
        finally
        {
            IsSyncingProfile = false;
        }
    }

    private void InitializeOnlinePlaceholderCapes()
    {
        ClearCapesAndDispose();
        Capes.Add(new CapeEntryViewModel(CapeNoneId, L("Без плаща", "No cape"), null));
        OnPropertyChanged(nameof(HasRealCapes));
    }

    private void ApplySelection(SkinEntryViewModel skin, CapeEntryViewModel cape, SkinModelVariant variant)
    {
        foreach (var item in SavedSkins)
            item.IsSelected = item.Id == skin.Id;

        foreach (var item in DefaultSkins)
            item.IsSelected = item.Id == skin.Id;

        foreach (var item in Capes)
            item.IsSelected = item.Id == cape.Id;

        if (!string.IsNullOrEmpty(cape.Id))
            _lastEquippedCapeId = cape.Id;

        ActiveSkinTexture = skin.Texture;
        ActiveCapeTexture = cape.Texture;
        IsSlimModel = variant == SkinModelVariant.Slim;

        _onAppearanceChanged(skin.Texture, cape.Texture, variant, skin.Texture.CreateHeadPreview(64));
    }

    private sealed record CachedAccountCapeItem(string Id, string Alias, bool IsActive, string? LocalCachedPath);

    private string GetAccountCapesCacheDir() => Path.Combine(_pathService.CacheDirectory, "account-capes");

    private PixelTexture? TryLoadCachedActiveCape(Account account)
    {
        try
        {
            var pngPath = Path.Combine(GetAccountCapesCacheDir(), $"{account.Id}.png");
            if (File.Exists(pngPath) && new FileInfo(pngPath).Length > 0)
                return PixelTexture.TryLoadCapeFromFile(pngPath);
        }
        catch { /* non-fatal */ }
        return null;
    }

    private bool TryRestoreCachedAccountCapes(Account account)
    {
        try
        {
            var jsonPath = Path.Combine(GetAccountCapesCacheDir(), $"{account.Id}.json");
            if (!File.Exists(jsonPath))
                return false;

            var items = JsonSerializer.Deserialize<List<CachedAccountCapeItem>>(File.ReadAllText(jsonPath, Encoding.UTF8));
            if (items is null || items.Count == 0)
                return false;

            ClearCapesAndDispose();
            Capes.Add(new CapeEntryViewModel(CapeNoneId, L("Без плаща", "No cape"), null));
            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.Id)) continue;
                var tex = !string.IsNullOrWhiteSpace(item.LocalCachedPath) && File.Exists(item.LocalCachedPath)
                    ? PixelTexture.TryLoadCapeFromFile(item.LocalCachedPath)
                    : null;
                Capes.Add(new CapeEntryViewModel(item.Id, item.Alias, tex, item.LocalCachedPath) { IsSelected = item.IsActive });
            }

            var active = Capes.FirstOrDefault(c => c.IsSelected) ?? Capes.First();
            active.IsSelected = true;
            if (ActiveCapeTexture is null && active.Texture is not null)
                ActiveCapeTexture = active.Texture;
            OnPropertyChanged(nameof(HasRealCapes));
            return Capes.Count > 1;
        }
        catch
        {
            return false;
        }
    }

    private void PersistAccountCapesCache(Account account, IReadOnlyList<MinecraftOnlineCape> capes)
    {
        try
        {
            var dir = GetAccountCapesCacheDir();
            Directory.CreateDirectory(dir);

            var serialized = capes
                .Select(c => new CachedAccountCapeItem(c.Id, c.Alias, c.IsActive, c.LocalCachedPath))
                .ToList();
            var jsonPath = Path.Combine(dir, $"{account.Id}.json");
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(serialized), Encoding.UTF8);

            var activePngPath = Path.Combine(dir, $"{account.Id}.png");
            var activeCape = capes.FirstOrDefault(c => c.IsActive);
            if (!string.IsNullOrWhiteSpace(activeCape?.LocalCachedPath) && File.Exists(activeCape.LocalCachedPath))
            {
                File.Copy(activeCape.LocalCachedPath, activePngPath, overwrite: true);
            }
            else if (File.Exists(activePngPath))
            {
                File.Delete(activePngPath);
            }
        }
        catch { /* non-fatal cache error */ }
    }

    private void PersistActiveCapeSelectionCache(Account account, CapeEntryViewModel? equippedCape)
    {
        try
        {
            var dir = GetAccountCapesCacheDir();
            Directory.CreateDirectory(dir);
            var activePngPath = Path.Combine(dir, $"{account.Id}.png");

            if (equippedCape is not null && !string.IsNullOrWhiteSpace(equippedCape.CachedFilePath) && File.Exists(equippedCape.CachedFilePath))
                File.Copy(equippedCape.CachedFilePath, activePngPath, overwrite: true);
            else if (equippedCape is null && File.Exists(activePngPath))
                File.Delete(activePngPath);

            var jsonPath = Path.Combine(dir, $"{account.Id}.json");
            if (File.Exists(jsonPath))
            {
                var items = JsonSerializer.Deserialize<List<CachedAccountCapeItem>>(File.ReadAllText(jsonPath, Encoding.UTF8));
                if (items is not null)
                {
                    var updated = items
                        .Select(i => i with { IsActive = equippedCape is not null && string.Equals(i.Id, equippedCape.Id, StringComparison.Ordinal) })
                        .ToList();
                    File.WriteAllText(jsonPath, JsonSerializer.Serialize(updated), Encoding.UTF8);
                }
            }
        }
        catch { /* non-fatal cache error */ }
    }

    private static string ComputeFileThumbKey(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            var raw = $"{filePath}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..20];
        }
        catch
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(filePath))).ToLowerInvariant()[..20];
        }
    }

    private static Bitmap LoadOrRenderSkinThumb(string cacheDir, string key, SkinModelVariant variant, PixelTexture texture)
    {
        // Bump suffix (v2) when 3D shadow/renderer changes so stale thumbnails regenerate automatically
        var path = Path.Combine(cacheDir, $"{key}-{(variant == SkinModelVariant.Slim ? "slim" : "classic")}-v2.png");
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                using var fs = File.OpenRead(path);
                return new Bitmap(fs);
            }
        }
        catch { /* fall through to re-render */ }

        var rendered = MinecraftCharacterRenderer.RenderFullBodyThumbnail(texture, null, variant == SkinModelVariant.Slim);
        try
        {
            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            rendered.Save(tmp, new PngBitmapEncoderOptions());
            File.Move(tmp, path, overwrite: true);
        }
        catch { /* non-fatal */ }
        return rendered;
    }

    private async Task SaveActiveAccountAppearanceAsync(string skinId, string capeId, SkinModelVariant variant)
    {
        if (_activeAccount is null)
            return;

        _activeAccount.ActiveSkinId = skinId;
        _activeAccount.ActiveCapeId = string.IsNullOrEmpty(capeId) ? null : capeId;
        _activeAccount.SkinVariant = variant;
        await _accountRepository.UpsertAsync(_activeAccount);
    }
}
