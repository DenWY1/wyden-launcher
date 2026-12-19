using Avalonia.Controls;
using Avalonia.Input;
using Wyden.UI.ViewModels;

namespace Wyden.UI.Views;

public partial class SkinsView : UserControl
{
    public SkinsView()
    {
        InitializeComponent();
        DropSkinTile.AddHandler(DragDrop.DragOverEvent, OnSkinDragOver);
        DropSkinTile.AddHandler(DragDrop.DropEvent, OnSkinDrop);
    }

    private static void OnSkinDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Formats.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnSkinDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not SkinsViewModel vm)
            return;

        try
        {
            var files = e.DataTransfer.TryGetFiles();
            if (files is null)
                return;

            foreach (var item in files)
            {
                var localPath = item.Path.LocalPath;
                if (!string.IsNullOrWhiteSpace(localPath) &&
                    localPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    await vm.ImportSkinFromPathAsync(localPath);
                    break;
                }
            }
        }
        catch
        {
            // Ignore invalid or inaccessible dropped files
        }
    }
}
