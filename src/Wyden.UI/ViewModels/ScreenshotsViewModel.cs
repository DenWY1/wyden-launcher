using System.Buffers.Binary;
using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.UI.Localization;
using Wyden.UI.Services;

namespace Wyden.UI.ViewModels;

public sealed partial class ScreenshotItemViewModel : ViewModelBase
{
    public ScreenshotItemViewModel(
        string fullPath,
        string fileName,
        string instanceId,
        string instanceName,
        DateTimeOffset takenAt,
        long sizeBytes,
        int pixelWidth,
        int pixelHeight,
        Bitmap thumbnail)
    {
        FullPath = fullPath;
        FileName = fileName;
        InstanceId = instanceId;
        InstanceName = instanceName;
        TakenAt = takenAt;
        SizeBytes = sizeBytes;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        Thumbnail = thumbnail;
    }

    public string FullPath { get; }
    public string FileName { get; }
    public string InstanceId { get; }
    public string InstanceName { get; }
    public DateTimeOffset TakenAt { get; }
    public long SizeBytes { get; }
    public int PixelWidth { get; private set; }
    public int PixelHeight { get; private set; }
    public Bitmap Thumbnail { get; }

    [ObservableProperty]
    private bool _isSelected;

    public double FilmstripOpacity => IsSelected ? 1.0 : 0.62;

    partial void OnIsSelectedChanged(bool value) => OnPropertyChanged(nameof(FilmstripOpacity));

    public string FormatName => Path.GetExtension(FileName).TrimStart('.').ToUpperInvariant() switch
    {
        "JPEG" => "JPG",
        var s when !string.IsNullOrWhiteSpace(s) => s,
        _ => "PNG"
    };

    public string DateLabel => TakenAt.ToLocalTime().ToString("dd.MM.yyyy, HH:mm");
    public string ResolutionLabel => PixelWidth > 0 && PixelHeight > 0 ? $"{PixelWidth}×{PixelHeight}" : string.Empty;
    public bool HasResolution => PixelWidth > 0 && PixelHeight > 0;

    public string SizeLabel => SizeBytes >= 1024 * 1024
        ? $"{SizeBytes / (1024.0 * 1024.0):0.0} МБ"
        : $"{Math.Max(1, SizeBytes / 1024)} КБ";

    public string MetaLine => $"{InstanceName}  ·  {DateLabel}";

    public string ViewerMetaLine => HasResolution
        ? $"{InstanceName}  ·  {DateLabel}  ·  {ResolutionLabel}"
        : $"{InstanceName}  ·  {DateLabel}";

    public void UpdateResolutionIfMissing(int width, int height)
    {
        if (PixelWidth > 0 || width <= 0 || height <= 0)
            return;

        PixelWidth = width;
        PixelHeight = height;
        OnPropertyChanged(nameof(ResolutionLabel));
        OnPropertyChanged(nameof(HasResolution));
        OnPropertyChanged(nameof(ViewerMetaLine));
    }
}

public sealed class ScreenshotFilterOption(string id, string label)
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    public override string ToString() => Label;
}

public sealed partial class ScreenshotsViewModel : ViewModelBase
{
    private const string AllInstancesKey = "__all__";

    private readonly IInstanceRepository _instanceRepository;
    private readonly IPathService _pathService;
    private readonly IPlatformDialogService _dialogService;
    private readonly ILocalizationService _localization;

    private List<ScreenshotItemViewModel> _allScreenshots = [];
    private CancellationTokenSource? _refreshCts;
    private CancellationTokenSource? _copyFeedbackCts;

    public ScreenshotsViewModel(
        IInstanceRepository instanceRepository,
        IPathService pathService,
        IPlatformDialogService dialogService,
        ILocalizationService localization)
    {
        _instanceRepository = instanceRepository;
        _pathService = pathService;
        _dialogService = dialogService;
        _localization = localization;
    }

    public ObservableCollection<ScreenshotItemViewModel> FilteredScreenshots { get; } = [];
    public ObservableCollection<ScreenshotFilterOption> InstanceFilters { get; } = [];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private ScreenshotFilterOption? _selectedInstanceFilter;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private bool _isLoading;

    // Integrated full-surface viewer state
    [ObservableProperty] private bool _isLightboxOpen;
    [ObservableProperty] private bool _isFullscreenViewer;
    [ObservableProperty] private bool _isCopiedFeedback;
    [ObservableProperty] private ScreenshotItemViewModel? _selectedScreenshot;
    [ObservableProperty] private Bitmap? _lightboxFullImage;
    [ObservableProperty] private string _counterLabel = string.Empty;
    [ObservableProperty] private string _formatSummaryLabel = string.Empty;

    public bool ShowFilmstrip => IsLightboxOpen && !IsFullscreenViewer && FilteredScreenshots.Count > 1;
    public bool HasMultipleScreenshots => FilteredScreenshots.Count > 1;

    partial void OnSearchQueryChanged(string value) => ApplyFilter();
    partial void OnSelectedInstanceFilterChanged(ScreenshotFilterOption? value) => ApplyFilter();

    partial void OnIsLightboxOpenChanged(bool value) => OnPropertyChanged(nameof(ShowFilmstrip));
    partial void OnIsFullscreenViewerChanged(bool value) => OnPropertyChanged(nameof(ShowFilmstrip));

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsLoading) return;
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        var token = cts.Token;
        IsLoading = true;
        try
        {
            var instances = await _instanceRepository.GetAllInstancesAsync(token);
            if (token.IsCancellationRequested) return;
            var prevFilterId = SelectedInstanceFilter?.Id ?? AllInstancesKey;
            var prevSelectedPath = SelectedScreenshot?.FullPath;

            var loaded = await Task.Run(() =>
            {
                var found = new List<ScreenshotItemViewModel>();
                foreach (var inst in instances)
                {
                    if (token.IsCancellationRequested) break;
                    var dir = Path.Combine(_pathService.GetInstanceGameDirectory(inst.EffectiveFolderKey), "screenshots");
                    if (!Directory.Exists(dir)) continue;

                    foreach (var file in Directory.EnumerateFiles(dir))
                    {
                        if (token.IsCancellationRequested) break;
                        var ext = Path.GetExtension(file);
                        if (!ext.Equals(".png", StringComparison.OrdinalIgnoreCase) &&
                            !ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
                            !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
                            continue;

                        try
                        {
                            var info = new FileInfo(file);
                            var (pxW, pxH) = TryReadImageDimensionsFast(file);
                            using var fs = File.OpenRead(file);
                            var thumb = Bitmap.DecodeToWidth(fs, 240);
                            found.Add(new ScreenshotItemViewModel(
                                file,
                                info.Name,
                                inst.Id,
                                inst.Name,
                                info.LastWriteTimeUtc,
                                info.Length,
                                pxW,
                                pxH,
                                thumb));
                        }
                        catch
                        {
                            // Skip unreadable/corrupted image files
                        }
                    }
                }

                if (token.IsCancellationRequested)
                {
                    foreach (var item in found)
                    {
                        try { item.Thumbnail.Dispose(); } catch { /* ignore */ }
                    }
                    return [];
                }

                return found.OrderByDescending(s => s.TakenAt).ToList();
            });

            if (token.IsCancellationRequested)
            {
                foreach (var item in loaded)
                {
                    try { item.Thumbnail.Dispose(); } catch { /* ignore */ }
                }
                return;
            }

            foreach (var old in _allScreenshots)
                old.Thumbnail.Dispose();

            _allScreenshots = loaded;
            TotalCount = _allScreenshots.Count;

            InstanceFilters.Clear();
            InstanceFilters.Add(new ScreenshotFilterOption(
                AllInstancesKey,
                _localization.GetString("Loc.Instances.FilterAll", "Все сборки")));
            foreach (var inst in instances)
                InstanceFilters.Add(new ScreenshotFilterOption(inst.Id, inst.Name));

            SelectedInstanceFilter = InstanceFilters.FirstOrDefault(f => f.Id == prevFilterId) ?? InstanceFilters.FirstOrDefault();
            ApplyFilter();

            if (IsLightboxOpen && !string.IsNullOrWhiteSpace(prevSelectedPath))
            {
                var reselected = FilteredScreenshots.FirstOrDefault(s =>
                    string.Equals(s.FullPath, prevSelectedPath, StringComparison.OrdinalIgnoreCase));
                if (reselected is not null)
                    OpenLightbox(reselected);
                else
                    CloseLightbox();
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void OpenLightbox(ScreenshotItemViewModel item)
    {
        foreach (var s in FilteredScreenshots)
            s.IsSelected = ReferenceEquals(s, item);

        SelectedScreenshot = item;
        IsCopiedFeedback = false;

        LightboxFullImage?.Dispose();
        try
        {
            using var fs = File.OpenRead(item.FullPath);
            var full = new Bitmap(fs);
            LightboxFullImage = full;
            item.UpdateResolutionIfMissing(full.PixelSize.Width, full.PixelSize.Height);
        }
        catch
        {
            LightboxFullImage = null;
        }

        UpdateViewerFooterLabels();
        IsLightboxOpen = true;
        OnPropertyChanged(nameof(ShowFilmstrip));
        OnPropertyChanged(nameof(HasMultipleScreenshots));
    }

    [RelayCommand]
    private void CloseLightbox()
    {
        IsLightboxOpen = false;
        IsFullscreenViewer = false;
        IsCopiedFeedback = false;
        foreach (var s in FilteredScreenshots)
            s.IsSelected = false;

        SelectedScreenshot = null;
        LightboxFullImage?.Dispose();
        LightboxFullImage = null;
    }

    public void ReleaseMemory()
    {
        _refreshCts?.Cancel();
        CloseLightbox();
        FilteredScreenshots.Clear();
        foreach (var item in _allScreenshots)
        {
            try { item.Thumbnail.Dispose(); } catch { /* ignore */ }
        }
        _allScreenshots.Clear();
        IsEmpty = true;
    }

    [RelayCommand]
    private void ToggleFullscreenViewer()
    {
        IsFullscreenViewer = !IsFullscreenViewer;
    }

    [RelayCommand]
    private void NextScreenshot()
    {
        if (SelectedScreenshot is null || FilteredScreenshots.Count <= 1) return;
        var idx = FilteredScreenshots.IndexOf(SelectedScreenshot);
        if (idx < 0) return;
        OpenLightbox(FilteredScreenshots[(idx + 1) % FilteredScreenshots.Count]);
    }

    [RelayCommand]
    private void PreviousScreenshot()
    {
        if (SelectedScreenshot is null || FilteredScreenshots.Count <= 1) return;
        var idx = FilteredScreenshots.IndexOf(SelectedScreenshot);
        if (idx < 0) return;
        OpenLightbox(FilteredScreenshots[(idx - 1 + FilteredScreenshots.Count) % FilteredScreenshots.Count]);
    }

    [RelayCommand]
    private async Task CopyScreenshotAsync(ScreenshotItemViewModel? item)
    {
        var target = item ?? SelectedScreenshot;
        if (target is null) return;

        var ok = await _dialogService.CopyImageToClipboardAsync(target.FullPath);
        if (!ok) return;

        _copyFeedbackCts?.Cancel();
        var cts = new CancellationTokenSource();
        _copyFeedbackCts = cts;
        IsCopiedFeedback = true;

        try
        {
            await Task.Delay(2000, cts.Token);
            if (!cts.IsCancellationRequested)
                IsCopiedFeedback = false;
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
    }

    [RelayCommand]
    private void OpenScreenshotFolder(ScreenshotItemViewModel? item)
    {
        var target = item ?? SelectedScreenshot;
        if (target is null) return;
        var dir = Path.GetDirectoryName(target.FullPath);
        if (!string.IsNullOrWhiteSpace(dir))
            _dialogService.OpenFolderInExplorer(dir);
    }

    [RelayCommand]
    private void DeleteScreenshot(ScreenshotItemViewModel? item)
    {
        var target = item ?? SelectedScreenshot;
        if (target is null) return;

        try
        {
            var wasViewing = IsLightboxOpen && ReferenceEquals(SelectedScreenshot, target);
            var oldIndex = FilteredScreenshots.IndexOf(target);

            if (File.Exists(target.FullPath))
                File.Delete(target.FullPath);

            _allScreenshots.Remove(target);
            target.Thumbnail.Dispose();
            TotalCount = _allScreenshots.Count;
            ApplyFilter();

            if (wasViewing)
            {
                if (FilteredScreenshots.Count == 0)
                {
                    CloseLightbox();
                }
                else
                {
                    var nextIndex = Math.Clamp(oldIndex, 0, FilteredScreenshots.Count - 1);
                    OpenLightbox(FilteredScreenshots[nextIndex]);
                }
            }
        }
        catch
        {
            // Ignore locked file
        }
    }

    private void UpdateViewerFooterLabels()
    {
        if (SelectedScreenshot is null)
        {
            CounterLabel = string.Empty;
            FormatSummaryLabel = string.Empty;
            return;
        }

        var idx = FilteredScreenshots.IndexOf(SelectedScreenshot);
        var counterFmt = _localization.GetString("Loc.Screenshots.CounterFormat", "Скриншот {0} из {1}");
        CounterLabel = string.Format(counterFmt, Math.Max(1, idx + 1), Math.Max(1, FilteredScreenshots.Count));

        var fmtPrefix = _localization.GetString("Loc.Screenshots.FormatPrefix", "Формат");
        FormatSummaryLabel = $"{fmtPrefix}: {SelectedScreenshot.FormatName} · {SelectedScreenshot.SizeLabel}";
    }

    private void ApplyFilter()
    {
        IEnumerable<ScreenshotItemViewModel> q = _allScreenshots;

        if (SelectedInstanceFilter is not null && SelectedInstanceFilter.Id != AllInstancesKey)
            q = q.Where(s => s.InstanceId == SelectedInstanceFilter.Id);

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var term = SearchQuery.Trim();
            q = q.Where(s =>
                s.FileName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                s.InstanceName.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        FilteredScreenshots.Clear();
        foreach (var item in q)
            FilteredScreenshots.Add(item);

        IsEmpty = FilteredScreenshots.Count == 0;
        OnPropertyChanged(nameof(HasMultipleScreenshots));
        OnPropertyChanged(nameof(ShowFilmstrip));
        if (IsLightboxOpen)
            UpdateViewerFooterLabels();
    }

    private static (int Width, int Height) TryReadImageDimensionsFast(string filePath)
    {
        try
        {
            Span<byte> header = stackalloc byte[24];
            using var fs = File.OpenRead(filePath);
            if (fs.Read(header) < 24)
                return (0, 0);

            // PNG magic: 89 50 4E 47 0D 0A 1A 0A + IHDR width/height at offsets 16 and 20
            if (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
            {
                var w = BinaryPrimitives.ReadInt32BigEndian(header.Slice(16, 4));
                var h = BinaryPrimitives.ReadInt32BigEndian(header.Slice(20, 4));
                if (w > 0 && h > 0 && w < 32768 && h < 32768)
                    return (w, h);
            }
        }
        catch
        {
            // Fallback to full bitmap PixelSize when opened
        }

        return (0, 0);
    }
}
