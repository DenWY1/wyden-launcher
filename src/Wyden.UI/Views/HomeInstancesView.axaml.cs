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

public partial class HomeInstancesView : UserControl
{
    private sealed class SlideAnimState
    {
        public required Border Target { get; init; }
        public required TranslateTransform Transform { get; init; }
        public double StartX { get; set; }
        public double StartY { get; set; }
        public long StartTick { get; set; }
    }

    private const double SlideDurationMs = 210.0;

    private readonly Dictionary<string, SlideAnimState> _slideAnims = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _animTimer;

    private Point _dragStartPoint;
    private Point _grabOffset;
    private InstanceCardViewModel? _pendingDragCard;
    private Border? _pendingDragBorder;

    private bool _isDragging;
    private bool _didReorder;
    private bool _swapInProgress;
    private InstanceCardViewModel? _draggingCard;

    public HomeInstancesView()
    {
        InitializeComponent();

        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick += OnAnimTimerTick;

        AddHandler(PointerPressedEvent, OnCardPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnCardPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnCardPointerReleased, RoutingStrategies.Tunnel);
        PointerCaptureLost += OnPointerCaptureLost;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _animTimer.Stop();
        _slideAnims.Clear();
        _pendingDragCard = null;
        _pendingDragBorder = null;
        _draggingCard = null;
    }

    private void OnCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_isDragging) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var cardBorder = FindCardBorder(e.Source as Visual);
        if (cardBorder?.DataContext is InstanceCardViewModel card)
        {
            _dragStartPoint = e.GetPosition(this);
            _grabOffset = e.GetPosition(cardBorder);
            _pendingDragCard = card;
            _pendingDragBorder = cardBorder;
        }
        else
        {
            _pendingDragCard = null;
            _pendingDragBorder = null;
        }
    }

    private void OnCardPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(this);

        if (!_isDragging)
        {
            if (_pendingDragCard is null || _pendingDragBorder is null)
                return;

            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _pendingDragCard = null;
                _pendingDragBorder = null;
                return;
            }

            var dx = pos.X - _dragStartPoint.X;
            var dy = pos.Y - _dragStartPoint.Y;
            if ((dx * dx + dy * dy) < 64.0) // 8px drag threshold preserves clicks on inner buttons
                return;

            StartLiveDrag(e, pos);
            return;
        }

        e.Handled = true;
        UpdateGhostPosition(pos);
        TrySwapUnderCursor(pos);
    }

    private async void OnCardPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _pendingDragCard = null;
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
        var card = _pendingDragCard!;
        var sourceBorder = _pendingDragBorder!;
        _pendingDragCard = null;
        _pendingDragBorder = null;

        _isDragging = true;
        _didReorder = false;
        _swapInProgress = false;
        _draggingCard = card;

        // Populate lightweight native XAML ghost card (crash-proof, sharp HiDPI)
        DragGhostIcon.IconSource = card.IconBitmap;
        DragGhostIcon.LoaderSource = card.LoaderEmblem;
        DragGhostTitle.Text = card.Name;
        DragGhostMeta.Text = card.CompactMeta;

        var ghostWidth = Math.Clamp(sourceBorder.Bounds.Width, 240, 420);
        DragGhostHost.Width = ghostWidth;
        DragGhostHost.Height = double.NaN;
        DragGhostHost.IsVisible = true;
        _grabOffset = new Point(Math.Min(_grabOffset.X, ghostWidth * 0.65), Math.Min(_grabOffset.Y, 36));
        UpdateGhostPosition(pos);

        sourceBorder.Opacity = 0.22;

        try { e.Pointer.Capture(this); } catch { /* ignore */ }
        e.Handled = true;
    }

    private void UpdateGhostPosition(Point cursorInView)
    {
        Canvas.SetLeft(DragGhostHost, cursorInView.X - _grabOffset.X);
        Canvas.SetTop(DragGhostHost, cursorInView.Y - _grabOffset.Y);
    }

    private void TrySwapUnderCursor(Point cursorInView)
    {
        if (_swapInProgress || _draggingCard is null || DataContext is not HomeInstancesViewModel vm)
            return;

        var itemsControl = GetActiveItemsControl();
        var panel = itemsControl?.ItemsPanelRoot;
        if (itemsControl is null || panel is null)
            return;

        // Convert cursor into ItemsPanel layout coordinates.
        var cursorInPanel = this.TranslatePoint(cursorInView, panel);
        if (cursorInPanel is null)
            return;

        InstanceCardViewModel? hoveredTarget = null;
        foreach (var child in panel.Children)
        {
            if (child is not Control container) continue;
            if (container.DataContext is not InstanceCardViewModel candidate) continue;
            if (candidate.Id == _draggingCard.Id) continue;

            if (container.Bounds.Contains(cursorInPanel.Value))
            {
                hoveredTarget = candidate;
                break;
            }
        }

        if (hoveredTarget is null)
            return;

        // Record current layout positions for FLIP animation.
        var beforePositions = new Dictionary<string, Point>(StringComparer.Ordinal);
        foreach (var child in panel.Children)
        {
            if (child is Control container && container.DataContext is InstanceCardViewModel item)
            {
                var pos = container.Bounds.Position;
                if (_slideAnims.TryGetValue(item.Id, out var active))
                    pos = new Point(pos.X + active.Transform.X, pos.Y + active.Transform.Y);
                beforePositions[item.Id] = pos;
            }
        }

        _swapInProgress = true;
        if (!vm.MoveInstanceLive(_draggingCard.Id, hoveredTarget.Id))
        {
            _swapInProgress = false;
            return;
        }

        _didReorder = true;
        var draggedId = _draggingCard.Id;

        // FLIP Step 2 & 3 (LAST, INVERT & PLAY): run safely right after Avalonia completes its layout pass
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                var activePanel = GetActiveItemsControl()?.ItemsPanelRoot;
                if (activePanel is null)
                    return;

                var now = Stopwatch.GetTimestamp();
                foreach (var child in activePanel.Children)
                {
                    if (child is not Control container || container.DataContext is not InstanceCardViewModel item)
                        continue;

                    var cardBorder = FindInnerCardBorder(container);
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
            Target = target,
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
            // Smooth CubicEaseOut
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
        var draggedId = _draggingCard?.Id;
        var shouldCommit = _didReorder;

        _isDragging = false;
        _didReorder = false;
        _swapInProgress = false;
        _draggingCard = null;

        DragGhostHost.IsVisible = false;

        // Restore full opacity on all cards
        var itemsControl = GetActiveItemsControl();
        if (itemsControl?.ItemsPanelRoot is { } panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is Control container && FindInnerCardBorder(container) is { } border)
                    border.Opacity = 1.0;
            }
        }

        if (shouldCommit && !string.IsNullOrWhiteSpace(draggedId) && DataContext is HomeInstancesViewModel vm)
            await vm.CommitLiveReorderAsync();
    }

    private ItemsControl? GetActiveItemsControl()
    {
        if (CompactGridItemsControl.IsVisible) return CompactGridItemsControl;
        if (LargeGridItemsControl.IsVisible) return LargeGridItemsControl;
        if (ListItemsControl.IsVisible) return ListItemsControl;
        return null;
    }

    private static Border? FindInnerCardBorder(Control container)
    {
        if (container is Border b && b.Classes.Contains("item-card"))
            return b;

        return container.GetVisualDescendants()
            .OfType<Border>()
            .FirstOrDefault(x => x.Classes.Contains("item-card"));
    }

    private static Border? FindCardBorder(Visual? visual)
    {
        var current = visual;
        while (current is not null)
        {
            if (current is Border b &&
                b.Classes.Contains("item-card") &&
                b.DataContext is InstanceCardViewModel)
                return b;

            current = current.GetVisualParent();
        }

        return null;
    }
}
