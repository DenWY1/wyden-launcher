using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Wyden.UI.ViewModels;

namespace Wyden.UI.Views;

public partial class HomeShowcaseView : UserControl
{
    private sealed class SlideAnimState
    {
        public required TranslateTransform Transform { get; init; }
        public double StartX { get; set; }
        public double StartY { get; set; }
        public long StartTick { get; set; }
    }

    private const double SlideDurationMs = 200.0;

    private readonly Dictionary<string, SlideAnimState> _slideAnims = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _animTimer;

    private Point _dragStartPoint;
    private Point _grabOffset;
    private QuickServerViewModel? _pendingDragServer;
    private Border? _pendingDragBorder;

    private bool _isDragging;
    private bool _didReorder;
    private bool _swapInProgress;
    private QuickServerViewModel? _draggingServer;

    public HomeShowcaseView()
    {
        InitializeComponent();

        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick += OnAnimTimerTick;

        AddHandler(PointerPressedEvent, OnServerPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnServerPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnServerPointerReleased, RoutingStrategies.Tunnel);
        PointerCaptureLost += OnPointerCaptureLost;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _animTimer.Stop();
        _slideAnims.Clear();
    }

    private void OnResetCameraClick(object? sender, RoutedEventArgs e)
    {
        HeroCharacter.ResetCamera();
    }

    private void OnResetCameraDoubleTapped(object? sender, TappedEventArgs e)
    {
        HeroCharacter.ResetCamera();
    }

    private void OnServerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_isDragging) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var sourceVisual = e.Source as Visual;
        if (sourceVisual?.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            _pendingDragServer = null;
            _pendingDragBorder = null;
            return;
        }

        var cardBorder = FindServerCardBorder(sourceVisual);
        if (cardBorder?.DataContext is QuickServerViewModel server)
        {
            _dragStartPoint = e.GetPosition(this);
            _grabOffset = e.GetPosition(cardBorder);
            _pendingDragServer = server;
            _pendingDragBorder = cardBorder;
        }
        else
        {
            _pendingDragServer = null;
            _pendingDragBorder = null;
        }
    }

    private void OnServerPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(this);

        if (!_isDragging)
        {
            if (_pendingDragServer is null || _pendingDragBorder is null)
                return;

            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _pendingDragServer = null;
                _pendingDragBorder = null;
                return;
            }

            var dx = pos.X - _dragStartPoint.X;
            var dy = pos.Y - _dragStartPoint.Y;
            if ((dx * dx + dy * dy) < 64.0)
                return;

            StartLiveDrag(e, pos);
            return;
        }

        e.Handled = true;
        UpdateGhostPosition(pos);
        TrySwapUnderCursor(pos);
    }

    private async void OnServerPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _pendingDragServer = null;
        _pendingDragBorder = null;

        if (!_isDragging)
            return;

        e.Handled = true;
        try { e.Pointer.Capture(null); } catch { /* ignore */ }
        try
        {
            await FinishLiveDragAsync();
        }
        catch
        {
            // Ignore reorder persistence errors on release
        }
    }

    private async void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isDragging)
            return;

        try
        {
            await FinishLiveDragAsync();
        }
        catch
        {
            // Ignore reorder persistence errors on capture loss
        }
    }

    private void StartLiveDrag(PointerEventArgs e, Point pos)
    {
        var server = _pendingDragServer!;
        var sourceBorder = _pendingDragBorder!;
        _pendingDragServer = null;
        _pendingDragBorder = null;

        _isDragging = true;
        _didReorder = false;
        _swapInProgress = false;
        _draggingServer = server;

        ServerDragGhostIcon.Source = server.Icon;
        ServerDragGhostTitle.Text = server.Name;
        ServerDragGhostAddress.Text = server.DisplayAddress;

        var ghostWidth = Math.Clamp(sourceBorder.Bounds.Width, 210, 360);
        ServerDragGhostHost.Width = ghostWidth;
        ServerDragGhostHost.IsVisible = true;
        _grabOffset = new Point(Math.Min(_grabOffset.X, ghostWidth * 0.65), Math.Min(_grabOffset.Y, 32));
        UpdateGhostPosition(pos);

        sourceBorder.Opacity = 0.22;

        try { e.Pointer.Capture(this); } catch { /* ignore */ }
        e.Handled = true;
    }

    private void UpdateGhostPosition(Point cursorInView)
    {
        Canvas.SetLeft(ServerDragGhostHost, cursorInView.X - _grabOffset.X);
        Canvas.SetTop(ServerDragGhostHost, cursorInView.Y - _grabOffset.Y);
    }

    private void TrySwapUnderCursor(Point cursorInView)
    {
        if (_swapInProgress || _draggingServer is null || DataContext is not HomeShowcaseViewModel vm)
            return;

        var panel = QuickServersItemsControl.ItemsPanelRoot;
        if (panel is null)
            return;

        var cursorInPanel = this.TranslatePoint(cursorInView, panel);
        if (cursorInPanel is null)
            return;

        QuickServerViewModel? hoveredTarget = null;
        foreach (var child in panel.Children)
        {
            if (child is not Control container) continue;
            if (container.DataContext is not QuickServerViewModel candidate) continue;
            if (candidate.Id == _draggingServer.Id) continue;

            if (container.Bounds.Contains(cursorInPanel.Value))
            {
                hoveredTarget = candidate;
                break;
            }
        }

        if (hoveredTarget is null)
            return;

        var beforePositions = new Dictionary<string, Point>(StringComparer.Ordinal);
        foreach (var child in panel.Children)
        {
            if (child is Control container && container.DataContext is QuickServerViewModel item)
            {
                var pos = container.Bounds.Position;
                if (_slideAnims.TryGetValue(item.Id, out var active))
                    pos = new Point(pos.X + active.Transform.X, pos.Y + active.Transform.Y);
                beforePositions[item.Id] = pos;
            }
        }

        _swapInProgress = true;
        if (!vm.MoveServerLive(_draggingServer.Id, hoveredTarget.Id))
        {
            _swapInProgress = false;
            return;
        }

        _didReorder = true;
        var draggedId = _draggingServer.Id;

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                var activePanel = QuickServersItemsControl.ItemsPanelRoot;
                if (activePanel is null)
                    return;

                var now = Stopwatch.GetTimestamp();
                foreach (var child in activePanel.Children)
                {
                    if (child is not Control container || container.DataContext is not QuickServerViewModel item)
                        continue;

                    var cardBorder = FindInnerServerCardBorder(container);
                    if (cardBorder is null)
                        continue;

                    if (item.Id == draggedId && _isDragging)
                    {
                        cardBorder.Opacity = 0.22;
                        continue;
                    }

                    cardBorder.Opacity = 1.0;

                    if (!beforePositions.TryGetValue(item.Id, out var oldPos))
                        continue;

                    var newPos = container.Bounds.Position;
                    var deltaX = oldPos.X - newPos.X;
                    var deltaY = oldPos.Y - newPos.Y;

                    if (Math.Abs(deltaX) < 0.5 && Math.Abs(deltaY) < 0.5)
                        continue;

                    StartSlideAnimation(item.Id, cardBorder, deltaX, deltaY, now);
                }
            }
            finally
            {
                _swapInProgress = false;
            }
        }, DispatcherPriority.Loaded);
    }

    private void StartSlideAnimation(string id, Border target, double startX, double startY, long nowTick)
    {
        if (target.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            target.RenderTransform = tt;
        }

        tt.X = startX;
        tt.Y = startY;

        _slideAnims[id] = new SlideAnimState
        {
            Transform = tt,
            StartX = startX,
            StartY = startY,
            StartTick = nowTick
        };

        if (!_animTimer.IsEnabled)
            _animTimer.Start();
    }

    private void OnAnimTimerTick(object? sender, EventArgs e)
    {
        if (_slideAnims.Count == 0)
        {
            _animTimer.Stop();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        List<string>? finished = null;

        foreach (var (id, anim) in _slideAnims)
        {
            var elapsedMs = (now - anim.StartTick) * 1000.0 / Stopwatch.Frequency;
            var t = Math.Clamp(elapsedMs / SlideDurationMs, 0.0, 1.0);
            var inv = 1.0 - t;
            var remaining = inv * inv * inv;

            anim.Transform.X = anim.StartX * remaining;
            anim.Transform.Y = anim.StartY * remaining;

            if (t >= 1.0)
            {
                anim.Transform.X = 0;
                anim.Transform.Y = 0;
                finished ??= [];
                finished.Add(id);
            }
        }

        if (finished is not null)
        {
            foreach (var id in finished)
                _slideAnims.Remove(id);
        }

        if (_slideAnims.Count == 0)
            _animTimer.Stop();
    }

    private async Task FinishLiveDragAsync()
    {
        var shouldCommit = _didReorder;

        _isDragging = false;
        _didReorder = false;
        _swapInProgress = false;
        _draggingServer = null;

        ServerDragGhostHost.IsVisible = false;

        if (QuickServersItemsControl.ItemsPanelRoot is { } panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is Control container && FindInnerServerCardBorder(container) is { } border)
                    border.Opacity = 1.0;
            }
        }

        if (shouldCommit && DataContext is HomeShowcaseViewModel vm)
            await vm.CommitServerReorderAsync();
    }

    private static Border? FindInnerServerCardBorder(Control container)
    {
        if (container is Border b && Equals(b.Tag, "ServerDragCard"))
            return b;

        return container.GetVisualDescendants()
            .OfType<Border>()
            .FirstOrDefault(x => Equals(x.Tag, "ServerDragCard"));
    }

    private static Border? FindServerCardBorder(Visual? visual)
    {
        var current = visual;
        while (current is not null)
        {
            if (current is Border b &&
                Equals(b.Tag, "ServerDragCard") &&
                b.DataContext is QuickServerViewModel)
                return b;

            current = current.GetVisualParent();
        }

        return null;
    }
}
