using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wyden.UI.Rendering;

namespace Wyden.UI.Controls;

/// <summary>
/// Переиспользуемый нативный 3D-контрол персонажа Minecraft (используется и в Режиме 2 главной, и в «Скины и плащи»).
/// Прозрачный фон — персонаж стоит прямо на пространстве экрана без рамок и карточек под ним.
/// </summary>
public sealed class MinecraftCharacter3DControl : Control
{
    public static readonly StyledProperty<PixelTexture?> SkinTextureProperty =
        AvaloniaProperty.Register<MinecraftCharacter3DControl, PixelTexture?>(nameof(SkinTexture));

    public static readonly StyledProperty<PixelTexture?> CapeTextureProperty =
        AvaloniaProperty.Register<MinecraftCharacter3DControl, PixelTexture?>(nameof(CapeTexture));

    public static readonly StyledProperty<bool> IsSlimProperty =
        AvaloniaProperty.Register<MinecraftCharacter3DControl, bool>(nameof(IsSlim));

    public static readonly StyledProperty<bool> IsWalkingProperty =
        AvaloniaProperty.Register<MinecraftCharacter3DControl, bool>(nameof(IsWalking));

    public static readonly StyledProperty<bool> AutoRotateProperty =
        AvaloniaProperty.Register<MinecraftCharacter3DControl, bool>(nameof(AutoRotate), false);

    public static readonly StyledProperty<double> InitialZoomProperty =
        AvaloniaProperty.Register<MinecraftCharacter3DControl, double>(nameof(InitialZoom), 0.78d);

    public static readonly StyledProperty<double> CenterXFractionProperty =
        AvaloniaProperty.Register<MinecraftCharacter3DControl, double>(nameof(CenterXFraction), 0.50d);

    public static readonly StyledProperty<double> CenterYFractionProperty =
        AvaloniaProperty.Register<MinecraftCharacter3DControl, double>(nameof(CenterYFraction), 0.50d);

    public static readonly StyledProperty<bool> ShowPedestalProperty =
        AvaloniaProperty.Register<MinecraftCharacter3DControl, bool>(nameof(ShowPedestal), false);

    private static readonly PixelTexture FallbackSkin = BuiltInMinecraftTextures.CreateSteveSkin();

    private static readonly TimeSpan ActiveFrameInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan IdleFrameInterval = TimeSpan.FromMilliseconds(42);

    private readonly MinecraftCharacterRenderer _renderer = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private DispatcherTimer? _animationTimer;
    private bool _isActivePacing;

    private bool _isDragging;
    private Point _lastPointer;
    private float _yawDegrees = -22f;
    private float _pitchDegrees = 5f;
    private float _zoom = 0.78f;
    private bool _zoomInitialized;
    private float _angularVelocityYaw;

    static MinecraftCharacter3DControl()
    {
        AffectsRender<MinecraftCharacter3DControl>(
            SkinTextureProperty,
            CapeTextureProperty,
            IsSlimProperty,
            IsWalkingProperty,
            AutoRotateProperty,
            InitialZoomProperty,
            CenterXFractionProperty,
            CenterYFractionProperty,
            ShowPedestalProperty);
    }

    public MinecraftCharacter3DControl()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        ClipToBounds = true;
    }

    public PixelTexture? SkinTexture
    {
        get => GetValue(SkinTextureProperty);
        set => SetValue(SkinTextureProperty, value);
    }

    public PixelTexture? CapeTexture
    {
        get => GetValue(CapeTextureProperty);
        set => SetValue(CapeTextureProperty, value);
    }

    public bool IsSlim
    {
        get => GetValue(IsSlimProperty);
        set => SetValue(IsSlimProperty, value);
    }

    public bool IsWalking
    {
        get => GetValue(IsWalkingProperty);
        set => SetValue(IsWalkingProperty, value);
    }

    public bool AutoRotate
    {
        get => GetValue(AutoRotateProperty);
        set => SetValue(AutoRotateProperty, value);
    }

    public double InitialZoom
    {
        get => GetValue(InitialZoomProperty);
        set => SetValue(InitialZoomProperty, value);
    }

    public double CenterXFraction
    {
        get => GetValue(CenterXFractionProperty);
        set => SetValue(CenterXFractionProperty, value);
    }

    public double CenterYFraction
    {
        get => GetValue(CenterYFractionProperty);
        set => SetValue(CenterYFractionProperty, value);
    }

    public bool ShowPedestal
    {
        get => GetValue(ShowPedestalProperty);
        set => SetValue(ShowPedestalProperty, value);
    }

    public void ResetCamera()
    {
        _yawDegrees = -22f;
        _pitchDegrees = 5f;
        _zoom = (float)Math.Clamp(InitialZoom, 0.55d, 1.45d);
        _angularVelocityYaw = 0f;
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_zoomInitialized)
        {
            _zoom = (float)Math.Clamp(InitialZoom, 0.55d, 1.45d);
            _zoomInitialized = true;
        }

        _isActivePacing = IsWalking || AutoRotate;
        _animationTimer = new DispatcherTimer(_isActivePacing ? ActiveFrameInterval : IdleFrameInterval, DispatcherPriority.Render, OnAnimationTick);
        _animationTimer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_animationTimer is not null)
        {
            _animationTimer.Stop();
            _animationTimer.Tick -= OnAnimationTick;
            _animationTimer = null;
        }

        _renderer.Dispose();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        if (!IsVisible || !IsEffectivelyVisible || Bounds.Width < 16 || Bounds.Height < 16)
            return;

        if (TopLevel.GetTopLevel(this) is Window win && win.WindowState == WindowState.Minimized)
            return;

        if (!_isDragging)
        {
            if (MathF.Abs(_angularVelocityYaw) > 0.04f)
            {
                _yawDegrees += _angularVelocityYaw;
                _angularVelocityYaw *= 0.90f;
            }
            else if (AutoRotate)
            {
                _yawDegrees += 0.35f;
            }
        }

        var needsActive = _isDragging || IsWalking || AutoRotate || MathF.Abs(_angularVelocityYaw) > 0.04f;
        if (needsActive != _isActivePacing && _animationTimer is not null)
        {
            _isActivePacing = needsActive;
            _animationTimer.Interval = needsActive ? ActiveFrameInterval : IdleFrameInterval;
        }

        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed)
            return;

        if (e.ClickCount >= 2)
        {
            ResetCamera();
            e.Handled = true;
            return;
        }

        _isDragging = true;
        _angularVelocityYaw = 0f;
        if (!_isActivePacing && _animationTimer is not null)
        {
            _isActivePacing = true;
            _animationTimer.Interval = ActiveFrameInterval;
        }
        _lastPointer = e.GetPosition(this);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isDragging)
            return;

        var current = e.GetPosition(this);
        var dx = (float)(current.X - _lastPointer.X);
        var dy = (float)(current.Y - _lastPointer.Y);
        _lastPointer = current;

        var deltaYaw = dx * 0.65f;
        _yawDegrees += deltaYaw;
        _pitchDegrees = Math.Clamp(_pitchDegrees + dy * 0.42f, -38f, 44f);
        _angularVelocityYaw = deltaYaw * 0.45f;

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isDragging)
            return;

        _isDragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _isDragging = false;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        _zoom = Math.Clamp(_zoom + (float)e.Delta.Y * 0.07f, 0.58f, 1.38f);
        InvalidateVisual();
        e.Handled = true;
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 16 || h < 16)
            return;

        // Hit-test area covers entire control so user can drag anywhere around the character
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, w, h));

        // Render ONLY a tight portrait viewport around the character at exact physical DPI pixels
        // snapped to integer device coordinates. This eliminates subpixel Mitchell blur in windowed mode
        // AND prevents any horizontal stretching in fullscreen!
        var dpi = Math.Clamp(TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0, 1.0, 2.0);
        var boxH = h;
        var boxW = Math.Min(w, Math.Max(300.0, h * 0.72));
        var centerXDip = w * CenterXFraction;
        var rawLeft = Math.Clamp(centerXDip - boxW * 0.5, 0.0, Math.Max(0.0, w - boxW));

        // Snap destination rect to exact physical device pixels (0.0 subpixel offset!)
        var physLeft = Math.Round(rawLeft * dpi);
        var physW = Math.Max(64.0, Math.Round(boxW * dpi));
        var physH = Math.Max(64.0, Math.Round(boxH * dpi));

        const double maxDim = 1160.0;
        var uniformScale = Math.Min(1.0, Math.Min(maxDim / physW, maxDim / physH));

        var pw = Math.Max(64, (int)Math.Round(physW * uniformScale));
        var ph = Math.Max(64, (int)Math.Round(physH * uniformScale));

        var snappedLeft = physLeft / dpi;
        var snappedW = physW / dpi;
        var snappedH = physH / dpi;

        // Adjust local center X inside the tight viewport so the character stays anchored at exact CenterXFraction
        var localCenterX = (float)Math.Clamp((centerXDip - snappedLeft) / snappedW, 0.15, 0.85);

        var skin = SkinTexture ?? FallbackSkin;
        var bmp = _renderer.Render(
            pw,
            ph,
            skin,
            CapeTexture,
            IsSlim,
            _yawDegrees,
            _pitchDegrees,
            _zoom,
            (float)_clock.Elapsed.TotalSeconds,
            IsWalking,
            localCenterX,
            (float)CenterYFraction,
            ShowPedestal);

        var destRect = new Rect(snappedLeft, 0, snappedW, snappedH);
        // When 1:1 physical pixel match (windowed & 1080p), None performs a bit-exact zero-blur blit
        // while internal 2x SSAA handles silky anti-aliased edges!
        var interp = uniformScale >= 0.999 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = interp }))
        {
            context.DrawImage(bmp, new Rect(0, 0, pw, ph), destRect);
        }
    }
}
