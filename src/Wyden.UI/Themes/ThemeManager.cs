using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Wyden.Core.Models;

namespace Wyden.UI.Themes;

public interface IThemeManager
{
    ThemePreset CurrentTheme { get; }
    AccentPreset CurrentAccent { get; }
    void ApplyTheme(ThemePreset theme);
    void ApplyAccent(AccentPreset accent);
    void Apply(ThemePreset theme, AccentPreset accent);
}

public sealed class ThemeManager : IThemeManager
{
    private IResourceProvider? _activeThemeDictionary;
    private IResourceProvider? _activeAccentDictionary;

    public ThemePreset CurrentTheme { get; private set; } = ThemePreset.NeutralCharcoal;
    public AccentPreset CurrentAccent { get; private set; } = AccentPreset.Blue;

    public void ApplyTheme(ThemePreset theme)
    {
        CurrentTheme = theme;
        var uri = theme switch
        {
            ThemePreset.PureOnyx => new Uri("avares://WyDen/Themes/PureOnyx.axaml"),
            ThemePreset.DeepNavy => new Uri("avares://WyDen/Themes/DeepNavy.axaml"),
            _ => new Uri("avares://WyDen/Themes/NeutralCharcoal.axaml")
        };

        SwapDictionary(ref _activeThemeDictionary, uri);
    }

    public void ApplyAccent(AccentPreset accent)
    {
        CurrentAccent = accent;
        var uri = accent switch
        {
            AccentPreset.BrightBlue => new Uri("avares://WyDen/Themes/AccentBrightBlue.axaml"),
            AccentPreset.SteelBlue => new Uri("avares://WyDen/Themes/AccentSteelBlue.axaml"),
            _ => new Uri("avares://WyDen/Themes/AccentBlue.axaml")
        };

        SwapDictionary(ref _activeAccentDictionary, uri);
    }

    public void Apply(ThemePreset theme, AccentPreset accent)
    {
        ApplyTheme(theme);
        ApplyAccent(accent);
    }

    private static void SwapDictionary(ref IResourceProvider? currentSlot, Uri dictionaryUri)
    {
        var app = Application.Current;
        if (app is null) return;

        if (AvaloniaXamlLoader.Load(dictionaryUri) is not ResourceDictionary loaded)
            return;

        var merged = app.Resources.MergedDictionaries;
        if (currentSlot is not null)
        {
            var existingIndex = merged.IndexOf(currentSlot);
            if (existingIndex >= 0)
            {
                merged[existingIndex] = loaded;
                currentSlot = loaded;
                return;
            }
        }

        merged.Add(loaded);
        currentSlot = loaded;
    }
}
