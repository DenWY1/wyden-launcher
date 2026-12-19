using Avalonia.Controls;
using Avalonia.Input;
using Wyden.UI.ViewModels;

namespace Wyden.UI.Views;

public partial class ScreenshotsView : UserControl
{
    public ScreenshotsView()
    {
        InitializeComponent();
        KeyDown += OnViewKeyDown;
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ScreenshotsViewModel vm || !vm.IsLightboxOpen)
            return;

        if (e.Key == Key.Right)
        {
            vm.NextScreenshotCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Left)
        {
            vm.PreviousScreenshotCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F)
        {
            vm.ToggleFullscreenViewerCommand.Execute(null);
            e.Handled = true;
        }
    }
}
