using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Wyden.UI.Controls;

public enum WydenLogoVariant
{
    Cube,
    Monogram
}

/// <summary>
/// Чистый векторный логотип Wyden Launcher в двух фирменных вариантах:
/// Cube (изометрический куб W·D·N) и Monogram (плоская монограмма WD).
/// Автоматически подстраивается под активную тему и выбранный акцент.
/// </summary>
public sealed class WydenLogoMark : Control
{
    private static readonly Geometry CubeW = StreamGeometry.Parse(
        "M 11.98 30.95 L 20.79 36.03 L 20.79 60.10 L 29.95 55.44 L 39.12 70.69 L 39.12 46.62 L 47.92 51.70 L 47.92 93.20 L 38.94 88.01 L 29.95 69.55 L 20.97 77.64 L 11.98 72.45 Z");

    private static readonly Geometry CubeD = StreamGeometry.Parse(
        "F0 M 52.08 51.70 L 77.78 36.86 L 88.02 42.78 L 88.02 65.19 L 81.73 76.08 L 52.08 93.20 Z M 60.88 55.54 L 73.28 48.38 L 79.21 51.80 L 79.21 64.67 L 75.80 70.58 L 60.88 79.19 Z");

    private static readonly Geometry CubeN = StreamGeometry.Parse(
        "M 50.00 47.98 L 58.81 42.90 L 33.47 28.27 L 77.13 32.31 L 85.94 27.23 L 50.00 6.48 L 41.19 11.56 L 66.53 26.19 L 22.87 22.15 L 14.06 27.23 Z");

    private static readonly Geometry MonogramW = StreamGeometry.Parse(
        "M 11.00 23.00 L 20.50 23.00 L 20.50 62.60 L 32.50 50.60 L 44.50 62.60 L 44.50 23.00 L 54.00 23.00 L 54.00 77.00 L 45.50 77.00 L 32.50 64.00 L 19.50 77.00 L 11.00 77.00 Z");

    private static readonly Geometry MonogramD = StreamGeometry.Parse(
        "M 54.00 23.00 L 76.50 23.00 L 89.00 35.50 L 89.00 64.50 L 76.50 77.00 L 54.00 77.00 L 54.00 67.50 L 72.00 67.50 L 79.50 60.00 L 79.50 40.00 L 72.00 32.50 L 54.00 32.50 Z");

    public static readonly StyledProperty<WydenLogoVariant> VariantProperty =
        AvaloniaProperty.Register<WydenLogoMark, WydenLogoVariant>(nameof(Variant), WydenLogoVariant.Cube);

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<WydenLogoMark, double>(nameof(Size), 26.0);

    public static readonly StyledProperty<IBrush?> PrimaryBrushProperty =
        AvaloniaProperty.Register<WydenLogoMark, IBrush?>(nameof(PrimaryBrush));

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<WydenLogoMark, IBrush?>(nameof(AccentBrush));

    public static readonly StyledProperty<IBrush?> SecondaryBrushProperty =
        AvaloniaProperty.Register<WydenLogoMark, IBrush?>(nameof(SecondaryBrush));

    static WydenLogoMark()
    {
        AffectsMeasure<WydenLogoMark>(SizeProperty);
        AffectsRender<WydenLogoMark>(VariantProperty, SizeProperty, PrimaryBrushProperty, AccentBrushProperty, SecondaryBrushProperty);
    }

    public WydenLogoVariant Variant
    {
        get => GetValue(VariantProperty);
        set => SetValue(VariantProperty, value);
    }

    public double Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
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

    protected override Size MeasureOverride(Size availableSize)
    {
        var s = Size;
        return new Size(s, s);
    }

    public override void Render(DrawingContext context)
    {
        var side = Math.Min(Bounds.Width, Bounds.Height);
        if (side <= 0)
            return;

        var scale = side / 100.0;
        var dx = (Bounds.Width - side) * 0.5;
        var dy = (Bounds.Height - side) * 0.5;

        var primary = PrimaryBrush ?? Brushes.White;
        var accent = AccentBrush ?? Brushes.DodgerBlue;
        var secondary = SecondaryBrush ?? Brushes.SlateGray;

        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(dx, dy)))
        {
            if (Variant == WydenLogoVariant.Cube)
            {
                context.DrawGeometry(secondary, null, CubeN);
                context.DrawGeometry(primary, null, CubeW);
                context.DrawGeometry(accent, null, CubeD);
            }
            else
            {
                context.DrawGeometry(primary, null, MonogramW);
                context.DrawGeometry(accent, null, MonogramD);
            }
        }
    }
}
