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
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.ConsoleOutputAppended -= OnConsoleOutputAppended;

        _boundVm = DataContext as ServerHostViewModel;
        if (_boundVm is not null)
            _boundVm.ConsoleOutputAppended += OnConsoleOutputAppended;
    }

    private void OnConsoleOutputAppended(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() => HostConsoleScroller.ScrollToEnd(), DispatcherPriority.Background);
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
