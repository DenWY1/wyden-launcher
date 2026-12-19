using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Wyden.UI.Localization;

namespace Wyden.UI.ViewModels;

public abstract partial class ViewModelBase : ObservableObject
{
    private readonly Dictionary<string, CancellationTokenSource> _autoClearTimers = new(StringComparer.Ordinal);

    protected static bool IsEnglish => LocalizationService.IsEnglish;

    protected static string L(string ru, string en) => LocalizationService.T(ru, en);

    protected void ScheduleAutoClear(string key, Action clearAction, int delayMs = 4000)
    {
        CancelAutoClear(key);
        var cts = new CancellationTokenSource();
        _autoClearTimers[key] = cts;
        _ = RunAutoClearAsync(key, cts, clearAction, delayMs);
    }

    protected void CancelAutoClear(string key)
    {
        if (_autoClearTimers.Remove(key, out var prev))
        {
            prev.Cancel();
            prev.Dispose();
        }
    }

    private async Task RunAutoClearAsync(string key, CancellationTokenSource cts, Action clearAction, int delayMs)
    {
        try
        {
            await Task.Delay(delayMs, cts.Token);
            if (!cts.IsCancellationRequested)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!cts.IsCancellationRequested)
                        clearAction();
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by newer message or manual clear
        }
        finally
        {
            if (_autoClearTimers.TryGetValue(key, out var current) && ReferenceEquals(current, cts))
                _autoClearTimers.Remove(key);
            cts.Dispose();
        }
    }
}
