using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;

namespace Wyden.UI.Controls;

public sealed class RamTickRuler : Control
{
    private const double ThumbRadius = 10.0;
    private const double RulerHeight = 26.0;
    private const double MinLabelGapPx = 14.0;
    private const double HitRadiusPx = 18.0;

    public static readonly StyledProperty<double> MinimumProperty =
        AvaloniaProperty.Register<RamTickRuler, double>(nameof(Minimum), 1024.0);

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<RamTickRuler, double>(nameof(Maximum), 16384.0);

    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<RamTickRuler, double>(
            nameof(Value),
            4096.0,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> StepProperty =
        AvaloniaProperty.Register<RamTickRuler, double>(nameof(Step), 512.0);

    public static readonly StyledProperty<string> UnitLabelProperty =
        AvaloniaProperty.Register<RamTickRuler, string>(nameof(UnitLabel), "GB");

    private readonly List<RenderedTick> _renderedMajorTicks = [];
    private double? _hoveredTickMb;

    static RamTickRuler()
    {
        AffectsRender<RamTickRuler>(
            MinimumProperty,
            MaximumProperty,
            ValueProperty,
            UnitLabelProperty);
    }

    public RamTickRuler()
    {
        Height = RulerHeight;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public double Minimum
    {
        get => GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Step
    {
        get => GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }

    public string UnitLabel
    {
        get => GetValue(UnitLabelProperty);
        set => SetValue(UnitLabelProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Application.Current is not null)
            Application.Current.ResourcesChanged += OnAppResourcesChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (Application.Current is not null)
            Application.Current.ResourcesChanged -= OnAppResourcesChanged;
        _hoveredTickMb = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAppResourcesChanged(object? sender, ResourcesChangedEventArgs e) => InvalidateVisual();

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 240.0 : availableSize.Width;
        return new Size(width, RulerHeight);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _renderedMajorTicks.Clear();

        var width = Bounds.Width;
        var min = Minimum;
        var max = Maximum;
        if (width <= ThumbRadius * 2 + 8 || max <= min)
            return;

        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, width, Bounds.Height));

        var trackLeft = ThumbRadius;
        var trackRight = width - ThumbRadius;
        var trackWidth = trackRight - trackLeft;
        double ValueToX(double mb) => trackLeft + Math.Clamp((mb - min) / (max - min), 0.0, 1.0) * trackWidth;

        var minorBrush = ResolveBrush("BorderDefault", Brushes.Gray);
        var majorBrush = ResolveBrush("BorderHover", Brushes.LightGray);
        var labelBrush = ResolveBrush("TextSecondary", Brushes.Gray);
        var hoverBrush = ResolveBrush("TextPrimary", Brushes.White);
        var accentBrush = ResolveBrush("AccentPrimary", Brushes.DodgerBlue);
        var fontFamily = ResolveFontFamily();

        var minorPen = new Pen(minorBrush, 1.0);
        var majorPen = new Pen(majorBrush, 1.0);
        var hoverPen = new Pen(hoverBrush, 1.5);
        var activePen = new Pen(accentBrush, 1.5);

        var majorValues = BuildMajorTickValues(min, max);
        var majorSet = new HashSet<int>(majorValues.Select(static v => (int)Math.Round(v)));

        var minorStepMb = GetMinorStepMb(max);
        var firstMinor = Math.Ceiling(min / minorStepMb) * minorStepMb;
        for (var mb = firstMinor; mb <= max + 0.5; mb += minorStepMb)
        {
            if (majorSet.Contains((int)Math.Round(mb)))
                continue;

            var x = Math.Floor(ValueToX(mb)) + 0.5;
            context.DrawLine(minorPen, new Point(x, 0), new Point(x, 4));
        }

        var unit = string.IsNullOrWhiteSpace(UnitLabel) ? "GB" : UnitLabel.Trim();
        var normalTypeface = new Typeface(fontFamily, FontStyle.Normal, FontWeight.Normal);
        var activeTypeface = new Typeface(fontFamily, FontStyle.Normal, FontWeight.SemiBold);

        var lastMb = majorValues[^1];
        var lastActive = IsTickActive(lastMb);
        var lastHovered = IsTickHovered(lastMb);
        var lastText = CreateLabel(
            $"{FormatGb(lastMb)} {unit}",
            lastActive ? activeTypeface : normalTypeface,
            lastActive ? accentBrush : (lastHovered ? hoverBrush : labelBrush));
        var lastLabelLeft = Math.Max(0, width - lastText.Width);

        double prevLabelRight = double.NegativeInfinity;

        for (var i = 0; i < majorValues.Count; i++)
        {
            var mb = majorValues[i];
            var isFirst = i == 0;
            var isLast = i == majorValues.Count - 1;
            var rawX = ValueToX(mb);
            var tickX = Math.Floor(rawX) + 0.5;
            var isActive = IsTickActive(mb);
            var isHovered = IsTickHovered(mb);

            FormattedText text;
            double labelLeft;
            if (isLast)
            {
                text = lastText;
                labelLeft = lastLabelLeft;
            }
            else
            {
                text = CreateLabel(
                    FormatGb(mb),
                    isActive ? activeTypeface : normalTypeface,
                    isActive ? accentBrush : (isHovered ? hoverBrush : labelBrush));

                labelLeft = isFirst
                    ? Math.Max(0, rawX - Math.Min(4.0, text.Width / 2.0))
                    : rawX - text.Width / 2.0;
            }

            var labelRight = labelLeft + text.Width;
            var canDrawLabel = isFirst || isLast ||
                (labelLeft >= prevLabelRight + MinLabelGapPx && labelRight <= lastLabelLeft - MinLabelGapPx);

            var pen = isActive ? activePen : (isHovered ? hoverPen : majorPen);
            var tickBottom = canDrawLabel ? 7.0 : 5.0;
            context.DrawLine(pen, new Point(tickX, 0), new Point(tickX, tickBottom));

            if (canDrawLabel)
            {
                context.DrawText(text, new Point(labelLeft, 9.0));
                _renderedMajorTicks.Add(new RenderedTick(mb, rawX, labelLeft, labelRight));
                if (!isLast)
                    prevLabelRight = labelRight;
            }
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var x = e.GetPosition(this).X;
        var hit = FindHitTick(x);
        if (_hoveredTickMb != hit)
        {
            _hoveredTickMb = hit;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoveredTickMb.HasValue)
        {
            _hoveredTickMb = null;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        var x = e.GetPosition(this).X;
        var hit = FindHitTick(x);
        if (hit.HasValue)
        {
            Value = Math.Round(Math.Clamp(hit.Value, Minimum, Maximum));
            e.Handled = true;
            return;
        }

        var trackLeft = ThumbRadius;
        var trackWidth = Bounds.Width - ThumbRadius * 2;
        if (trackWidth <= 0 || Maximum <= Minimum)
            return;

        var ratio = Math.Clamp((x - trackLeft) / trackWidth, 0.0, 1.0);
        var rawMb = Minimum + ratio * (Maximum - Minimum);
        var step = Step > 0 ? Step : 512.0;
        var snapped = Math.Round(rawMb / step) * step;
        Value = Math.Round(Math.Clamp(snapped, Minimum, Maximum));
        e.Handled = true;
    }

    private double? FindHitTick(double x)
    {
        double? bestMb = null;
        var bestDist = double.MaxValue;

        foreach (var tick in _renderedMajorTicks)
        {
            var withinLabel = x >= tick.LabelLeft - 6 && x <= tick.LabelRight + 6;
            var dist = Math.Abs(x - tick.X);
            if ((withinLabel || dist <= HitRadiusPx) && dist < bestDist)
            {
                bestDist = dist;
                bestMb = tick.Mb;
            }
        }

        return bestMb;
    }

    private bool IsTickActive(double mb) => Math.Abs(Value - mb) < 64.0;

    private bool IsTickHovered(double mb) => _hoveredTickMb.HasValue && Math.Abs(_hoveredTickMb.Value - mb) < 1.0;

    private IBrush ResolveBrush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var val) && val is IBrush brush ? brush : fallback;

    private FontFamily ResolveFontFamily() =>
        this.TryFindResource("MonoFontFamily", ActualThemeVariant, out var val) && val is FontFamily ff
            ? ff
            : FontFamily.Default;

    private static FormattedText CreateLabel(string text, Typeface typeface, IBrush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, 12.0, brush);

    private static string FormatGb(double mb)
    {
        var gb = mb / 1024.0;
        return Math.Abs(gb - Math.Round(gb)) < 0.05
            ? ((int)Math.Round(gb)).ToString(CultureInfo.InvariantCulture)
            : gb.ToString("0.#", CultureInfo.CurrentUICulture);
    }

    private static double GetMinorStepMb(double maxMb)
    {
        var maxGb = maxMb / 1024.0;
        if (maxGb <= 12) return 1024;
        if (maxGb <= 28) return 2048;
        if (maxGb <= 56) return 4096;
        if (maxGb <= 96) return 8192;
        return 16384;
    }

    internal static List<double> BuildMajorTickValues(double minMb, double maxMb)
    {
        var result = new List<double> { minMb };
        var maxGb = maxMb / 1024.0;

        int[] candidatesGb = maxGb switch
        {
            <= 8 => [2, 4, 6],
            <= 16 => [2, 4, 8, 12],
            <= 24 => [4, 8, 12, 16, 20],
            <= 36 => [4, 8, 12, 16, 24, 32],
            <= 64 => [4, 8, 12, 16, 24, 32, 48],
            _ => [8, 16, 32, 48, 64, 96]
        };

        foreach (var gb in candidatesGb)
        {
            var mb = gb * 1024.0;
            if (mb > minMb + 256 && mb < maxMb - 256)
                result.Add(mb);
        }

        if (maxMb > minMb)
            result.Add(maxMb);

        return result;
    }

    private readonly record struct RenderedTick(double Mb, double X, double LabelLeft, double LabelRight);
}
