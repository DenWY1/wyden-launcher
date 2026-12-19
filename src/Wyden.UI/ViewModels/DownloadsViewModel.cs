using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Localization;

namespace Wyden.UI.ViewModels;

public sealed class ConsoleLogEntryViewModel
{
    public ConsoleLogEntryViewModel(GameLogLine line)
    {
        Model = line;
        TimeText = line.Timestamp.ToLocalTime().ToString("HH:mm:ss");
        LevelTag = line.Level switch
        {
            GameLogLevel.Error => "ERR",
            GameLogLevel.Warn => "WRN",
            GameLogLevel.Launcher => "SYS",
            _ => "INF"
        };
    }

    public GameLogLine Model { get; }
    public string TimeText { get; }
    public string LevelTag { get; }
    public string Text => Model.Line;
    public GameLogLevel Level => Model.Level;

    public bool IsInfo => Level == GameLogLevel.Info;
    public bool IsWarn => Level == GameLogLevel.Warn;
    public bool IsError => Level == GameLogLevel.Error;
    public bool IsLauncher => Level == GameLogLevel.Launcher;
}

public sealed partial class DownloadTaskRowViewModel : ViewModelBase
{
    public DownloadTaskRowViewModel(DownloadTaskItem model)
    {
        Model = model;
        Refresh();
    }

    public DownloadTaskItem Model { get; }
    public string Id => Model.Id;
    public string Title => Model.Title;

    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _sizeText = string.Empty;
    [ObservableProperty] private string _statusLabel = string.Empty;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _isFailed;

    public void Refresh()
    {
        ProgressPercent = Model.TotalBytes > 0
            ? Math.Clamp((double)Model.DownloadedBytes / Model.TotalBytes * 100.0, 0.0, 100.0)
            : Model.Status == DownloadTaskStatus.Completed ? 100.0 : 0.0;

        SizeText = Model.TotalBytes > 0
            ? $"{FormatBytes(Model.DownloadedBytes)} / {FormatBytes(Model.TotalBytes)}"
            : Model.DownloadedBytes > 0
                ? FormatBytes(Model.DownloadedBytes)
                : "—";

        IsRunning = Model.Status == DownloadTaskStatus.Running;
        IsCompleted = Model.Status == DownloadTaskStatus.Completed;
        IsFailed = Model.Status == DownloadTaskStatus.Failed;

        StatusLabel = Model.Status switch
        {
            DownloadTaskStatus.Running => $"{ProgressPercent:0}%",
            DownloadTaskStatus.Completed => "OK",
            DownloadTaskStatus.Failed => Model.ErrorMessage ?? "Error",
            DownloadTaskStatus.Cancelled => "Cancelled",
            _ => "..."
        };
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:0} KB";
        return $"{bytes} B";
    }
}

public sealed class JavaRuntimeRowViewModel
{
    public JavaRuntimeRowViewModel(JavaRuntime model)
    {
        Model = model;
    }

    public JavaRuntime Model { get; }
    public string MajorBadge => $"Java {Model.MajorVersion}";
    public string Title => $"{Model.Vendor} {Model.FullVersion}";
    public string ExecutablePath => Model.ExecutablePath;
    public string SourceBadge => Model.Source == JavaSource.ManagedAdoptium ? "Wyden (Temurin)" : "System";
    public bool IsManaged => Model.Source == JavaSource.ManagedAdoptium;
}

/// <summary>
/// Экран «Загрузки, Java и живая консоль»:
/// батчевая отрисовка логов stdout/stderr (раз в 100 мс), прогресс загрузок и список Java Runtime.
/// </summary>
public sealed partial class DownloadsViewModel : ViewModelBase
{
    private const int MaxUiLogLines = 2500;

    private readonly IGameLauncher _gameLauncher;
    private readonly IDownloadManager _downloadManager;
    private readonly IJavaManager _javaManager;
    private readonly ILocalizationService _localization;
    private readonly Action _onAnalyzeCrashRequested;
    private readonly ConcurrentQueue<GameLogLine> _pendingLogs = new();
    private readonly List<ConsoleLogEntryViewModel> _allLogs = [];
    private readonly Dictionary<string, DownloadTaskRowViewModel> _taskRows = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _flushTimer;

    public DownloadsViewModel(
        IGameLauncher gameLauncher,
        IDownloadManager downloadManager,
        IJavaManager javaManager,
        ILocalizationService localization,
        Action onAnalyzeCrashRequested)
    {
        _gameLauncher = gameLauncher;
        _downloadManager = downloadManager;
        _javaManager = javaManager;
        _localization = localization;
        _onAnalyzeCrashRequested = onAnalyzeCrashRequested;

        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _flushTimer.Tick += (_, _) => FlushPendingLogs();

        // Seed any logs emitted before opening screen
        foreach (var existing in _gameLauncher.GetRecentLogs())
            _pendingLogs.Enqueue(existing);
        if (!_pendingLogs.IsEmpty)
            _flushTimer.Start();

        _gameLauncher.LogReceived += (_, line) =>
        {
            _pendingLogs.Enqueue(line);
            if (!_flushTimer.IsEnabled)
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_pendingLogs.IsEmpty && !_flushTimer.IsEnabled)
                        _flushTimer.Start();
                });
        };
        _gameLauncher.GameExited += (_, _) => Dispatcher.UIThread.Post(RefreshRunningState);
        _gameLauncher.LaunchProgressChanged += (_, _) => Dispatcher.UIThread.Post(RefreshRunningState);

        _downloadManager.BatchProgressChanged += (_, bp) => Dispatcher.UIThread.Post(() => ApplyBatchProgress(bp));
        _downloadManager.TaskUpdated += (_, task) => Dispatcher.UIThread.Post(() => ApplyTaskUpdate(task));
    }

    public event EventHandler? LogsAppended;

    public ObservableCollection<ConsoleLogEntryViewModel> FilteredLogs { get; } = [];
    public ObservableCollection<DownloadTaskRowViewModel> DownloadTasks { get; } = [];
    public ObservableCollection<JavaRuntimeRowViewModel> JavaRuntimes { get; } = [];

    // Active tab: 0 = Console, 1 = Downloads & Java
    [ObservableProperty] private int _activeTabIndex;
    public bool IsTabConsole => ActiveTabIndex == 0;
    public bool IsTabDownloads => ActiveTabIndex == 1;

    // Console filters
    [ObservableProperty] private string _logSearchQuery = string.Empty;
    [ObservableProperty] private int _logLevelFilter; // 0=All, 1=Info, 2=Warn, 3=Error
    [ObservableProperty] private bool _autoScroll = true;
    [ObservableProperty] private int _totalLogCount;
    [ObservableProperty] private bool _hasRunningGame;
    [ObservableProperty] private string? _copyStatusMessage;

    partial void OnCopyStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ScheduleAutoClear("copy-status", () => CopyStatusMessage = null, 3500);
        else
            CancelAutoClear("copy-status");
    }

    public bool IsFilterAll => LogLevelFilter == 0;
    public bool IsFilterInfo => LogLevelFilter == 1;
    public bool IsFilterWarn => LogLevelFilter == 2;
    public bool IsFilterError => LogLevelFilter == 3;
    public bool IsLogsEmpty => FilteredLogs.Count == 0;

    // Batch download state
    [ObservableProperty] private bool _hasActiveBatch;
    [ObservableProperty] private string _activeBatchTitle = string.Empty;
    [ObservableProperty] private string _activeBatchStats = string.Empty;
    [ObservableProperty] private double _activeBatchPercent;
    [ObservableProperty] private bool _isDownloadsEmpty = true;

    // Java runtimes
    [ObservableProperty] private bool _isScanningJava;
    [ObservableProperty] private bool _isInstallingJava;
    [ObservableProperty] private string? _javaStatusMessage;

    partial void OnJavaStatusMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !IsScanningJava && !IsInstallingJava)
            ScheduleAutoClear("dl-java-status", () => JavaStatusMessage = null, 4500);
        else
            CancelAutoClear("dl-java-status");
    }

    partial void OnActiveTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsTabConsole));
        OnPropertyChanged(nameof(IsTabDownloads));
        if (value == 1 && JavaRuntimes.Count == 0)
            _ = RefreshJavaRuntimesAsync();
    }

    partial void OnLogSearchQueryChanged(string value) => RebuildFilteredLogs();

    partial void OnLogLevelFilterChanged(int value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterInfo));
        OnPropertyChanged(nameof(IsFilterWarn));
        OnPropertyChanged(nameof(IsFilterError));
        RebuildFilteredLogs();
    }

    [RelayCommand]
    private void SelectTab(string indexStr)
    {
        if (int.TryParse(indexStr, out var idx))
            ActiveTabIndex = Math.Clamp(idx, 0, 1);
    }

    [RelayCommand]
    private void SetLogFilter(string modeStr)
    {
        if (int.TryParse(modeStr, out var m))
            LogLevelFilter = Math.Clamp(m, 0, 3);
    }

    [RelayCommand]
    private void AnalyzeCrash() => _onAnalyzeCrashRequested();

    [RelayCommand]
    private void ClearConsole()
    {
        _gameLauncher.ClearLogs();
        _allLogs.Clear();
        FilteredLogs.Clear();
        TotalLogCount = 0;
        OnPropertyChanged(nameof(IsLogsEmpty));
    }

    [RelayCommand]
    private async Task KillRunningGamesAsync()
    {
        foreach (var id in _gameLauncher.GetRunningInstanceIds())
            await _gameLauncher.KillAsync(id);
        RefreshRunningState();
    }

    [RelayCommand]
    private void ClearCompletedDownloads()
    {
        _downloadManager.ClearCompleted();
        var toRemove = DownloadTasks.Where(t => !t.IsRunning).ToList();
        foreach (var item in toRemove)
        {
            DownloadTasks.Remove(item);
            _taskRows.Remove(item.Id);
        }

        IsDownloadsEmpty = DownloadTasks.Count == 0;
    }

    [RelayCommand]
    public async Task RefreshJavaRuntimesAsync()
    {
        if (IsScanningJava) return;
        IsScanningJava = true;
        JavaStatusMessage = null;
        try
        {
            var runtimes = await _javaManager.GetAvailableRuntimesAsync();
            JavaRuntimes.Clear();
            foreach (var rt in runtimes)
                JavaRuntimes.Add(new JavaRuntimeRowViewModel(rt));
        }
        finally
        {
            IsScanningJava = false;
        }
    }

    [RelayCommand]
    private async Task InstallTemurinMajorAsync(string majorStr)
    {
        if (IsInstallingJava || !int.TryParse(majorStr, out var major))
            return;

        IsInstallingJava = true;
        JavaStatusMessage = $"Eclipse Temurin Java {major}: ...";
        try
        {
            var progress = new Progress<double>(p =>
                Dispatcher.UIThread.Post(() => JavaStatusMessage = $"Eclipse Temurin Java {major}: {p:0}%"));
            var rt = await _javaManager.EnsureJavaMajorVersionAsync(major, progress);
            JavaStatusMessage = $"Java {rt.MajorVersion} ({rt.FullVersion}) — OK";
            await RefreshJavaRuntimesAsync();
        }
        catch (Exception ex)
        {
            JavaStatusMessage = ex.Message;
        }
        finally
        {
            IsInstallingJava = false;
        }
    }

    public string BuildAllLogsClipboardText()
    {
        var sb = new StringBuilder();
        foreach (var entry in FilteredLogs)
            sb.Append('[').Append(entry.TimeText).Append("] ").AppendLine(entry.Text);
        return sb.ToString();
    }

    public void NotifyCopied()
    {
        CopyStatusMessage = _localization.GetString("Loc.Downloads.CopiedNotice", "Скопировано");
        _ = Task.Delay(2000).ContinueWith(_ => Dispatcher.UIThread.Post(() => CopyStatusMessage = null));
    }

    public void RefreshRunningState()
    {
        HasRunningGame = _gameLauncher.GetRunningInstanceIds().Count > 0;
    }

    private void FlushPendingLogs()
    {
        if (_pendingLogs.IsEmpty)
        {
            _flushTimer.Stop();
            return;
        }

        var addedVisible = false;
        while (_pendingLogs.TryDequeue(out var line))
        {
            var vm = new ConsoleLogEntryViewModel(line);
            _allLogs.Add(vm);
            if (_allLogs.Count > MaxUiLogLines)
                _allLogs.RemoveAt(0);

            if (MatchesFilter(vm))
            {
                FilteredLogs.Add(vm);
                if (FilteredLogs.Count > MaxUiLogLines)
                    FilteredLogs.RemoveAt(0);
                addedVisible = true;
            }
        }

        TotalLogCount = _allLogs.Count;
        OnPropertyChanged(nameof(IsLogsEmpty));

        if (addedVisible && AutoScroll)
            LogsAppended?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildFilteredLogs()
    {
        FilteredLogs.Clear();
        foreach (var item in _allLogs)
        {
            if (MatchesFilter(item))
                FilteredLogs.Add(item);
        }

        OnPropertyChanged(nameof(IsLogsEmpty));
        if (AutoScroll)
            LogsAppended?.Invoke(this, EventArgs.Empty);
    }

    private bool MatchesFilter(ConsoleLogEntryViewModel item)
    {
        if (LogLevelFilter == 1 && item.Level is not (GameLogLevel.Info or GameLogLevel.Launcher))
            return false;
        if (LogLevelFilter == 2 && item.Level != GameLogLevel.Warn)
            return false;
        if (LogLevelFilter == 3 && item.Level != GameLogLevel.Error)
            return false;

        if (!string.IsNullOrWhiteSpace(LogSearchQuery))
            return item.Text.Contains(LogSearchQuery.Trim(), StringComparison.OrdinalIgnoreCase);

        return true;
    }

    private void ApplyBatchProgress(DownloadBatchProgress bp)
    {
        ActiveBatchTitle = bp.BatchTitle;
        ActiveBatchPercent = bp.Percentage;
        ActiveBatchStats = $"{bp.CompletedFiles} / {bp.TotalFiles} ({bp.Percentage:0}%)";
        HasActiveBatch = bp.CompletedFiles < bp.TotalFiles;
    }

    private void ApplyTaskUpdate(DownloadTaskItem task)
    {
        if (_taskRows.TryGetValue(task.Id, out var existing))
        {
            existing.Refresh();
        }
        else
        {
            var row = new DownloadTaskRowViewModel(task);
            _taskRows[task.Id] = row;
            DownloadTasks.Insert(0, row);
            if (DownloadTasks.Count > 80)
            {
                var last = DownloadTasks[^1];
                DownloadTasks.RemoveAt(DownloadTasks.Count - 1);
                _taskRows.Remove(last.Id);
            }
        }

        IsDownloadsEmpty = DownloadTasks.Count == 0;
    }
}
