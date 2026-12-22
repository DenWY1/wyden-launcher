using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Rendering;
using Wyden.UI.Services;

namespace Wyden.UI.ViewModels;

public sealed partial class BgSwatchItem : ViewModelBase
{
    public BgSwatchItem(IconBackgroundOption option) => Option = option;
    public IconBackgroundOption Option { get; }
    public string Id => Option.Id;
    public string Label => Option.Label;
    public SolidColorBrush Brush => Option.Brush;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class VoxelModelItem : ViewModelBase
{
    public VoxelModelItem(VoxelModelOption option) => Option = option;
    public VoxelModelOption Option { get; }
    public string Id => Option.Id;
    public string Label => Option.Label;
    public McIconCategory Category => Option.Category;
    public IImage Preview => Option.Preview;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class ModIconOptionItem : ViewModelBase
{
    public ModIconOptionItem(string key, string title, string sourceInstanceName, string cachedFilePath, Bitmap preview, bool isFromCurrentInstance)
    {
        Key = key;
        Title = title;
        SourceInstanceName = sourceInstanceName;
        CachedFilePath = cachedFilePath;
        Preview = preview;
        IsFromCurrentInstance = isFromCurrentInstance;
    }

    public string Key { get; }
    public string Title { get; }
    public string SourceInstanceName { get; }
    public string CachedFilePath { get; }
    public Bitmap Preview { get; }
    public bool IsFromCurrentInstance { get; }
    public string TooltipText => $"{Title} ({SourceInstanceName})";

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// Редактор иконок сборок:
/// 1) Аутентичные 3D-блоки и 16×16 предметы Minecraft напрямую из локального client.jar
/// 2) Иконки установленных модов/ресурспаков/шейдеров (Modrinth, CurseForge и встроенные в .jar)
/// 3) Загрузка собственного файла PNG/JPG/WEBP
/// </summary>
public sealed partial class IconEditorViewModel : ViewModelBase
{
    private static readonly Regex LogoFileRegex = new(
        @"logoFile\s*=\s*""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IPathService _pathService;
    private readonly IPlatformDialogService _dialogService;
    private readonly IInstanceRepository _instanceRepository;
    private readonly IModRepository _modRepository;
    private readonly IContentCatalogService _catalogService;

    private readonly List<VoxelModelItem> _allBlocks = [];
    private readonly List<VoxelModelItem> _allItems = [];
    private readonly List<ModIconOptionItem> _allModIcons = [];

    private Func<string, Task>? _onSavedAsync;
    private CancellationTokenSource? _modIconsCts;
    private string? _pendingModIconsInstanceId;
    private bool _modIconsLoadedForCurrentOpen;
    private bool _isCatalogLoaded;
    private bool _isCatalogLoading;
    private bool _catalogBuiltWithAuthenticJar;

    public IconEditorViewModel(
        IPathService pathService,
        IPlatformDialogService dialogService,
        IInstanceRepository instanceRepository,
        IModRepository modRepository,
        IContentCatalogService catalogService)
    {
        _pathService = pathService;
        _dialogService = dialogService;
        _instanceRepository = instanceRepository;
        _modRepository = modRepository;
        _catalogService = catalogService;
    }

    public ObservableCollection<BgSwatchItem> Backgrounds { get; } = [];
    public ObservableCollection<VoxelModelItem> FilteredBlocks { get; } = [];
    public ObservableCollection<VoxelModelItem> FilteredItems { get; } = [];
    public ObservableCollection<ModIconOptionItem> FilteredModIcons { get; } = [];

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _title = "Редактор иконок";
    [ObservableProperty] private string _selectedBgId = "blue";
    [ObservableProperty] private string _selectedModelId = "grass";
    [ObservableProperty] private string? _customFilePath;
    [ObservableProperty] private string _selectedIconLabel = string.Empty;
    [ObservableProperty] private IImage? _previewImage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTabBlocks))]
    [NotifyPropertyChangedFor(nameof(IsTabItems))]
    [NotifyPropertyChangedFor(nameof(IsTabModIcons))]
    [NotifyPropertyChangedFor(nameof(ShowBackgroundPicker))]
    private int _selectedTabIndex;

    [ObservableProperty] private string _searchQuery = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModIconsEmpty))]
    private bool _isLoadingModIcons;

    [ObservableProperty] private bool _hasAuthenticMinecraftTextures;
    [ObservableProperty] private int _blocksCount;
    [ObservableProperty] private int _itemsCount;
    [ObservableProperty] private int _modIconsCount;

    public bool IsTabBlocks => SelectedTabIndex == 0;
    public bool IsTabItems => SelectedTabIndex == 1;
    public bool IsTabModIcons => SelectedTabIndex == 2;
    public bool ShowBackgroundPicker => SelectedTabIndex != 2;
    public bool HasModIcons => FilteredModIcons.Count > 0;
    public bool IsModIconsEmpty => !IsLoadingModIcons && FilteredModIcons.Count == 0;

    partial void OnSearchQueryChanged(string value) => ApplyFilters();

    private void EnsureBackgroundsLoaded()
    {
        if (Backgrounds.Count > 0)
            return;

        foreach (var bg in IsometricVoxelIconEngine.Backgrounds)
            Backgrounds.Add(new BgSwatchItem(bg));
    }

    private async Task EnsureModelsCatalogLoadedAsync()
    {
        var hasAuthentic = IsometricVoxelIconEngine.HasAuthenticMinecraftTextures;
        HasAuthenticMinecraftTextures = hasAuthentic;

        if (_isCatalogLoaded && _catalogBuiltWithAuthenticJar == hasAuthentic)
            return;

        if (_isCatalogLoading)
            return;

        _isCatalogLoading = true;
        try
        {
            var models = await IsometricVoxelIconEngine.GetModelsAsync();
            _isCatalogLoaded = true;
            _catalogBuiltWithAuthenticJar = hasAuthentic;

            _allBlocks.Clear();
            _allItems.Clear();

            foreach (var model in models)
            {
                var item = new VoxelModelItem(model)
                {
                    IsSelected = string.IsNullOrWhiteSpace(CustomFilePath) &&
                                 string.Equals(model.Id, SelectedModelId, StringComparison.OrdinalIgnoreCase)
                };
                if (model.Category == McIconCategory.Item)
                    _allItems.Add(item);
                else
                    _allBlocks.Add(item);
            }

            BlocksCount = _allBlocks.Count;
            ItemsCount = _allItems.Count;
            ApplyFilters();
        }
        finally
        {
            _isCatalogLoading = false;
        }
    }

    public void Open(
        string title,
        string? currentIconPath,
        ModLoaderType fallbackLoader,
        Func<string, Task> onSavedAsync,
        string? instanceId = null)
    {
        EnsureBackgroundsLoaded();
        Title = title;
        _onSavedAsync = onSavedAsync;
        _pendingModIconsInstanceId = instanceId;
        _modIconsLoadedForCurrentOpen = false;
        SearchQuery = string.Empty;

        if (!string.IsNullOrWhiteSpace(currentIconPath) &&
            !currentIconPath.StartsWith("voxel:", StringComparison.OrdinalIgnoreCase) &&
            !currentIconPath.StartsWith("preset:", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(currentIconPath))
        {
            CustomFilePath = currentIconPath;
            var (bg, model) = IsometricVoxelIconEngine.ParseVoxelKey(null, fallbackLoader);
            ApplySelection(bg, model, keepCustomFile: true, customLabel: Path.GetFileName(currentIconPath));
            SelectedTabIndex = 0;
        }
        else
        {
            CustomFilePath = null;
            var (bg, model) = IsometricVoxelIconEngine.ParseVoxelKey(currentIconPath, fallbackLoader);
            ApplySelection(bg, model, keepCustomFile: false);

            var def = MinecraftClientIconRenderer.GetDefinition(model);
            SelectedTabIndex = def?.Category == McIconCategory.Item ? 1 : 0;
        }

        // Open overlay immediately without blocking the UI thread; render/populate the 65 icons asynchronously
        IsOpen = true;
        if (_isCatalogLoaded && _catalogBuiltWithAuthenticJar == IsometricVoxelIconEngine.HasAuthenticMinecraftTextures)
        {
            if (FilteredBlocks.Count != _allBlocks.Count || FilteredItems.Count != _allItems.Count)
                ApplyFilters();
        }
        else
        {
            _ = EnsureModelsCatalogLoadedAsync();
        }
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == 2 && IsOpen && !_modIconsLoadedForCurrentOpen)
        {
            _modIconsLoadedForCurrentOpen = true;
            _ = LoadModIconsAsync(_pendingModIconsInstanceId);
        }
    }

    [RelayCommand]
    private void SelectTab(string tabIndexStr)
    {
        if (int.TryParse(tabIndexStr, out var idx))
            SelectedTabIndex = Math.Clamp(idx, 0, 2);
    }

    [RelayCommand]
    private void SelectBackground(BgSwatchItem item)
    {
        CustomFilePath = null;
        ClearModIconSelection();
        ApplySelection(item.Id, SelectedModelId, keepCustomFile: false);
    }

    [RelayCommand]
    private void SelectModel(VoxelModelItem item)
    {
        CustomFilePath = null;
        ClearModIconSelection();
        ApplySelection(SelectedBgId, item.Id, keepCustomFile: false);
    }

    [RelayCommand]
    private void SelectModIcon(ModIconOptionItem item)
    {
        foreach (var b in Backgrounds) b.IsSelected = false;
        foreach (var m in _allBlocks) m.IsSelected = false;
        foreach (var m in _allItems) m.IsSelected = false;
        foreach (var mi in _allModIcons) mi.IsSelected = ReferenceEquals(mi, item);

        CustomFilePath = item.CachedFilePath;
        SelectedIconLabel = item.Title;
        PreviewImage = item.Preview;
    }

    [RelayCommand]
    private void Randomize()
    {
        if (SelectedTabIndex == 2 && _allModIcons.Count > 0)
        {
            var pick = _allModIcons[Random.Shared.Next(_allModIcons.Count)];
            SelectModIcon(pick);
            return;
        }

        CustomFilePath = null;
        ClearModIconSelection();

        var bg = Backgrounds[Random.Shared.Next(Backgrounds.Count)].Id;
        var pool = SelectedTabIndex == 1 && _allItems.Count > 0
            ? _allItems
            : _allBlocks.Count > 0 ? _allBlocks : _allItems;

        if (pool.Count == 0) return;

        var model = pool[Random.Shared.Next(pool.Count)].Id;
        ApplySelection(bg, model, keepCustomFile: false);
    }

    [RelayCommand]
    private async Task UploadCustomFileAsync()
    {
        var sourcePath = await _dialogService.PickImageFileAsync("Выберите картинку иконки (PNG, JPG, WEBP)");
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return;

        ClearModIconSelection();
        foreach (var b in Backgrounds) b.IsSelected = false;
        foreach (var m in _allBlocks) m.IsSelected = false;
        foreach (var m in _allItems) m.IsSelected = false;

        CustomFilePath = sourcePath;
        SelectedIconLabel = Path.GetFileName(sourcePath);
        PreviewImage = IsometricVoxelIconEngine.ResolveIcon(sourcePath, ModLoaderType.Vanilla);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        string resultKey;
        if (!string.IsNullOrWhiteSpace(CustomFilePath) && File.Exists(CustomFilePath))
        {
            var iconsDir = Path.Combine(_pathService.CacheDirectory, "instance-icons");
            Directory.CreateDirectory(iconsDir);

            // Copy external or cached mod icon into persistent instance-icons folder so deleting the mod never breaks the icon
            var fullSource = Path.GetFullPath(CustomFilePath);
            var fullIconsDir = Path.GetFullPath(iconsDir);
            if (!fullSource.StartsWith(fullIconsDir, StringComparison.OrdinalIgnoreCase))
            {
                var ext = Path.GetExtension(fullSource);
                if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
                var destPath = Path.Combine(iconsDir, $"{Guid.NewGuid():N}{ext}");
                File.Copy(fullSource, destPath, overwrite: true);
                IsometricVoxelIconEngine.InvalidateCustomCache(destPath);
                resultKey = destPath;
            }
            else
            {
                resultKey = CustomFilePath;
            }
        }
        else
        {
            resultKey = IsometricVoxelIconEngine.MakeVoxelKey(SelectedBgId, SelectedModelId);
        }

        CancelModIconsLoad();
        IsOpen = false;
        if (_onSavedAsync is not null)
            await _onSavedAsync(resultKey);
    }

    [RelayCommand]
    private void Close()
    {
        CancelModIconsLoad();
        IsOpen = false;
    }

    private void ApplySelection(string bgId, string modelId, bool keepCustomFile, string? customLabel = null)
    {
        SelectedBgId = bgId;
        SelectedModelId = modelId;

        foreach (var b in Backgrounds) b.IsSelected = !keepCustomFile && string.Equals(b.Id, bgId, StringComparison.OrdinalIgnoreCase);
        foreach (var m in _allBlocks) m.IsSelected = !keepCustomFile && string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase);
        foreach (var m in _allItems) m.IsSelected = !keepCustomFile && string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase);

        if (keepCustomFile && !string.IsNullOrWhiteSpace(CustomFilePath))
        {
            SelectedIconLabel = customLabel ?? Path.GetFileName(CustomFilePath);
            PreviewImage = IsometricVoxelIconEngine.ResolveIcon(CustomFilePath, ModLoaderType.Vanilla);
        }
        else
        {
            var def = MinecraftClientIconRenderer.GetDefinition(modelId);
            SelectedIconLabel = def?.Label ?? modelId;
            PreviewImage = IsometricVoxelIconEngine.GetComposedIcon(bgId, modelId, 160);
        }
    }

    private void ClearModIconSelection()
    {
        foreach (var mi in _allModIcons) mi.IsSelected = false;
    }

    private void ApplyFilters()
    {
        var q = SearchQuery?.Trim() ?? string.Empty;

        FilteredBlocks.Clear();
        foreach (var b in _allBlocks)
        {
            if (string.IsNullOrEmpty(q) ||
                b.Label.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                b.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredBlocks.Add(b);
            }
        }

        FilteredItems.Clear();
        foreach (var it in _allItems)
        {
            if (string.IsNullOrEmpty(q) ||
                it.Label.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                it.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredItems.Add(it);
            }
        }

        FilteredModIcons.Clear();
        foreach (var mi in _allModIcons)
        {
            if (string.IsNullOrEmpty(q) ||
                mi.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                mi.SourceInstanceName.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredModIcons.Add(mi);
            }
        }

        OnPropertyChanged(nameof(HasModIcons));
        OnPropertyChanged(nameof(IsModIconsEmpty));
    }

    private void CancelModIconsLoad()
    {
        _modIconsCts?.Cancel();
        _modIconsCts?.Dispose();
        _modIconsCts = null;
    }

    private async Task LoadModIconsAsync(string? currentInstanceId)
    {
        CancelModIconsLoad();
        var cts = new CancellationTokenSource();
        _modIconsCts = cts;
        var ct = cts.Token;

        IsLoadingModIcons = true;
        _allModIcons.Clear();
        FilteredModIcons.Clear();
        ModIconsCount = 0;
        OnPropertyChanged(nameof(HasModIcons));
        OnPropertyChanged(nameof(IsModIconsEmpty));

        try
        {
            var allInstances = await _instanceRepository.GetAllInstancesAsync(ct);
            var orderedInstances = allInstances
                .OrderByDescending(i => string.Equals(i.Id, currentInstanceId, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(i => i.LastPlayedAt ?? i.CreatedAt)
                .ToList();

            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<(string Key, string Title, string InstanceName, string? IconUrl, string? LocalPath, bool IsCurrent)>();

            // 1. Installed mods/packs/shaders tracked in SQLite (with Modrinth / CurseForge icon URLs)
            foreach (var inst in orderedInstances)
            {
                ct.ThrowIfCancellationRequested();
                var isCurrent = string.Equals(inst.Id, currentInstanceId, StringComparison.OrdinalIgnoreCase);
                var mods = await _modRepository.GetByInstanceAsync(inst.Id, ct);

                foreach (var mod in mods)
                {
                    if (string.IsNullOrWhiteSpace(mod.IconUrl)) continue;
                    var dedupeKey = !string.IsNullOrWhiteSpace(mod.ProjectId)
                        ? $"{mod.Platform}:{mod.ProjectId}"
                        : mod.IconUrl;

                    if (!seenKeys.Add(dedupeKey)) continue;

                    var title = string.IsNullOrWhiteSpace(mod.DisplayName) ? mod.FileName : mod.DisplayName;
                    candidates.Add((dedupeKey, title, inst.Name, mod.IconUrl, null, isCurrent));

                    if (candidates.Count >= 60) break;
                }

                if (candidates.Count >= 60) break;
            }

            // 2. Embedded PNG icons directly inside local .jar mods of the current instance (offline-friendly!)
            if (!string.IsNullOrWhiteSpace(currentInstanceId) && candidates.Count < 60)
            {
                var currentInst = orderedInstances.FirstOrDefault(i => string.Equals(i.Id, currentInstanceId, StringComparison.OrdinalIgnoreCase));
                if (currentInst is not null)
                {
                    var modsDir = Path.Combine(_pathService.GetInstanceGameDirectory(currentInst.EffectiveFolderKey), "mods");
                    var jarExtractDir = Path.Combine(_pathService.CacheDirectory, "jar-mod-icons");
                    var embedded = await Task.Run(() => ExtractEmbeddedJarIcons(modsDir, jarExtractDir, currentInst.Name, ct), ct);
                    foreach (var em in embedded)
                    {
                        if (!seenKeys.Add($"jar:{em.Title}")) continue;
                        candidates.Add(($"jar:{em.Title}", em.Title, em.InstanceName, null, em.LocalPath, true));
                        if (candidates.Count >= 60) break;
                    }
                }
            }

            // 3. Resolve/cache bitmaps with bounded concurrency
            using var gate = new SemaphoreSlim(4, 4);
            var loaded = new List<ModIconOptionItem>();
            var syncObj = new object();

            var tasks = candidates.Select(async c =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var localPath = c.LocalPath;
                    if (string.IsNullOrWhiteSpace(localPath) && !string.IsNullOrWhiteSpace(c.IconUrl))
                    {
                        var safeCacheKey = Regex.Replace(c.Key, @"[^a-zA-Z0-9_\-]", "_");
                        localPath = await _catalogService.GetCachedContentIconPathAsync(c.IconUrl, safeCacheKey, ct);
                    }

                    if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
                        return;

                    Bitmap? bmp = await Task.Run(() =>
                    {
                        try
                        {
                            using var fs = File.OpenRead(localPath);
                            return Bitmap.DecodeToWidth(fs, 128);
                        }
                        catch
                        {
                            return null;
                        }
                    }, ct);

                    if (bmp is null) return;

                    lock (syncObj)
                    {
                        loaded.Add(new ModIconOptionItem(c.Key, c.Title, c.InstanceName, localPath, bmp, c.IsCurrent));
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch
                {
                    // Skip broken icon silently
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks);
            ct.ThrowIfCancellationRequested();

            var orderedLoaded = loaded
                .OrderByDescending(x => x.IsFromCurrentInstance)
                .ThenBy(x => x.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested) return;
                _allModIcons.Clear();
                _allModIcons.AddRange(orderedLoaded);
                ModIconsCount = _allModIcons.Count;
                ApplyFilters();
            });
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (_modIconsCts == cts)
            {
                IsLoadingModIcons = false;
                OnPropertyChanged(nameof(HasModIcons));
                OnPropertyChanged(nameof(IsModIconsEmpty));
            }
        }
    }

    private static List<(string Title, string InstanceName, string LocalPath)> ExtractEmbeddedJarIcons(
        string modsDir,
        string extractCacheDir,
        string instanceName,
        CancellationToken ct)
    {
        var results = new List<(string, string, string)>();
        if (!Directory.Exists(modsDir)) return results;

        Directory.CreateDirectory(extractCacheDir);

        foreach (var file in Directory.EnumerateFiles(modsDir, "*.jar*").Take(40))
        {
            ct.ThrowIfCancellationRequested();
            if (!file.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                using var zip = ZipFile.OpenRead(file);
                string? iconEntryPath = null;
                string displayName = Path.GetFileNameWithoutExtension(file);
                if (displayName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                    displayName = Path.GetFileNameWithoutExtension(displayName);

                // Fabric / Quilt: fabric.mod.json -> "name" & "icon"
                var fabricEntry = zip.GetEntry("fabric.mod.json");
                if (fabricEntry is not null)
                {
                    using var sr = new StreamReader(fabricEntry.Open());
                    using var doc = JsonDocument.Parse(sr.ReadToEnd());
                    var root = doc.RootElement;
                    if (root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                    {
                        var n = nameProp.GetString();
                        if (!string.IsNullOrWhiteSpace(n)) displayName = n;
                    }

                    if (root.TryGetProperty("icon", out var iconProp))
                    {
                        if (iconProp.ValueKind == JsonValueKind.String)
                            iconEntryPath = iconProp.GetString();
                        else if (iconProp.ValueKind == JsonValueKind.Object)
                        {
                            // Pick largest size entry
                            foreach (var prop in iconProp.EnumerateObject())
                            {
                                if (prop.Value.ValueKind == JsonValueKind.String)
                                    iconEntryPath = prop.Value.GetString();
                            }
                        }
                    }
                }

                // Forge / NeoForge: META-INF/neoforge.mods.toml or META-INF/mods.toml -> logoFile
                if (string.IsNullOrWhiteSpace(iconEntryPath))
                {
                    var tomlEntry = zip.GetEntry("META-INF/neoforge.mods.toml") ?? zip.GetEntry("META-INF/mods.toml");
                    if (tomlEntry is not null)
                    {
                        using var sr = new StreamReader(tomlEntry.Open());
                        var text = sr.ReadToEnd();
                        var match = LogoFileRegex.Match(text);
                        if (match.Success)
                            iconEntryPath = match.Groups[1].Value;
                    }
                }

                if (string.IsNullOrWhiteSpace(iconEntryPath)) continue;

                iconEntryPath = iconEntryPath.TrimStart('/');
                var imgEntry = zip.GetEntry(iconEntryPath);
                if (imgEntry is null || imgEntry.Length < 64 || imgEntry.Length > 4 * 1024 * 1024)
                    continue;

                var ext = Path.GetExtension(iconEntryPath);
                if (string.IsNullOrWhiteSpace(ext)) ext = ".png";

                var safeName = Regex.Replace(Path.GetFileNameWithoutExtension(file), @"[^a-zA-Z0-9_\-]", "_");
                var outPath = Path.Combine(extractCacheDir, $"{safeName}{ext}");
                if (!File.Exists(outPath))
                {
                    using var src = imgEntry.Open();
                    using var dst = File.Create(outPath);
                    src.CopyTo(dst);
                }

                results.Add((displayName, instanceName, outPath));
            }
            catch
            {
                // Ignore malformed mod JARs
            }
        }

        return results;
    }
}
