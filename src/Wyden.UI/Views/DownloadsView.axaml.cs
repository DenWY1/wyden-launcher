using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Wyden.UI.ViewModels;

namespace Wyden.UI.Views;

public partial class DownloadsView : UserControl
{
    private DownloadsViewModel? _boundVm;

    public DownloadsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += (_, _) => SubscribeVm();
        DetachedFromVisualTree += (_, _) => UnsubscribeVm();
    }

    private void OnDataContextChanged(object? sender, EventArgs e) => SubscribeVm();

    private void SubscribeVm()
    {
        UnsubscribeVm();
        _boundVm = DataContext as DownloadsViewModel;
        if (_boundVm is not null)
            _boundVm.LogsAppended += OnLogsAppended;
    }

    private void UnsubscribeVm()
    {
        if (_boundVm is not null)
        {
            _boundVm.LogsAppended -= OnLogsAppended;
            _boundVm = null;
        }
    }

    private void OnLogsAppended(object? sender, EventArgs e)
    {
        if (_boundVm is { FilteredLogs.Count: > 0 } && ConsoleListBox is not null)
            ConsoleListBox.ScrollIntoView(_boundVm.FilteredLogs[^1]);
    }

    private async void OnCopyLogsClick(object? sender, RoutedEventArgs e)
    {
        if (_boundVm is null) return;
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.Clipboard is not null)
            {
                await topLevel.Clipboard.SetTextAsync(_boundVm.BuildAllLogsClipboardText());
                _boundVm.NotifyCopied();
            }
        }
        catch
        {
            // Clipboard access can fail if another process holds the lock
        }
    }
}
