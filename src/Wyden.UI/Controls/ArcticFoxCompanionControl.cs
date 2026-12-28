using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Wyden.Core.Models;

namespace Wyden.UI.Controls;

public sealed class ArcticFoxCompanionControl : Control
{
    private enum IdlePose
    {
        Curled,
        SittingAlert,
        WinterPaw
    }

    private static readonly IImmutableBrush BrushWhite = new SolidColorBrush(Color.FromRgb(0xF6, 0xF8, 0xFC)).ToImmutable();
    private static readonly IImmutableBrush BrushOffWhite = new SolidColorBrush(Color.FromRgb(0xE6, 0xEB, 0xF3)).ToImmutable();
    private static readonly IImmutableBrush BrushLightGray = new SolidColorBrush(Color.FromRgb(0xC4, 0xCE, 0xDC)).ToImmutable();
    private static readonly IImmutableBrush BrushSteel = new SolidColorBrush(Color.FromRgb(0x7E, 0x8A, 0x9E)).ToImmutable();
    private static readonly IImmutableBrush BrushDarkSlate = new SolidColorBrush(Color.FromRgb(0x3D, 0x45, 0x56)).ToImmutable();
    private static readonly IImmutableBrush BrushDarkInk = new SolidColorBrush(Color.FromRgb(0x20, 0x25, 0x30)).ToImmutable();
    private static readonly IImmutableBrush BrushIceCyan = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)).ToImmutable();
    private static readonly IImmutableBrush BrushAlertCutout = new SolidColorBrush(Color.FromRgb(0x11, 0x13, 0x17)).ToImmutable();
    private static readonly IImmutableBrush BrushDefaultAccent = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)).ToImmutable();

    private static readonly Pen EyelidPen = new(BrushDarkInk, 1.35, lineCap: PenLineCap.Round);
    private static readonly Pen AlertStrokePen = new(BrushAlertCutout, 1.5, lineCap: PenLineCap.Square);
    private static readonly Pen SnowflakeMainPen = new(BrushIceCyan, 1.15, lineCap: PenLineCap.Square);
    private static readonly Pen SnowflakeBranchPen = new(BrushIceCyan, 0.95, lineCap: PenLineCap.Square);

    private static readonly TimeSpan ActiveTickInterval = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan IdleTickInterval = TimeSpan.FromMilliseconds(110);

    public static readonly StyledProperty<CompanionState> StateProperty =
        AvaloniaProperty.Register<ArcticFoxCompanionControl, CompanionState>(nameof(State), CompanionState.Idle);

    public static readonly StyledProperty<SeasonMode> SeasonProperty =
        AvaloniaProperty.Register<ArcticFoxCompanionControl, SeasonMode>(nameof(Season), SeasonMode.None);

    public static readonly StyledProperty<bool> IsPausedProperty =
        AvaloniaProperty.Register<ArcticFoxCompanionControl, bool>(nameof(IsPaused));

    public static readonly StyledProperty<bool> EnableAnimationsProperty =
        AvaloniaProperty.Register<ArcticFoxCompanionControl, bool>(nameof(EnableAnimations), true);

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<ArcticFoxCompanionControl, IBrush?>(nameof(AccentBrush));

    public static readonly StyledProperty<ICommand?> CrashClickCommandProperty =
        AvaloniaProperty.Register<ArcticFoxCompanionControl, ICommand?>(nameof(CrashClickCommand));

    private readonly DispatcherTimer _animTimer;
    private double _timeSec;
    private IdlePose _idlePose = IdlePose.Curled;
    private double _clickTimeSec = -10.0;
    private double _blinkUntilSec;
    private double _nextBlinkSec = 4.0;

    static ArcticFoxCompanionControl()
    {
        AffectsRender<ArcticFoxCompanionControl>(StateProperty, SeasonProperty, AccentBrushProperty);
    }

    public ArcticFoxCompanionControl()
    {
        Width = 120;
        Height = 116;
        ClipToBounds = false;
        Cursor = new Cursor(StandardCursorType.Hand);
        _animTimer = new DispatcherTimer(IdleTickInterval, DispatcherPriority.Background, OnAnimTick);
    }

    public CompanionState State
    {
        get => GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public SeasonMode Season
    {
        get => GetValue(SeasonProperty);
        set => SetValue(SeasonProperty, value);
    }

    public bool IsPaused
    {
        get => GetValue(IsPausedProperty);
        set => SetValue(IsPausedProperty, value);
    }

    public bool EnableAnimations
    {
        get => GetValue(EnableAnimationsProperty);
        set => SetValue(EnableAnimationsProperty, value);
    }

    public IBrush? AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public ICommand? CrashClickCommand
    {
        get => GetValue(CrashClickCommandProperty);
        set => SetValue(CrashClickCommandProperty, value);
    }

    private bool _isAttached;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        UpdateTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        base.OnDetachedFromVisualTree(e);
        _animTimer.Stop();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SeasonProperty && Season != SeasonMode.Winter && _idlePose == IdlePose.WinterPaw)
            _idlePose = IdlePose.Curled;

        if (change.Property == StateProperty ||
            change.Property == IsPausedProperty ||
            change.Property == EnableAnimationsProperty ||
            change.Property == IsVisibleProperty ||
            change.Property == SeasonProperty)
        {
            UpdateTimerState();
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        e.Handled = true;

        if (State == CompanionState.Crashed)
        {
            if (CrashClickCommand?.CanExecute(null) == true)
                CrashClickCommand.Execute(null);
            return;
        }

        if (State == CompanionState.Idle)
        {
            _idlePose = Season == SeasonMode.Winter
                ? _idlePose switch
                {
                    IdlePose.Curled => IdlePose.SittingAlert,
                    IdlePose.SittingAlert => IdlePose.WinterPaw,
                    _ => IdlePose.Curled
                }
                : _idlePose == IdlePose.Curled ? IdlePose.SittingAlert : IdlePose.Curled;
        }

        _clickTimeSec = _timeSec;
        UpdateTimerState();
        InvalidateVisual();
    }

    private bool IsFastPhaseActive()
    {
        var clickElapsed = _timeSec - _clickTimeSec;
        return (clickElapsed is >= 0.0 and < 0.35)
            || (_timeSec < _blinkUntilSec)
            || State == CompanionState.Downloading;
    }

    private void UpdateTimerState()
    {
        var hasClickAnim = (_timeSec - _clickTimeSec) is >= 0.0 and < 0.35;
        var shouldRun =
            _isAttached &&
            IsVisible &&
            !IsPaused &&
            EnableAnimations &&
            State != CompanionState.Running &&
            (!Program.IsSoftwareRenderActive || hasClickAnim || State == CompanionState.Downloading);

        if (shouldRun)
        {
            var desired = IsFastPhaseActive() ? ActiveTickInterval : IdleTickInterval;
            if (_animTimer.Interval != desired)
                _animTimer.Interval = desired;
            if (!_animTimer.IsEnabled)
                _animTimer.Start();
        }
        else
        {
            _animTimer.Stop();
        }
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        if (!IsVisible || IsPaused || !EnableAnimations || State == CompanionState.Running)
        {
            _animTimer.Stop();
            return;
        }

        _timeSec += _animTimer.Interval.TotalSeconds;

        if (_timeSec >= _nextBlinkSec)
        {
            _blinkUntilSec = _timeSec + 0.13;
            _nextBlinkSec = _timeSec + 3.9 + ((int)(_timeSec * 13) % 3) * 1.15;
        }

        if (Program.IsSoftwareRenderActive && !IsFastPhaseActive())
        {
            _animTimer.Stop();
            InvalidateVisual();
            return;
        }

        var desired = IsFastPhaseActive() ? ActiveTickInterval : IdleTickInterval;
        if (_animTimer.Interval != desired)
            _animTimer.Interval = desired;

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        var s = Math.Min(Bounds.Width / ArcticFoxGeometry.LogicalWidth, Bounds.Height / ArcticFoxGeometry.LogicalHeight);
        var ox = (Bounds.Width - ArcticFoxGeometry.LogicalWidth * s) * 0.5;
        var oy = Bounds.Height - ArcticFoxGeometry.LogicalHeight * s;

        var accent = AccentBrush ?? BrushDefaultAccent;
        var isWinter = Season == SeasonMode.Winter;
        var isBlinking = EnableAnimations && _timeSec < _blinkUntilSec;

        // Smooth elastic click settle anchored on the divider line (zero distortion)
        var clickElapsed = _timeSec - _clickTimeSec;
        var clickWave = EnableAnimations && clickElapsed is >= 0.0 and < 0.32
            ? Math.Exp(-clickElapsed * 10.0) * Math.Sin(clickElapsed * 22.0)
            : 0.0;

        // Gentle breathing anchored at y = DividerY so paws stay locked onto the 1px divider
        var breathAmp = State switch
        {
            CompanionState.Running => 0.0,
            CompanionState.Downloading => 0.018,
            CompanionState.Crashed => 0.010,
            _ => 0.015
        };
        var breathFreq = State == CompanionState.Downloading ? 2.6 : 1.45;
        var breath = EnableAnimations ? Math.Sin(_timeSec * breathFreq) * breathAmp : 0.0;

        var scaleX = 1.0 + clickWave * 0.055;
        var scaleY = 1.0 + breath - clickWave * 0.055;

        // alert lean during active downloads
        var tiltRad = EnableAnimations && State == CompanionState.Downloading
            ? Math.Sin(_timeSec * 1.9) * (1.1 * Math.PI / 180.0)
            : 0.0;

        var baseTransform = Matrix.CreateScale(s, s) * Matrix.CreateTranslation(ox, oy);
        var animPivot = Matrix.CreateTranslation(-50.0, -ArcticFoxGeometry.DividerY)
                        * Matrix.CreateScale(scaleX, scaleY)
                        * Matrix.CreateRotation(tiltRad)
                        * Matrix.CreateTranslation(50.0, ArcticFoxGeometry.DividerY);

        using (context.PushTransform(animPivot * baseTransform))
        {
            switch (State)
            {
                case CompanionState.Downloading:
                    DrawFacets(context, ArcticFoxGeometry.Alert, accent, isBlinking);
                    if (isBlinking)
                        context.DrawLine(EyelidPen, new Point(62.8, 28.8), new Point(67.2, 28.5));
                    if (isWinter)
                    {
                        DrawWinterHat(context, ArcticFoxGeometry.AlertHat, accent);
                        DrawFacets(context, ArcticFoxGeometry.AlertNearEar, accent, false);
                    }
                    break;

                case CompanionState.Running:
                    DrawFacets(context, ArcticFoxGeometry.Running, accent, false);
                    if (isWinter)
                    {
                        DrawWinterHat(context, ArcticFoxGeometry.RunningHat, accent);
                        DrawFacets(context, ArcticFoxGeometry.RunningNearEar, accent, false);
                    }
                    break;

                case CompanionState.Crashed:
                    DrawFacets(context, ArcticFoxGeometry.Crashed, accent, false);
                    if (isWinter)
                        DrawWinterHat(context, ArcticFoxGeometry.CrashedHat, accent);
                    break;

                default:
                    RenderIdle(context, accent, isWinter, isBlinking);
                    break;
            }
        }

        // Floating independent indicators (crashed . badge and winter snowflake) in logical space
        using (context.PushTransform(baseTransform))
        {
            if (State == CompanionState.Crashed)
            {
                var bob = EnableAnimations ? Math.Sin(_timeSec * 3.0) * 1.15 : 0.0;
                using (context.PushTransform(Matrix.CreateTranslation(0, bob)))
                {
                    DrawFacets(context, ArcticFoxGeometry.CrashedAlertBadge, accent, false);
                    context.DrawLine(AlertStrokePen, new Point(73.5, 13.8), new Point(73.5, 17.5));
                    context.FillRectangle(BrushAlertCutout, new Rect(72.7, 18.4, 1.6, 1.3));
                }
            }
            else if (isWinter && State is CompanionState.Idle or CompanionState.Downloading)
            {
                var (sfX, sfY) = State == CompanionState.Idle
                    ? _idlePose switch
                    {
                        IdlePose.Curled => (83.0, 23.0),
                        IdlePose.WinterPaw => (77.5, 22.0),
                        _ => (83.5, 20.0)
                    }
                    : (83.5, 20.0);

                var sfBob = EnableAnimations ? Math.Sin(_timeSec * 1.6) * 1.3 : 0.0;
                var sfRot = EnableAnimations ? _timeSec * 14.0 : 0.0;
                DrawSnowflake(context, sfX, sfY + sfBob, 6.2, sfRot);
            }
        }
    }

    private void RenderIdle(DrawingContext ctx, IBrush accent, bool isWinter, bool isBlinking)
    {
        switch (_idlePose)
        {
            case IdlePose.SittingAlert:
                DrawFacets(ctx, ArcticFoxGeometry.Alert, accent, isBlinking);
                if (isBlinking)
                    ctx.DrawLine(EyelidPen, new Point(62.8, 28.8), new Point(67.2, 28.5));
                if (isWinter)
                {
                    DrawWinterHat(ctx, ArcticFoxGeometry.AlertHat, accent);
                    DrawFacets(ctx, ArcticFoxGeometry.AlertNearEar, accent, false);
                }
                break;

            case IdlePose.WinterPaw when isWinter:
                DrawFacets(ctx, ArcticFoxGeometry.WinterPaw, accent, isBlinking);
                if (isBlinking)
                    ctx.DrawLine(EyelidPen, new Point(58.9, 26.6), new Point(62.9, 26.4));
                break;

            default:
                DrawFacets(ctx, ArcticFoxGeometry.Curled, accent, false);
                if (isWinter)
                {
                    DrawWinterHat(ctx, ArcticFoxGeometry.CurledHat, accent);
                    DrawFacets(ctx, ArcticFoxGeometry.CurledNearEar, accent, false);
                }
                break;
        }
    }

    private static void DrawFacets(DrawingContext ctx, FoxFacet[] facets, IBrush accent, bool hideEye)
    {
        foreach (var facet in facets)
        {
            if (hideEye && facet.IsEye)
                continue;

            var brush = facet.Tone switch
            {
                FoxTone.White => BrushWhite,
                FoxTone.OffWhite => BrushOffWhite,
                FoxTone.LightGray => BrushLightGray,
                FoxTone.Steel => BrushSteel,
                FoxTone.DarkInk => BrushDarkInk,
                FoxTone.Accent => accent,
                FoxTone.IceCyan => BrushIceCyan,
                _ => BrushOffWhite
            };

            ctx.DrawGeometry(brush, null, facet.Geometry);
        }
    }

    private static void DrawWinterHat(DrawingContext ctx, FoxHatPlacement p, IBrush accent)
    {
        var rad = p.RotationDeg * Math.PI / 180.0;
        var m = Matrix.CreateScale(p.FlipX ? -p.Scale : p.Scale, p.Scale)
                * Matrix.CreateRotation(rad)
                * Matrix.CreateTranslation(p.AnchorX, p.AnchorY);

        using (ctx.PushTransform(m))
        {
            DrawFacets(ctx, ArcticFoxGeometry.WinterHat, accent, false);
        }
    }

    private static void DrawSnowflake(DrawingContext ctx, double cx, double cy, double r, double angleDeg)
    {
        var rad0 = angleDeg * Math.PI / 180.0;
        var cs = r * 0.24;
        ctx.FillRectangle(BrushIceCyan, new Rect(cx - cs, cy - cs, cs * 2.0, cs * 2.0));

        for (var k = 0; k < 6; k++)
        {
            var a = rad0 + k * Math.PI / 3.0;
            var ca = Math.Cos(a);
            var sa = Math.Sin(a);
            ctx.DrawLine(SnowflakeMainPen, new Point(cx, cy), new Point(cx + ca * r, cy + sa * r));

            var bx = cx + ca * r * 0.56;
            var by = cy + sa * r * 0.56;
            for (var side = -1; side <= 1; side += 2)
            {
                var ba = a + side * 0.65;
                ctx.DrawLine(SnowflakeBranchPen,
                    new Point(bx, by),
                    new Point(bx + Math.Cos(ba) * r * 0.34, by + Math.Sin(ba) * r * 0.34));
            }
        }

        // dark slate motes matching the winter reference
        ctx.FillRectangle(BrushDarkSlate, new Rect(cx - r * 1.45 - 0.8, cy - r * 0.85 - 0.8, 1.6, 1.6));
        ctx.FillRectangle(BrushDarkSlate, new Rect(cx + r * 1.35 - 0.8, cy - r * 0.45 - 0.8, 1.6, 1.6));
        ctx.FillRectangle(BrushDarkSlate, new Rect(cx + r * 1.10 - 0.8, cy + r * 1.15 - 0.8, 1.6, 1.6));
    }
}
