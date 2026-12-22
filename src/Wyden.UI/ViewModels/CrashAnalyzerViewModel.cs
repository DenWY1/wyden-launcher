using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Services;

namespace Wyden.UI.ViewModels;

/// <summary>
/// ViewModel for the crash diagnostics dialog (offline log analysis and optional OpenAI-compatible review).
/// </summary>
public sealed partial class CrashAnalyzerViewModel : ViewModelBase
{
    private readonly ICrashAnalyzer _crashAnalyzer;
    private readonly IAiAssistantClient _aiClient;
    private readonly IGameLauncher _gameLauncher;
    private readonly IPlatformDialogService _dialogService;
    private readonly Action _onOpenAiSettings;
    private readonly Action<string>? _onOpenInstanceMods;
    private readonly Action<string>? _onStartModBisect;

    private CrashReport? _currentReport;
    private CancellationTokenSource? _aiCts;

    public CrashAnalyzerViewModel(
        ICrashAnalyzer crashAnalyzer,
        IAiAssistantClient aiClient,
        IGameLauncher gameLauncher,
        IPlatformDialogService dialogService,
        Action onOpenAiSettings,
        Action<string>? onOpenInstanceMods = null,
        Action<string>? onStartModBisect = null)
    {
        _crashAnalyzer = crashAnalyzer;
        _aiClient = aiClient;
        _gameLauncher = gameLauncher;
        _dialogService = dialogService;
        _onOpenAiSettings = onOpenAiSettings;
        _onOpenInstanceMods = onOpenInstanceMods;
        _onStartModBisect = onStartModBisect;
    }

    public ObservableCollection<string> SuspectedMods { get; } = [];
    public ObservableCollection<string> SuggestedActions { get; } = [];

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _isAnalyzing;
    [ObservableProperty] private string _instanceName = string.Empty;
    [ObservableProperty] private string _exitCodeBadge = string.Empty;
    [ObservableProperty] private string _diagnosisTitle = string.Empty;
    [ObservableProperty] private string _diagnosisExplanation = string.Empty;
    [ObservableProperty] private string? _technicalRootCause;
    [ObservableProperty] private string _logExcerpt = string.Empty;
    [ObservableProperty] private string? _crashFilePath;
    [ObservableProperty] private bool _isCriticalSeverity;
    [ObservableProperty] private bool _isCopiedReport;

    // Optional AI Deep Analysis
    [ObservableProperty] private bool _isAiEnabled;
    [ObservableProperty] private bool _isAiAnalyzing;
    [ObservableProperty] private string? _aiAnalysisText;
    [ObservableProperty] private string? _aiErrorText;

    public bool HasSuspectedMods => SuspectedMods.Count > 0;
    public bool HasTechnicalRootCause => !string.IsNullOrWhiteSpace(TechnicalRootCause);
    public bool CanOpenInstanceMods => _onOpenInstanceMods is not null && !string.IsNullOrWhiteSpace(_currentReport?.InstanceId);
    public bool CanStartModBisect => _onStartModBisect is not null && !string.IsNullOrWhiteSpace(_currentReport?.InstanceId);
    public bool HasCrashFile => !string.IsNullOrWhiteSpace(CrashFilePath) && File.Exists(CrashFilePath);
    public bool HasLogExcerpt => !string.IsNullOrWhiteSpace(LogExcerpt);
    public bool HasAiAnalysis => !string.IsNullOrWhiteSpace(AiAnalysisText);
    public bool HasAiError => !string.IsNullOrWhiteSpace(AiErrorText);
    public bool ShowAiPanel => IsAiAnalyzing || HasAiAnalysis || HasAiError;

    partial void OnTechnicalRootCauseChanged(string? value) => OnPropertyChanged(nameof(HasTechnicalRootCause));
    partial void OnCrashFilePathChanged(string? value) => OnPropertyChanged(nameof(HasCrashFile));
    partial void OnLogExcerptChanged(string value) => OnPropertyChanged(nameof(HasLogExcerpt));
    partial void OnIsAiAnalyzingChanged(bool value) => OnPropertyChanged(nameof(ShowAiPanel));
    partial void OnAiAnalysisTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasAiAnalysis));
        OnPropertyChanged(nameof(ShowAiPanel));
    }
    partial void OnAiErrorTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasAiError));
        OnPropertyChanged(nameof(ShowAiPanel));
    }

    public async Task AnalyzeAndOpenAsync(string instanceId, int exitCode)
    {
        _aiCts?.Cancel();
        IsAiEnabled = _aiClient.IsEnabled;
        IsAiAnalyzing = false;
        AiAnalysisText = null;
        AiErrorText = null;
        IsCopiedReport = false;
        IsAnalyzing = true;
        IsOpen = true;

        try
        {
            var liveLog = string.Join(
                Environment.NewLine,
                _gameLauncher.GetRecentLogs().TakeLast(160).Select(l => l.Line));

            var report = await _crashAnalyzer.AnalyzeAsync(instanceId, exitCode, liveLog);
            _currentReport = report;

            InstanceName = report.InstanceName;
            ExitCodeBadge = exitCode != 0 ? $"Exit {exitCode}" : "Log Check";
            DiagnosisTitle = report.Title;
            DiagnosisExplanation = report.Explanation;
            TechnicalRootCause = report.TechnicalRootCause;
            LogExcerpt = report.LogExcerpt;
            CrashFilePath = report.CrashReportFilePath;
            IsCriticalSeverity = report.Severity == CrashSeverity.Critical;

            SuspectedMods.Clear();
            foreach (var mod in report.SuspectedMods)
                SuspectedMods.Add(mod);

            SuggestedActions.Clear();
            foreach (var act in report.SuggestedActions)
                SuggestedActions.Add(act);

            OnPropertyChanged(nameof(HasSuspectedMods));
            OnPropertyChanged(nameof(CanOpenInstanceMods));
            OnPropertyChanged(nameof(CanStartModBisect));
        }
        catch (Exception ex)
        {
            DiagnosisTitle = L("Ошибка анализа краша", "Crash analysis error");
            DiagnosisExplanation = ex.Message;
            TechnicalRootCause = null;
            LogExcerpt = string.Empty;
            CrashFilePath = null;
            SuspectedMods.Clear();
            SuggestedActions.Clear();
            OnPropertyChanged(nameof(HasSuspectedMods));
            OnPropertyChanged(nameof(CanOpenInstanceMods));
            OnPropertyChanged(nameof(CanStartModBisect));
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    [RelayCommand]
    private void Close()
    {
        _aiCts?.Cancel();
        IsOpen = false;
    }

    [RelayCommand]
    private void OpenCrashReportFolder()
    {
        if (string.IsNullOrWhiteSpace(CrashFilePath))
            return;

        var dir = Path.GetDirectoryName(CrashFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
            _dialogService.OpenFolderInExplorer(dir);
    }

    [RelayCommand]
    private async Task CopyReportSummaryAsync()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Instance: {InstanceName} ({ExitCodeBadge})");
        sb.AppendLine($"Diagnosis: {DiagnosisTitle}");
        sb.AppendLine(DiagnosisExplanation);
        if (!string.IsNullOrWhiteSpace(TechnicalRootCause))
            sb.AppendLine($"Root cause: {TechnicalRootCause}");
        if (SuspectedMods.Count > 0)
            sb.AppendLine($"Suspected: {string.Join(", ", SuspectedMods)}");
        if (!string.IsNullOrWhiteSpace(AiAnalysisText))
        {
            sb.AppendLine();
            sb.AppendLine("--- AI Analysis ---");
            sb.AppendLine(AiAnalysisText);
        }
        if (!string.IsNullOrWhiteSpace(LogExcerpt))
        {
            sb.AppendLine();
            sb.AppendLine("--- Log Excerpt ---");
            sb.AppendLine(LogExcerpt);
        }

        await _dialogService.CopyTextToClipboardAsync(sb.ToString());
        IsCopiedReport = true;
        await Task.Delay(2000);
        IsCopiedReport = false;
    }

    [RelayCommand]
    private async Task RunAiAnalysisAsync()
    {
        if (_currentReport is null || IsAiAnalyzing)
            return;

        if (!_aiClient.IsEnabled)
        {
            OpenAiSettings();
            return;
        }

        _aiCts?.Cancel();
        var cts = new CancellationTokenSource();
        _aiCts = cts;

        IsAiAnalyzing = true;
        AiErrorText = null;
        AiAnalysisText = null;

        try
        {
            var answer = await _aiClient.AnalyzeCrashAsync(_currentReport, cts.Token);
            if (!cts.IsCancellationRequested)
                AiAnalysisText = answer;
        }
        catch (OperationCanceledException)
        {
            // Cancelled by closing modal
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
                AiErrorText = ex.Message;
        }
        finally
        {
            if (_aiCts == cts)
                IsAiAnalyzing = false;
        }
    }

    [RelayCommand]
    private void OpenAiSettings()
    {
        Close();
        _onOpenAiSettings();
    }

    [RelayCommand]
    private void OpenInstanceMods()
    {
        var id = _currentReport?.InstanceId;
        if (string.IsNullOrWhiteSpace(id) || _onOpenInstanceMods is null)
            return;

        Close();
        _onOpenInstanceMods(id);
    }

    [RelayCommand]
    private void StartModBisect()
    {
        var id = _currentReport?.InstanceId;
        if (string.IsNullOrWhiteSpace(id) || _onStartModBisect is null)
            return;

        Close();
        _onStartModBisect(id);
    }
}
