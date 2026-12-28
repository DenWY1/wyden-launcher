using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;

namespace Wyden.UI.Controls;

public sealed class LucideIcon : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<LucideIcon, Geometry?>(nameof(Data));

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<LucideIcon, double>(nameof(Size), 18d);

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<LucideIcon, double>(nameof(StrokeThickness), 1.85d);

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<LucideIcon>();

    private Pen? _cachedPen;
    private IBrush? _cachedBrush;
    private double _cachedThickness;

    static LucideIcon()
    {
        AffectsMeasure<LucideIcon>(SizeProperty);
        AffectsRender<LucideIcon>(DataProperty, SizeProperty, StrokeThicknessProperty, ForegroundProperty);
        HorizontalAlignmentProperty.OverrideDefaultValue<LucideIcon>(HorizontalAlignment.Center);
        VerticalAlignmentProperty.OverrideDefaultValue<LucideIcon>(VerticalAlignment.Center);
    }

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public double Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var s = Size;
        if (double.IsNaN(s) || s < 0)
            s = 0;
        return new Size(s, s);
    }

    public override void Render(DrawingContext context)
    {
        var data = Data;
        if (data is null)
            return;

        var brush = Foreground;
        if (brush is null)
            return;

        var s = Math.Min(Bounds.Width, Bounds.Height);
        if (s <= 0)
            s = Size;
        if (s <= 0)
            return;

        var thickness = StrokeThickness;
        if (_cachedPen is null || !ReferenceEquals(_cachedBrush, brush) || Math.Abs(_cachedThickness - thickness) > 0.001)
        {
            _cachedBrush = brush;
            _cachedThickness = thickness;
            _cachedPen = new Pen(brush, thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        }

        var scale = s / 24.0;
        var ox = (Bounds.Width - s) * 0.5;
        var oy = (Bounds.Height - s) * 0.5;

        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(ox, oy)))
        {
            context.DrawGeometry(null, _cachedPen, data);
        }
    }
}
