using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Wyden.UI.Localization;

public interface ILocalizationService
{
    string CurrentLanguage { get; }
    event EventHandler<string>? LanguageChanged;

    void SetLanguage(string languageCode);
    string GetString(string key, string? fallback = null);
}

public sealed class LocalizationService : ILocalizationService
{
    public static LocalizationService? Current { get; private set; }
    public static bool IsEnglish => string.Equals(Current?.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
    public static string T(string ru, string en) => IsEnglish ? en : ru;

    private ResourceDictionary? _activeDictionary;

    public LocalizationService()
    {
        Current = this;
    }

    public string CurrentLanguage { get; private set; } = "ru";

    public event EventHandler<string>? LanguageChanged;

    public void SetLanguage(string languageCode)
    {
        var normalized = string.Equals(languageCode, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "ru";
        CurrentLanguage = normalized;

        var uri = normalized == "en"
            ? new Uri("avares://WyDen/Localization/Strings.en.axaml")
            : new Uri("avares://WyDen/Localization/Strings.ru.axaml");

        var app = Application.Current;
        if (app is not null && AvaloniaXamlLoader.Load(uri) is ResourceDictionary loaded)
        {
            var merged = app.Resources.MergedDictionaries;
            if (_activeDictionary is not null)
            {
                var idx = merged.IndexOf(_activeDictionary);
                if (idx >= 0)
                {
                    merged[idx] = loaded;
                    _activeDictionary = loaded;
                    LanguageChanged?.Invoke(this, normalized);
                    return;
                }
            }

            merged.Add(loaded);
            _activeDictionary = loaded;
        }

        LanguageChanged?.Invoke(this, normalized);
    }

    public string GetString(string key, string? fallback = null)
    {
        if (_activeDictionary is not null &&
            _activeDictionary.TryGetResource(key, null, out var localVal) &&
            localVal is string localStr)
        {
            return localStr;
        }

        var app = Application.Current;
        if (app is not null &&
            app.TryGetResource(key, null, out var appVal) &&
            appVal is string appStr)
        {
            return appStr;
        }

        return fallback ?? key;
    }
}
