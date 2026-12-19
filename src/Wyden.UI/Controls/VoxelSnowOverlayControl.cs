using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Wyden.UI.Controls;

/// <summary>
/// Ultra-lightweight voxel snow ambient overlay (18 2x2px squares at 10-15% opacity via DrawingContext).
/// Non-interactive and automatically paused when minimized, unfocused, or while Minecraft is running.
/// </summary>
public sealed class VoxelSnowOverlayControl : Control
{
    private struct Flake
    {
        public double X;
        public double Y;
        public double SpeedY;
        public double DriftPhase;
        public double DriftAmp;
        public byte Alpha;
        public bool IsIceTint;
    }

    private const int FlakeCount = 18;

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<VoxelSnowOverlayControl, bool>(nameof(IsActive));

    public static readonly StyledProperty<bool> IsPausedProperty =
        AvaloniaProperty.Register<VoxelSnowOverlayControl, bool>(nameof(IsPaused));

    private readonly DispatcherTimer _timer;
    private readonly Flake[] _flakes = new Flake[FlakeCount];
    private readonly SolidColorBrush _snowLight = new(Color.FromArgb(0x24, 0xF2, 0xF4, 0xF7));
    private readonly SolidColorBrush _snowIce = new(Color.FromArgb(0x22, 0x38, 0xBD, 0xF8));
    private readonly SolidColorBrush _snowFaint = new(Color.FromArgb(0x18, 0xF2, 0xF4, 0xF7));
    private bool _initialized;
    private double _elapsed;

    public VoxelSnowOverlayControl()
    {
        IsHitTestVisible = false;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(36), DispatcherPriority.Background, OnTick);
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public bool IsPaused
    {
        get => GetValue(IsPausedProperty);
        set => SetValue(IsPausedProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsActiveProperty || change.Property == IsPausedProperty || change.Property == IsVisibleProperty)
        {
            UpdateTimer();
            InvalidateVisual();
        }
    }

    private void UpdateTimer()
    {
        if (IsVisible && IsActive && !IsPaused)
        {
            if (!_timer.IsEnabled)
                _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void EnsureFlakesInitialized(double width, double height)
    {
        if (_initialized || width <= 0 || height <= 0)
            return;

        _initialized = true;
        var rng = new Random(20261220);
        for (var i = 0; i < FlakeCount; i++)
        {
            _flakes[i] = new Flake
            {
                X = rng.NextDouble() * width,
                Y = rng.NextDouble() * height,
                SpeedY = 10.0 + rng.NextDouble() * 14.0,
                DriftPhase = rng.NextDouble() * Math.PI * 2.0,
                DriftAmp = 0.12 + rng.NextDouble() * 0.22,
                Alpha = (byte)(i % 3),
                IsIceTint = i % 4 == 0
            };
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsVisible || !IsActive || IsPaused)
        {
            _timer.Stop();
            return;
        }

        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0)
            return;

        EnsureFlakesInitialized(w, h);
        const double dt = 0.036;
        _elapsed += dt;

        for (var i = 0; i < FlakeCount; i++)
        {
            ref var f = ref _flakes[i];
            f.Y += f.SpeedY * dt;
            f.X += Math.Sin(_elapsed * 1.1 + f.DriftPhase) * f.DriftAmp;

            if (f.Y > h + 4)
            {
                f.Y = -3;
                f.X = (f.X + w * 0.37) % w;
            }
            if (f.X < -3) f.X = w + 2;
            else if (f.X > w + 3) f.X = -2;
        }

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (!IsActive || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        EnsureFlakesInitialized(Bounds.Width, Bounds.Height);

        for (var i = 0; i < FlakeCount; i++)
        {
            ref readonly var f = ref _flakes[i];
            var brush = f.IsIceTint
                ? _snowIce
                : f.Alpha == 0 ? _snowLight : _snowFaint;

            context.FillRectangle(brush, new Rect(Math.Round(f.X), Math.Round(f.Y), 2, 2));
        }
    }
}
