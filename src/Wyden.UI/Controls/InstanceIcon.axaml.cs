using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Wyden.UI.Controls;

/// <summary>
/// Иконка сборки с аккуратным нативным значком загрузчика (Vanilla / Fabric / Forge / NeoForge) в левом нижнем углу.
/// </summary>
public partial class InstanceIcon : UserControl
{
    public static readonly StyledProperty<IImage?> IconSourceProperty =
        AvaloniaProperty.Register<InstanceIcon, IImage?>(nameof(IconSource));

    public static readonly StyledProperty<IImage?> LoaderSourceProperty =
        AvaloniaProperty.Register<InstanceIcon, IImage?>(nameof(LoaderSource));

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<InstanceIcon, double>(nameof(IconSize), 54d);

    public static readonly StyledProperty<double> BadgeSizeProperty =
        AvaloniaProperty.Register<InstanceIcon, double>(nameof(BadgeSize), 22d);

    public static readonly StyledProperty<CornerRadius> IconCornerRadiusProperty =
        AvaloniaProperty.Register<InstanceIcon, CornerRadius>(nameof(IconCornerRadius), new CornerRadius(11));

    public InstanceIcon()
    {
        InitializeComponent();
    }

    public IImage? IconSource
    {
        get => GetValue(IconSourceProperty);
        set => SetValue(IconSourceProperty, value);
    }

    public IImage? LoaderSource
    {
        get => GetValue(LoaderSourceProperty);
        set => SetValue(LoaderSourceProperty, value);
    }

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public double BadgeSize
    {
        get => GetValue(BadgeSizeProperty);
        set => SetValue(BadgeSizeProperty, value);
    }

    public CornerRadius IconCornerRadius
    {
        get => GetValue(IconCornerRadiusProperty);
        set => SetValue(IconCornerRadiusProperty, value);
    }
}
