using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.Threading;

namespace Wyden.UI.Controls;

/// <summary>
/// Interactive 3D W/D/N logo cube rendered directly via Avalonia DrawingContext.
/// Runs zero timers at rest; supports drag-rotation with inertia, smooth return to
/// canonical isometric view, Shift+click / 5-click wireframe easter egg, and IsBusy spin.
/// </summary>
public sealed class InteractiveLogoCubeControl : Control, ICustomHitTest
{
    private const double HitPadding = 2.0;

    private static readonly float IsoPitchRad = MathF.Atan(MathF.Sin(MathF.PI / 4f));
    private static readonly float IsoYawRad = -MathF.PI / 4f;

    private static readonly Quaternion CanonicalRotation = Quaternion.Normalize(
        Quaternion.Concatenate(
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, IsoYawRad),
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, IsoPitchRad)));

    private static readonly Quaternion HoverOffsetRotation = Quaternion.Normalize(
        Quaternion.Concatenate(
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.085f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.045f)));

    private static readonly Vector3 LightDirection = Vector3.Normalize(new Vector3(-0.42f, 0.74f, 0.52f));

    private static readonly Vector3[] CubeVertices =
    [
        new(-1f, -1f, -1f), // 0
        new( 1f, -1f, -1f), // 1
        new( 1f,  1f, -1f), // 2
        new(-1f,  1f, -1f), // 3
        new(-1f, -1f,  1f), // 4
        new( 1f, -1f,  1f), // 5
        new( 1f,  1f,  1f), // 6
        new(-1f,  1f,  1f), // 7
    ];

    private static readonly (int A, int B)[] CubeEdges =
    [
        (0, 1), (1, 2), (2, 3), (3, 0),
        (4, 5), (5, 6), (6, 7), (7, 4),
        (0, 4), (1, 5), (2, 6), (3, 7)
    ];

    private enum FaceKind { LeftW, RightD, TopN, BackDark }

    private sealed record CubeFace(
        FaceKind Kind,
        int[] Indices,
        Vector3 Normal,
        Vector3 Origin,
        Vector3 AxisU,
        Vector3 AxisV);

    // Local face frames map normalized (u, v) in [0, 1] x [0, 1] directly onto each cube face
    private static readonly CubeFace[] CubeFaces =
    [
        // Front-left (+Z): W face. u: left(-X)->spine(+X), v: top(+Y)->bottom(-Y)
        new(FaceKind.LeftW, [4, 5, 6, 7], new(0, 0, 1), new(-1, 1, 1), new(2, 0, 0), new(0, -2, 0)),
        // Front-right (+X): D face. u: spine(+Z)->right(-Z), v: top(+Y)->bottom(-Y)
        new(FaceKind.RightD, [5, 1, 2, 6], new(1, 0, 0), new(1, 1, 1), new(0, 0, -2), new(0, -2, 0)),
        // Top (+Y): N face. s: (+1,+1,+1)->(+1,+1,-1), r: (+1,+1,+1)->(-1,+1,+1)
        new(FaceKind.TopN, [7, 6, 2, 3], new(0, 1, 0), new(1, 1, 1), new(0, 0, -2), new(-2, 0, 0)),
        // Rear faces (visible while dragging the cube 360°)
        new(FaceKind.BackDark, [1, 0, 3, 2], new(0, 0, -1), new(1, 1, -1), new(-2, 0, 0), new(0, -2, 0)),
        new(FaceKind.BackDark, [0, 4, 7, 3], new(-1, 0, 0), new(-1, 1, -1), new(0, 0, 2), new(0, -2, 0)),
        new(FaceKind.BackDark, [0, 1, 5, 4], new(0, -1, 0), new(-1, -1, -1), new(2, 0, 0), new(0, 0, 2)),
    ];

    // Normalized (u, v) in [0, 1] letter polygons matching our Wyden cube logo
    private static readonly Vector2[] LetterW =
    [
        new(0.06f, 0.06f), new(0.28f, 0.06f), new(0.28f, 0.59f),
        new(0.50f, 0.37f), new(0.72f, 0.59f), new(0.72f, 0.06f),
        new(0.94f, 0.06f), new(0.94f, 0.94f), new(0.72f, 0.94f),
        new(0.50f, 0.67f), new(0.28f, 0.94f), new(0.06f, 0.94f),
    ];

    private static readonly Vector2[] LetterDOuter =
    [
        new(0.06f, 0.06f), new(0.70f, 0.06f), new(0.94f, 0.30f),
        new(0.94f, 0.76f), new(0.76f, 0.94f), new(0.06f, 0.94f),
    ];

    private static readonly Vector2[] LetterDInner =
    [
        new(0.28f, 0.25f), new(0.59f, 0.25f), new(0.72f, 0.38f),
        new(0.72f, 0.64f), new(0.62f, 0.75f), new(0.28f, 0.75f),
    ];

    private static readonly Vector2[] LetterN =
    [
        new(0.06f, 0.06f), new(0.28f, 0.06f), new(0.28f, 0.68f),
        new(0.72f, 0.06f), new(0.94f, 0.06f), new(0.94f, 0.94f),
        new(0.72f, 0.94f), new(0.72f, 0.32f), new(0.28f, 0.94f),
        new(0.06f, 0.94f),
    ];

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<InteractiveLogoCubeControl, double>(nameof(Size), 26.0);

    public static readonly StyledProperty<bool> IsBusyProperty =
        AvaloniaProperty.Register<InteractiveLogoCubeControl, bool>(nameof(IsBusy));

    public static readonly StyledProperty<bool> IsAmbientPausedProperty =
        AvaloniaProperty.Register<InteractiveLogoCubeControl, bool>(nameof(IsAmbientPaused));

    public static readonly StyledProperty<bool> EnableAnimationsProperty =
        AvaloniaProperty.Register<InteractiveLogoCubeControl, bool>(nameof(EnableAnimations), true);

    public static readonly StyledProperty<IBrush?> PrimaryBrushProperty =
        AvaloniaProperty.Register<InteractiveLogoCubeControl, IBrush?>(nameof(PrimaryBrush));

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<InteractiveLogoCubeControl, IBrush?>(nameof(AccentBrush));

    public static readonly StyledProperty<IBrush?> SecondaryBrushProperty =
        AvaloniaProperty.Register<InteractiveLogoCubeControl, IBrush?>(nameof(SecondaryBrush));

    private readonly DispatcherTimer _timer;
    private Quaternion _rotation = CanonicalRotation;
    private float _velYaw;
    private float _velPitch;
    private bool _isHovered;
    private bool _isDragging;
    private bool _didDragMove;
    private bool _isReturning;
    private bool _isWireframe;
    private Point _lastPointerPos;
    private Point _pressStartPos;
    private int _rapidClickCount;
    private DateTime _lastClickUtc = DateTime.MinValue;
    private float _busyPhase;

    static InteractiveLogoCubeControl()
    {
        AffectsMeasure<InteractiveLogoCubeControl>(SizeProperty);
        AffectsRender<InteractiveLogoCubeControl>(SizeProperty, PrimaryBrushProperty, AccentBrushProperty, SecondaryBrushProperty);
    }

    public InteractiveLogoCubeControl()
    {
        ClipToBounds = false;
        Cursor = new Cursor(StandardCursorType.Hand);
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnAnimationTick);
    }

    public double Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public bool IsBusy
    {
        get => GetValue(IsBusyProperty);
        set => SetValue(IsBusyProperty, value);
    }

    public bool IsAmbientPaused
    {
        get => GetValue(IsAmbientPausedProperty);
        set => SetValue(IsAmbientPausedProperty, value);
    }

    public bool EnableAnimations
    {
        get => GetValue(EnableAnimationsProperty);
        set => SetValue(EnableAnimationsProperty, value);
    }

    public IBrush? PrimaryBrush
    {
        get => GetValue(PrimaryBrushProperty);
        set => SetValue(PrimaryBrushProperty, value);
    }

    public IBrush? AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public IBrush? SecondaryBrush
    {
        get => GetValue(SecondaryBrushProperty);
        set => SetValue(SecondaryBrushProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsBusyProperty ||
            change.Property == IsAmbientPausedProperty ||
            change.Property == EnableAnimationsProperty)
        {
            if (IsBusy && EnableAnimations && !IsAmbientPaused)
            {
                _isReturning = false;
                EnsureTimerRunning();
            }
            else if (!IsBusy && !_isDragging && !_isWireframe)
            {
                _isReturning = true;
                if (!IsAmbientPaused)
                    EnsureTimerRunning();
                else
                    SnapToRestAndStop();
            }
            else if (IsAmbientPaused && !_isDragging)
            {
                _timer.Stop();
            }
            else if (!IsAmbientPaused && (_isWireframe || _isReturning || (IsBusy && EnableAnimations)))
            {
                EnsureTimerRunning();
            }
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
    }

    public bool HitTest(Point point) =>
        point.X >= 0 && point.Y >= 0 && point.X <= Bounds.Width && point.Y <= Bounds.Height;

    protected override Size MeasureOverride(Size availableSize)
    {
        var s = Size + HitPadding * 2.0;
        return new Size(s, s);
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        if (_isHovered)
            return;

        _isHovered = true;
        if (EnableAnimations && !_isDragging && !_isWireframe && !IsBusy)
        {
            _isReturning = true;
            EnsureTimerRunning();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (!_isHovered)
            return;

        _isHovered = false;
        if (EnableAnimations && !_isDragging && !_isWireframe && !IsBusy)
        {
            _isReturning = true;
            EnsureTimerRunning();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        // Prevent custom TitleBar BeginMoveDrag from stealing pointer input
        e.Handled = true;

        var pos = e.GetPosition(this);
        _pressStartPos = pos;
        _lastPointerPos = pos;
        _didDragMove = false;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            ToggleWireframeMode();
            return;
        }

        _isDragging = true;
        _isReturning = false;
        _velYaw = 0f;
        _velPitch = 0f;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isDragging)
            return;

        e.Handled = true;
        var pos = e.GetPosition(this);
        var dx = (float)(pos.X - _lastPointerPos.X);
        var dy = (float)(pos.Y - _lastPointerPos.Y);
        _lastPointerPos = pos;

        var totalDx = pos.X - _pressStartPos.X;
        var totalDy = pos.Y - _pressStartPos.Y;
        if (!_didDragMove && (totalDx * totalDx + totalDy * totalDy) > 9.0)
            _didDragMove = true;

        if (!_didDragMove)
            return;

        const float sensitivity = 0.032f;
        var dYaw = dx * sensitivity;
        var dPitch = dy * sensitivity;

        ApplyScreenSpaceRotation(dYaw, dPitch);
        _velYaw = _velYaw * 0.45f + dYaw * 0.55f;
        _velPitch = _velPitch * 0.45f + dPitch * 0.55f;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isDragging)
            return;

        e.Handled = true;
        _isDragging = false;
        try { e.Pointer.Capture(null); } catch { /* ignore */ }

        if (!_didDragMove)
        {
            HandleQuickClick();
            return;
        }

        _isReturning = false;
        EnsureTimerRunning();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_isDragging)
        {
            _isDragging = false;
            _isReturning = true;
            EnsureTimerRunning();
        }
    }

    protected override void OnDoubleTapped(TappedEventArgs e)
    {
        base.OnDoubleTapped(e);
        e.Handled = true;
        _isWireframe = false;
        _velYaw = 0f;
        _velPitch = 0f;
        _isReturning = true;
        EnsureTimerRunning();
    }

    private void HandleQuickClick()
    {
        if (_isWireframe)
        {
            _isWireframe = false;
            _rapidClickCount = 0;
            _velYaw = 0f;
            _velPitch = 0f;
            _isReturning = true;
            EnsureTimerRunning();
            return;
        }

        var now = DateTime.UtcNow;
        if ((now - _lastClickUtc).TotalMilliseconds <= 1800)
            _rapidClickCount++;
        else
            _rapidClickCount = 1;
        _lastClickUtc = now;

        if (_rapidClickCount >= 5)
        {
            _rapidClickCount = 0;
            ToggleWireframeMode();
            return;
        }

        // Light tactile impulse on click
        _velYaw = 0.055f;
        _velPitch = -0.025f;
        _isReturning = false;
        EnsureTimerRunning();
    }

    private void ToggleWireframeMode()
    {
        _isWireframe = !_isWireframe;
        _velYaw = 0f;
        _velPitch = 0f;
        _isReturning = !_isWireframe;
        InvalidateVisual();
        if (!IsAmbientPaused)
            EnsureTimerRunning();
    }

    private void ApplyScreenSpaceRotation(float yawRad, float pitchRad)
    {
        var qYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRad);
        var qPitch = Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitchRad);
        var delta = Quaternion.Concatenate(qYaw, qPitch);
        _rotation = Quaternion.Normalize(Quaternion.Concatenate(_rotation, delta));
    }

    private void EnsureTimerRunning()
    {
        if (!_timer.IsEnabled)
            _timer.Start();
    }

    private void SnapToRestAndStop()
    {
        _rotation = CanonicalRotation;
        _velYaw = 0f;
        _velPitch = 0f;
        _isReturning = false;
        _timer.Stop();
        InvalidateVisual();
    }

    private Quaternion GetRestTargetRotation()
    {
        return _isHovered
            ? Quaternion.Normalize(Quaternion.Concatenate(CanonicalRotation, HoverOffsetRotation))
            : CanonicalRotation;
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        if (_isDragging)
            return;

        if (IsAmbientPaused)
        {
            _timer.Stop();
            return;
        }

        if (_isWireframe)
        {
            ApplyScreenSpaceRotation(0.014f, 0.006f);
            InvalidateVisual();
            return;
        }

        if (IsBusy && EnableAnimations && MathF.Abs(_velYaw) < 0.002f && MathF.Abs(_velPitch) < 0.002f)
        {
            _busyPhase += 0.045f;
            var busyYaw = MathF.Sin(_busyPhase) * 0.28f;
            var busyPitch = MathF.Cos(_busyPhase * 0.7f) * 0.12f;
            var offset = Quaternion.Concatenate(
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, busyYaw),
                Quaternion.CreateFromAxisAngle(Vector3.UnitX, busyPitch));
            var targetBusy = Quaternion.Normalize(Quaternion.Concatenate(CanonicalRotation, offset));
            _rotation = Quaternion.Slerp(_rotation, targetBusy, 0.14f);
            InvalidateVisual();
            return;
        }

        var speed = MathF.Sqrt(_velYaw * _velYaw + _velPitch * _velPitch);
        if (!_isReturning && speed > 0.0025f)
        {
            ApplyScreenSpaceRotation(_velYaw, _velPitch);
            _velYaw *= 0.93f;
            _velPitch *= 0.93f;
            InvalidateVisual();
            return;
        }

        _velYaw = 0f;
        _velPitch = 0f;
        _isReturning = true;

        var target = GetRestTargetRotation();
        var dot = MathF.Abs(Quaternion.Dot(_rotation, target));
        if (dot > 0.99992f)
        {
            _rotation = target;
            _isReturning = false;
            _timer.Stop();
            InvalidateVisual();
            return;
        }

        _rotation = Quaternion.Slerp(_rotation, target, 0.16f);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var boundsRect = new Rect(Bounds.Size);
        if (boundsRect.Width <= 0 || boundsRect.Height <= 0)
            return;

        // Paint a stationary transparent hit-test box covering full bounds so
        // rotating cube edges never move out from under the pointer and cause hover/cursor jitter.
        context.FillRectangle(Brushes.Transparent, boundsRect);

        var side = Math.Min(Size, Math.Min(boundsRect.Width, boundsRect.Height));
        if (side <= 0)
            return;

        var cx = boundsRect.Width * 0.5;
        var cy = boundsRect.Height * 0.5;
        var scale = (float)(side * 0.345);

        var primaryColor = ResolveColor(PrimaryBrush, Color.FromRgb(0xF2, 0xF4, 0xF7));
        var accentColor = ResolveColor(AccentBrush, Color.FromRgb(0x25, 0x63, 0xEB));
        var secondaryColor = ResolveColor(SecondaryBrush, Color.FromRgb(0x52, 0x5B, 0x6E));

        if (_isWireframe)
        {
            RenderWireframe(context, cx, cy, scale, accentColor, primaryColor);
            return;
        }

        // Transform vertices once
        Span<Vector3> worldVerts = stackalloc Vector3[8];
        Span<Point> screenVerts = stackalloc Point[8];
        for (var i = 0; i < 8; i++)
        {
            var v = Vector3.Transform(CubeVertices[i], _rotation);
            worldVerts[i] = v;
            screenVerts[i] = ProjectPoint(v, cx, cy, scale);
        }

        // Backface cull & depth sort visible faces (max 3)
        Span<(int FaceIndex, float Depth, float Shade)> visible = stackalloc (int, float, float)[6];
        var visCount = 0;

        for (var i = 0; i < CubeFaces.Length; i++)
        {
            var f = CubeFaces[i];
            var wn = Vector3.Transform(f.Normal, _rotation);
            if (wn.Z <= 0.002f)
                continue;

            var depth = (worldVerts[f.Indices[0]].Z + worldVerts[f.Indices[1]].Z +
                         worldVerts[f.Indices[2]].Z + worldVerts[f.Indices[3]].Z) * 0.25f;
            var ndotl = Math.Clamp(Vector3.Dot(wn, LightDirection), 0f, 1f);
            var shade = 0.78f + 0.26f * ndotl;
            visible[visCount++] = (i, depth, shade);
        }

        // Insertion sort back-to-front (at most 3 items)
        for (var i = 1; i < visCount; i++)
        {
            var key = visible[i];
            var j = i - 1;
            while (j >= 0 && visible[j].Depth > key.Depth)
            {
                visible[j + 1] = visible[j];
                j--;
            }
            visible[j + 1] = key;
        }

        var edgePen = new Pen(new SolidColorBrush(Color.FromRgb(0x0B, 0x0C, 0x0F)), 0.75);

        for (var i = 0; i < visCount; i++)
        {
            var face = CubeFaces[visible[i].FaceIndex];
            var shade = visible[i].Shade;

            // Matte dark onyx face tile
            var baseFaceColor = face.Kind == FaceKind.BackDark
                ? ShadeColor(Color.FromRgb(0x16, 0x19, 0x20), shade)
                : ShadeColor(Color.FromRgb(0x11, 0x14, 0x1B), shade);

            var faceGeom = BuildPolygonGeometry(
                screenVerts[face.Indices[0]],
                screenVerts[face.Indices[1]],
                screenVerts[face.Indices[2]],
                screenVerts[face.Indices[3]]);
            context.DrawGeometry(new SolidColorBrush(baseFaceColor), edgePen, faceGeom);

            // Project crisp 3D glyph directly in face-local coordinates
            switch (face.Kind)
            {
                case FaceKind.LeftW:
                    DrawFacePolygon(context, face, LetterW, ShadeColor(primaryColor, Math.Clamp(shade + 0.08f, 0.85f, 1.05f)), cx, cy, scale);
                    break;

                case FaceKind.RightD:
                    DrawFaceHollowPolygon(context, face, LetterDOuter, LetterDInner, ShadeColor(accentColor, Math.Clamp(shade + 0.06f, 0.82f, 1.08f)), cx, cy, scale);
                    break;

                case FaceKind.TopN:
                    DrawFacePolygon(context, face, LetterN, ShadeColor(secondaryColor, Math.Clamp(shade + 0.14f, 0.90f, 1.15f)), cx, cy, scale);
                    break;

                case FaceKind.BackDark:
                    // Subtle geometric inset square on rear faces so 360° spins look intentional
                    DrawRearFaceInset(context, face, ShadeColor(Color.FromRgb(0x23, 0x28, 0x34), shade), cx, cy, scale);
                    break;
            }
        }
    }

    private void RenderWireframe(DrawingContext context, double cx, double cy, float scale, Color accentColor, Color primaryColor)
    {
        Span<Point> pts = stackalloc Point[8];
        for (var i = 0; i < 8; i++)
        {
            var v = Vector3.Transform(CubeVertices[i], _rotation);
            pts[i] = ProjectPoint(v, cx, cy, scale);
        }

        var wirePen = new Pen(new SolidColorBrush(accentColor), 1.15);
        foreach (var (a, b) in CubeEdges)
            context.DrawLine(wirePen, pts[a], pts[b]);

        // Project front-facing letters as clean wireframe outlines
        var glyphPen = new Pen(new SolidColorBrush(Color.FromArgb(0xB8, accentColor.R, accentColor.G, accentColor.B)), 0.85);
        foreach (var face in CubeFaces)
        {
            var wn = Vector3.Transform(face.Normal, _rotation);
            if (wn.Z <= 0.05f)
                continue;

            if (face.Kind == FaceKind.LeftW)
                DrawFaceWireframe(context, face, LetterW, glyphPen, cx, cy, scale);
            else if (face.Kind == FaceKind.RightD)
                DrawFaceWireframe(context, face, LetterDOuter, glyphPen, cx, cy, scale);
            else if (face.Kind == FaceKind.TopN)
                DrawFaceWireframe(context, face, LetterN, glyphPen, cx, cy, scale);
        }

        // Crisp highlighted vertex squares
        var nodeBrush = new SolidColorBrush(primaryColor);
        var nodeBorder = new Pen(new SolidColorBrush(accentColor), 0.75);
        for (var i = 0; i < 8; i++)
            context.DrawRectangle(nodeBrush, nodeBorder, new Rect(pts[i].X - 1.35, pts[i].Y - 1.35, 2.7, 2.7));
    }

    private void DrawFacePolygon(DrawingContext context, CubeFace face, Vector2[] uvPoints, Color fillColor, double cx, double cy, float scale)
    {
        var geom = new StreamGeometry();
        using (var gctx = geom.Open())
        {
            for (var i = 0; i < uvPoints.Length; i++)
            {
                var p = ProjectFaceUv(face, uvPoints[i].X, uvPoints[i].Y, cx, cy, scale);
                if (i == 0) gctx.BeginFigure(p, isFilled: true);
                else gctx.LineTo(p);
            }
            gctx.EndFigure(isClosed: true);
        }
        context.DrawGeometry(new SolidColorBrush(fillColor), null, geom);
    }

    private void DrawFaceHollowPolygon(DrawingContext context, CubeFace face, Vector2[] outerUv, Vector2[] innerUv, Color fillColor, double cx, double cy, float scale)
    {
        var geom = new StreamGeometry();
        using (var gctx = geom.Open())
        {
            gctx.SetFillRule(FillRule.EvenOdd);
            for (var i = 0; i < outerUv.Length; i++)
            {
                var p = ProjectFaceUv(face, outerUv[i].X, outerUv[i].Y, cx, cy, scale);
                if (i == 0) gctx.BeginFigure(p, isFilled: true);
                else gctx.LineTo(p);
            }
            gctx.EndFigure(isClosed: true);

            for (var i = 0; i < innerUv.Length; i++)
            {
                var p = ProjectFaceUv(face, innerUv[i].X, innerUv[i].Y, cx, cy, scale);
                if (i == 0) gctx.BeginFigure(p, isFilled: true);
                else gctx.LineTo(p);
            }
            gctx.EndFigure(isClosed: true);
        }
        context.DrawGeometry(new SolidColorBrush(fillColor), null, geom);
    }

    private void DrawFaceWireframe(DrawingContext context, CubeFace face, Vector2[] uvPoints, Pen pen, double cx, double cy, float scale)
    {
        var geom = new StreamGeometry();
        using (var gctx = geom.Open())
        {
            for (var i = 0; i < uvPoints.Length; i++)
            {
                var p = ProjectFaceUv(face, uvPoints[i].X, uvPoints[i].Y, cx, cy, scale);
                if (i == 0) gctx.BeginFigure(p, isFilled: false);
                else gctx.LineTo(p);
            }
            gctx.EndFigure(isClosed: true);
        }
        context.DrawGeometry(null, pen, geom);
    }

    private void DrawRearFaceInset(DrawingContext context, CubeFace face, Color strokeColor, double cx, double cy, float scale)
    {
        var p0 = ProjectFaceUv(face, 0.24f, 0.24f, cx, cy, scale);
        var p1 = ProjectFaceUv(face, 0.76f, 0.24f, cx, cy, scale);
        var p2 = ProjectFaceUv(face, 0.76f, 0.76f, cx, cy, scale);
        var p3 = ProjectFaceUv(face, 0.24f, 0.76f, cx, cy, scale);
        var geom = BuildPolygonGeometry(p0, p1, p2, p3);
        context.DrawGeometry(null, new Pen(new SolidColorBrush(strokeColor), 0.9), geom);
    }

    private Point ProjectFaceUv(CubeFace face, float u, float v, double cx, double cy, float scale)
    {
        var local = face.Origin + face.AxisU * u + face.AxisV * v + face.Normal * 0.015f;
        var world = Vector3.Transform(local, _rotation);
        return ProjectPoint(world, cx, cy, scale);
    }

    private static Point ProjectPoint(Vector3 v, double cx, double cy, float scale)
    {
        // Gentle perspective (near-orthographic) preserves crisp isometric geometry while adding depth when spinning
        const float camDist = 7.5f;
        var persp = camDist / (camDist - v.Z);
        return new Point(cx + v.X * scale * persp, cy - v.Y * scale * persp);
    }

    private static StreamGeometry BuildPolygonGeometry(Point p0, Point p1, Point p2, Point p3)
    {
        var geom = new StreamGeometry();
        using var gctx = geom.Open();
        gctx.BeginFigure(p0, isFilled: true);
        gctx.LineTo(p1);
        gctx.LineTo(p2);
        gctx.LineTo(p3);
        gctx.EndFigure(isClosed: true);
        return geom;
    }

    private static Color ResolveColor(IBrush? brush, Color fallback) =>
        brush is ISolidColorBrush solid ? solid.Color : fallback;

    private static Color ShadeColor(Color c, float factor)
    {
        var r = (byte)Math.Clamp((int)(c.R * factor), 0, 255);
        var g = (byte)Math.Clamp((int)(c.G * factor), 0, 255);
        var b = (byte)Math.Clamp((int)(c.B * factor), 0, 255);
        return Color.FromArgb(c.A, r, g, b);
    }
}
