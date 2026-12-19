using Avalonia.Controls;
using Avalonia.Input;
using Wyden.UI.ViewModels;

namespace Wyden.UI.Views;

public partial class CatalogView : UserControl
{
    private CatalogViewModel? _boundVm;

    public CatalogView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += (_, _) => SubscribeVm();
        DetachedFromVisualTree += (_, _) => UnsubscribeVm();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        SubscribeVm();
    }

    private void SubscribeVm()
    {
        UnsubscribeVm();
        _boundVm = DataContext as CatalogViewModel;
        if (_boundVm is not null)
            _boundVm.ScrollToTopRequested += OnScrollToTopRequested;
    }

    private void UnsubscribeVm()
    {
        if (_boundVm is not null)
        {
            _boundVm.ScrollToTopRequested -= OnScrollToTopRequested;
            _boundVm = null;
        }
    }

    private void OnScrollToTopRequested(object? sender, EventArgs e)
    {
        CatalogScrollViewer?.ScrollToHome();
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is CatalogViewModel vm)
        {
            e.Handled = true;
            vm.SearchNowCommand.Execute(null);
        }
    }

    private void OnCatalogScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv || DataContext is not CatalogViewModel vm)
            return;

        if (!vm.IsInfiniteMode || !vm.CanLoadMore || vm.IsLoadingMore || vm.IsSearching)
            return;

        var maxOffset = sv.Extent.Height - sv.Viewport.Height;
        if (maxOffset > 0 && sv.Offset.Y >= maxOffset - 260)
            vm.LoadMoreCommand.Execute(null);
    }
}
