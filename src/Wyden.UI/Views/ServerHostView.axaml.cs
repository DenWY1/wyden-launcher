using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Wyden.UI.ViewModels;

namespace Wyden.UI.Views;

public partial class ServerHostView : UserControl
{
    private ServerHostViewModel? _boundVm;

    public ServerHostView()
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
        _boundVm = DataContext as ServerHostViewModel;
        if (_boundVm is not null)
            _boundVm.ConsoleOutputAppended += OnConsoleOutputAppended;
    }

    private void UnsubscribeVm()
    {
        if (_boundVm is not null)
        {
            _boundVm.ConsoleOutputAppended -= OnConsoleOutputAppended;
            _boundVm = null;
        }
    }

    private void OnConsoleOutputAppended(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_boundVm is { FilteredConsoleLogs.Count: > 0 } && HostConsoleListBox is not null)
                HostConsoleListBox.ScrollIntoView(_boundVm.FilteredConsoleLogs[^1]);
        }, DispatcherPriority.Background);
    }

    private void OnConsoleCommandKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is ServerHostViewModel vm)
        {
            vm.SendConsoleCommandCommand.Execute(null);
            e.Handled = true;
        }
    }
}
