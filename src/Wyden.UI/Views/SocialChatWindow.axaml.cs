using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Wyden.UI.ViewModels;

namespace Wyden.UI.Views;

public partial class SocialChatWindow : Window
{
    private HomeShowcaseViewModel? _boundVm;

    public SocialChatWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Opened += (_, _) => ScrollToLatestMessage();
        Closed += OnWindowClosed;
        PropertyChanged += (_, args) =>
        {
            if (args.Property == WindowStateProperty)
                UpdateMaximizeIcon();
        };
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && _boundVm is { IsChatAddFriendView: true, HasSelectedFriend: true })
            {
                _boundVm.ReturnToActiveChatCommand.Execute(null);
                args.Handled = true;
            }
        };
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.ChatMessagesUpdated -= OnChatMessagesUpdated;

        _boundVm = DataContext as HomeShowcaseViewModel;
        if (_boundVm is not null)
            _boundVm.ChatMessagesUpdated += OnChatMessagesUpdated;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.ChatMessagesUpdated -= OnChatMessagesUpdated;
    }

    private void OnChatMessagesUpdated(object? sender, EventArgs e) => ScrollToLatestMessage();

    private void ScrollToLatestMessage()
    {
        Dispatcher.UIThread.Post(() => MessagesScroller.ScrollToEnd(), DispatcherPriority.Background);
    }

    private void OnSocialChatKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is HomeShowcaseViewModel vm)
        {
            vm.SendChatMessageCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnAddFriendCodeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is HomeShowcaseViewModel vm)
        {
            vm.AddFriendByCodeCommand.Execute(null);
            e.Handled = true;
        }
    }

    private static bool IsClickInsideInteractiveControl(object? source)
    {
        if (source is not Visual visual)
            return false;

        return visual.FindAncestorOfType<Button>(includeSelf: true) is not null
            || visual.FindAncestorOfType<TextBox>(includeSelf: true) is not null;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsClickInsideInteractiveControl(e.Source))
            return;

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (IsClickInsideInteractiveControl(e.Source))
            return;

        ToggleMaximize();
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e)
    {
        ToggleMaximize();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void UpdateMaximizeIcon()
    {
        var key = WindowState == WindowState.Maximized ? "IconRestore" : "IconMaximize";
        if (this.TryFindResource(key, out var res) && res is Geometry geom)
            MaximizeIcon.Data = geom;
    }
}
