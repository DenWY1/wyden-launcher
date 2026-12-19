using Avalonia.Controls;
using Avalonia.Input;
using Wyden.UI.ViewModels;

namespace Wyden.UI.Views;

public partial class InstanceDetailView : UserControl
{
    public InstanceDetailView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, OnModsDragOver);
        AddHandler(DragDrop.DropEvent, OnModsDrop);
    }

    private void OnModsDragOver(object? sender, DragEventArgs e)
    {
        if (DataContext is InstanceDetailViewModel vm &&
            vm.IsTabMods &&
            e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void OnModsDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not InstanceDetailViewModel vm || !vm.IsTabMods)
            return;

        var files = e.DataTransfer.TryGetFiles();
        if (files is null)
            return;

        var jarPaths = files
            .Select(f => f.Path.LocalPath)
            .Where(p => !string.IsNullOrWhiteSpace(p) &&
                        (p.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                         p.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (jarPaths.Count > 0)
            _ = vm.ImportDroppedModFilesAsync(jarPaths);

        e.Handled = true;
    }
}
