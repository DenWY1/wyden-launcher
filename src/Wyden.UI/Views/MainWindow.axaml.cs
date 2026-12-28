using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Controls;
using Wyden.UI.ViewModels;

namespace Wyden.UI.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _boundVm;
    private ISettingsStore? _settingsStore;
    private SocialChatWindow? _socialChatWindow;
    private bool _geometryRestored;
    private PixelPoint? _lastNormalPosition;
    private Size? _lastNormalSize;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Closing += OnWindowClosing;
        Closed += (_, _) => CloseSocialChatWindow();
        Activated += (_, _) => _boundVm?.SetWindowActivity(isFocused: true, WindowState == WindowState.Minimized);
        Deactivated += (_, _) => _boundVm?.SetWindowActivity(isFocused: false, WindowState == WindowState.Minimized);
        PositionChanged += (_, _) => CaptureNormalBounds();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == WindowStateProperty)
            {
                UpdateMaximizeIcon();
                _boundVm?.SetWindowActivity(IsActive, WindowState == WindowState.Minimized);
            }
            else if (args.Property == ClientSizeProperty)
            {
                CaptureNormalBounds();
            }
        };
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && DataContext is MainWindowViewModel vm && vm.DismissActiveModals())
            {
                args.Handled = true;
            }
        };
    }

    public void AttachSettingsStore(ISettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
    }

    public void RestoreFromExternalActivation()
    {
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    public void RestoreSavedGeometry(LauncherSettings settings)
    {
        if (_geometryRestored)
            return;
        _geometryRestored = true;

        try
        {
            var screens = Screens.All;
            if (settings.WindowWidth is >= 1120 and <= 4000 &&
                settings.WindowHeight is >= 720 and <= 2400)
            {
                Width = settings.WindowWidth.Value;
                Height = settings.WindowHeight.Value;
            }

            if (settings.WindowX.HasValue && settings.WindowY.HasValue && screens.Count > 0)
            {
                var savedPt = new PixelPoint(settings.WindowX.Value, settings.WindowY.Value);
                var visibleOnAnyScreen = screens.Any(s =>
                    savedPt.X >= s.WorkingArea.X - 80 &&
                    savedPt.X <= s.WorkingArea.Right - 200 &&
                    savedPt.Y >= s.WorkingArea.Y - 20 &&
                    savedPt.Y <= s.WorkingArea.Bottom - 120);

                if (visibleOnAnyScreen)
                {
                    Position = savedPt;
                }
            }

            if (settings.WindowMaximized)
                WindowState = WindowState.Maximized;
        }
        catch
        {
            // Keep default centered window geometry if screen metrics are unavailable
        }
    }

    private void CaptureNormalBounds()
    {
        if (WindowState != WindowState.Normal)
            return;

        if (ClientSize.Width >= MinWidth && ClientSize.Height >= MinHeight)
            _lastNormalSize = ClientSize;
        _lastNormalPosition = Position;
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_settingsStore is null)
            return;

        try
        {
            var current = _settingsStore.Current;
            current.WindowMaximized = WindowState == WindowState.Maximized;
            if (_lastNormalSize is { } sz && sz.Width >= MinWidth && sz.Height >= MinHeight)
            {
                current.WindowWidth = Math.Round(sz.Width);
                current.WindowHeight = Math.Round(sz.Height);
            }
            if (_lastNormalPosition is { } pt)
            {
                current.WindowX = pt.X;
                current.WindowY = pt.Y;
            }

            _settingsStore.SaveAsync(current).GetAwaiter().GetResult();
        }
        catch
        {
            // Never block closing the app if settings persistence fails
        }

        try
        {
            _boundVm?.ClearPresenceOnExitAsync().Wait(TimeSpan.FromMilliseconds(800));
            _boundVm?.ServerHost.StopAllServersAsync().Wait(TimeSpan.FromSeconds(4));
        }
        catch
        {
            // Best-effort graceful shutdown of local hosted servers
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm.WindowActionRequested -= OnWindowActionRequested;
            _boundVm.RestoreWindowRequested -= OnRestoreWindowRequested;
            _boundVm.HomeShowcase.OpenSocialChatWindowRequested -= OnOpenSocialChatWindowRequested;
            _boundVm.HomeShowcase.CloseSocialChatWindowRequested -= OnCloseSocialChatWindowRequested;
        }

        _boundVm = DataContext as MainWindowViewModel;
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
            _boundVm.WindowActionRequested += OnWindowActionRequested;
            _boundVm.RestoreWindowRequested += OnRestoreWindowRequested;
            _boundVm.HomeShowcase.OpenSocialChatWindowRequested += OnOpenSocialChatWindowRequested;
            _boundVm.HomeShowcase.CloseSocialChatWindowRequested += OnCloseSocialChatWindowRequested;
            ApplyWindowBlurState(_boundVm.EnableWindowBlur);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_boundVm is not null && e.PropertyName == nameof(MainWindowViewModel.EnableWindowBlur))
            ApplyWindowBlurState(_boundVm.EnableWindowBlur);
    }

    private void ApplyWindowBlurState(bool enableBlur)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyWindowBlurState(enableBlur));
            return;
        }

        if (enableBlur && !Program.IsSoftwareRenderActive)
        {
            TransparencyLevelHint = [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None];
            Background = Brushes.Transparent;
        }
        else
        {
            TransparencyLevelHint = [WindowTransparencyLevel.None];
            ClearValue(BackgroundProperty);
        }
    }

    private void OnOpenSocialChatWindowRequested(object? sender, EventArgs e)
    {
        if (_boundVm is null)
            return;

        if (_socialChatWindow is null)
        {
            var chatWin = new SocialChatWindow
            {
                DataContext = _boundVm.HomeShowcase
            };

            if (WindowState == WindowState.Normal)
            {
                var screen = Screens.ScreenFromWindow(this);
                var workArea = screen?.WorkingArea;
                var scale = RenderScaling <= 0 ? 1.0 : RenderScaling;
                var targetX = Position.X + (int)(110 * scale);
                var targetY = Position.Y + (int)(70 * scale);
                if (workArea.HasValue)
                {
                    var winW = (int)(chatWin.Width * scale);
                    var winH = (int)(chatWin.Height * scale);
                    targetX = Math.Clamp(targetX, workArea.Value.X + 20, Math.Max(workArea.Value.X + 20, workArea.Value.Right - winW - 20));
                    targetY = Math.Clamp(targetY, workArea.Value.Y + 20, Math.Max(workArea.Value.Y + 20, workArea.Value.Bottom - winH - 20));
                }

                chatWin.WindowStartupLocation = WindowStartupLocation.Manual;
                chatWin.Position = new PixelPoint(targetX, targetY);
            }
            else
            {
                chatWin.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            chatWin.Closed += (_, _) => _socialChatWindow = null;
            _socialChatWindow = chatWin;
            chatWin.Show();
        }
        else
        {
            if (_socialChatWindow.WindowState == WindowState.Minimized)
                _socialChatWindow.WindowState = WindowState.Normal;
            _socialChatWindow.Activate();
        }
    }

    private void OnCloseSocialChatWindowRequested(object? sender, EventArgs e) => CloseSocialChatWindow();

    private void CloseSocialChatWindow()
    {
        if (_socialChatWindow is null)
            return;

        var win = _socialChatWindow;
        _socialChatWindow = null;
        win.Close();
    }

    private void OnWindowActionRequested(object? sender, LauncherWindowBehavior behavior)
    {
        if (behavior == LauncherWindowBehavior.MinimizeOnLaunch)
            WindowState = WindowState.Minimized;
        else if (behavior == LauncherWindowBehavior.HideUntilGameExit)
            Hide();
    }

    private void OnRestoreWindowRequested(object? sender, EventArgs e)
    {
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private static bool IsClickInsideInteractiveControl(object? source)
    {
        if (source is not Visual visual)
            return false;

        return visual.FindAncestorOfType<Button>(includeSelf: true) is not null
            || visual.FindAncestorOfType<TextBox>(includeSelf: true) is not null
            || visual.FindAncestorOfType<ComboBox>(includeSelf: true) is not null
            || visual.FindAncestorOfType<InteractiveLogoCubeControl>(includeSelf: true) is not null
            || visual.FindAncestorOfType<ArcticFoxCompanionControl>(includeSelf: true) is not null;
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
