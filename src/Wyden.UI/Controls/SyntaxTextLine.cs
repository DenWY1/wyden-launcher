using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Wyden.UI.Controls;

public enum FileSyntaxKind
{
    Plain = 0,
    Properties = 1,
    Yaml = 2,
    Json = 3,
    Toml = 4,
    Log = 5,
    Script = 6
}

/// <summary>
/// Лёгкий нативный Avalonia-контрол для построчной подсветки синтаксиса конфигов и логов
/// (YAML, JSON, server.properties, TOML, LOG, скрипты) строго через динамические кисти текущей темы.
/// </summary>
public sealed class SyntaxTextLine : TextBlock
{
    public static readonly StyledProperty<string?> LineTextProperty =
        AvaloniaProperty.Register<SyntaxTextLine, string?>(nameof(LineText));

    public static readonly StyledProperty<FileSyntaxKind> SyntaxKindProperty =
        AvaloniaProperty.Register<SyntaxTextLine, FileSyntaxKind>(nameof(SyntaxKind), FileSyntaxKind.Plain);

    static SyntaxTextLine()
    {
        LineTextProperty.Changed.AddClassHandler<SyntaxTextLine>((c, _) => c.RebuildInlines());
        SyntaxKindProperty.Changed.AddClassHandler<SyntaxTextLine>((c, _) => c.RebuildInlines());
    }

    public string? LineText
    {
        get => GetValue(LineTextProperty);
        set => SetValue(LineTextProperty, value);
    }

    public FileSyntaxKind SyntaxKind
    {
        get => GetValue(SyntaxKindProperty);
        set => SetValue(SyntaxKindProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RebuildInlines();
    }

    private void RebuildInlines()
    {
        Inlines ??= new InlineCollection();
        Inlines.Clear();

        var line = LineText;
        if (string.IsNullOrEmpty(line))
            return;

        var palette = ResolvePalette(this);
        AppendHighlightedLine(Inlines, line, SyntaxKind, palette, colorOnly: false);
    }

    internal readonly record struct SyntaxPalette(
        IBrush Primary,
        IBrush Secondary,
        IBrush Accent,
        IBrush Success,
        IBrush Warning,
        IBrush Danger);

    internal static SyntaxPalette ResolvePalette(Control control)
    {
        IBrush Resolve(string key, IBrush fallback) =>
            control.TryFindResource(key, control.ActualThemeVariant, out var val) && val is IBrush brush ? brush : fallback;

        return new SyntaxPalette(
            Primary: Resolve("TextPrimary", Brushes.White),
            Secondary: Resolve("TextSecondary", Brushes.Gray),
            Accent: Resolve("AccentPrimary", Brushes.CornflowerBlue),
            Success: Resolve("StatusSuccess", Brushes.LimeGreen),
            Warning: Resolve("StatusWarning", Brushes.Orange),
            Danger: Resolve("StatusDanger", Brushes.IndianRed));
    }

    internal static void AppendHighlightedLine(
        InlineCollection inlines,
        string line,
        FileSyntaxKind kind,
        SyntaxPalette p,
        bool colorOnly)
    {
        void AddRun(string text, IBrush brush, FontWeight? weight = null, FontStyle? style = null)
        {
            if (text.Length == 0) return;
            var r = new Run(text) { Foreground = brush };
            if (!colorOnly)
            {
                if (weight.HasValue) r.FontWeight = weight.Value;
                if (style.HasValue) r.FontStyle = style.Value;
            }
            inlines.Add(r);
        }

        var primary = p.Primary;
        var secondary = p.Secondary;
        var accent = p.Accent;
        var success = p.Success;
        var warning = p.Warning;
        var danger = p.Danger;

        var trimmed = line.TrimStart();

        switch (kind)
        {
            case FileSyntaxKind.Properties:
            {
                if (trimmed.StartsWith('#') || trimmed.StartsWith('!'))
                {
                    AddRun(line, secondary, style: FontStyle.Italic);
                    return;
                }

                var eq = line.IndexOf('=');
                if (eq > 0)
                {
                    AddRun(line[..eq], accent);
                    AddRun("=", secondary);
                    var val = line[(eq + 1)..];
                    AddValueRun(val, primary, success, warning, AddRun);
                    return;
                }

                AddRun(line, primary);
                return;
            }

            case FileSyntaxKind.Yaml:
            {
                if (trimmed.StartsWith('#'))
                {
                    AddRun(line, secondary, style: FontStyle.Italic);
                    return;
                }

                var indentLen = line.Length - trimmed.Length;
                if (indentLen > 0)
                    AddRun(line[..indentLen], primary);

                var rest = trimmed;
                if (rest.StartsWith("- ", StringComparison.Ordinal))
                {
                    AddRun("- ", warning, FontWeight.Bold);
                    rest = rest[2..];
                }

                var colon = FindUnquotedChar(rest, ':');
                if (colon > 0 && (colon == rest.Length - 1 || rest[colon + 1] == ' '))
                {
                    AddRun(rest[..colon], accent);
                    AddRun(":", secondary);
                    var afterColon = rest[(colon + 1)..];
                    var commentIdx = FindYamlComment(afterColon);
                    if (commentIdx >= 0)
                    {
                        AddValueRun(afterColon[..commentIdx], primary, success, warning, AddRun);
                        AddRun(afterColon[commentIdx..], secondary, style: FontStyle.Italic);
                    }
                    else
                    {
                        AddValueRun(afterColon, primary, success, warning, AddRun);
                    }
                    return;
                }

                AddValueRun(rest, primary, success, warning, AddRun);
                return;
            }

            case FileSyntaxKind.Toml:
            {
                if (trimmed.StartsWith('#'))
                {
                    AddRun(line, secondary, style: FontStyle.Italic);
                    return;
                }

                if (trimmed.StartsWith('[') && trimmed.TrimEnd().EndsWith(']'))
                {
                    AddRun(line, accent, FontWeight.SemiBold);
                    return;
                }

                var eq = FindUnquotedChar(line, '=');
                if (eq > 0)
                {
                    AddRun(line[..eq], accent);
                    AddRun("=", secondary);
                    AddValueRun(line[(eq + 1)..], primary, success, warning, AddRun);
                    return;
                }

                AddRun(line, primary);
                return;
            }

            case FileSyntaxKind.Json:
            {
                // Highlight JSON key-value pairs cleanly
                var i = 0;
                while (i < line.Length)
                {
                    var c = line[i];
                    if (c == '"')
                    {
                        var end = FindEndOfQuotedString(line, i);
                        var token = line[i..(end + 1)];
                        var after = end + 1;
                        while (after < line.Length && char.IsWhiteSpace(line[after])) after++;
                        var isKey = after < line.Length && line[after] == ':';
                        AddRun(token, isKey ? accent : success);
                        i = end + 1;
                        continue;
                    }

                    if (char.IsDigit(c) || (c == '-' && i + 1 < line.Length && char.IsDigit(line[i + 1])))
                    {
                        var start = i++;
                        while (i < line.Length && (char.IsDigit(line[i]) || line[i] is '.' or 'e' or 'E' or '+' or '-')) i++;
                        AddRun(line[start..i], warning);
                        continue;
                    }

                    if (char.IsLetter(c))
                    {
                        var start = i++;
                        while (i < line.Length && char.IsLetter(line[i])) i++;
                        var word = line[start..i];
                        var b = word is "true" or "false" or "null" ? warning : primary;
                        AddRun(word, b);
                        continue;
                    }

                    var pStart = i++;
                    while (i < line.Length && line[i] != '"' && !char.IsDigit(line[i]) && !char.IsLetter(line[i]) && line[i] != '-') i++;
                    AddRun(line[pStart..i], secondary);
                }
                return;
            }

            case FileSyntaxKind.Log:
            {
                var isErr = line.Contains("/ERROR]", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("/FATAL]", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Exception", StringComparison.Ordinal) ||
                            line.Contains("Caused by:", StringComparison.Ordinal);
                var isWarn = !isErr && (line.Contains("/WARN]", StringComparison.OrdinalIgnoreCase) ||
                                        line.Contains("WARNING", StringComparison.OrdinalIgnoreCase));

                if (line.StartsWith('[') && line.IndexOf(']') is > 2 and < 16)
                {
                    var close = line.IndexOf(']');
                    AddRun(line[..(close + 1)], secondary);
                    AddRun(line[(close + 1)..], isErr ? danger : isWarn ? warning : primary);
                    return;
                }

                AddRun(line, isErr ? danger : isWarn ? warning : primary);
                return;
            }

            case FileSyntaxKind.Script:
            {
                if (trimmed.StartsWith('#') || trimmed.StartsWith("REM ", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("::"))
                {
                    AddRun(line, secondary, style: FontStyle.Italic);
                    return;
                }

                AddRun(line, primary);
                return;
            }

            default:
            {
                if (trimmed.StartsWith('#'))
                    AddRun(line, accent, FontWeight.SemiBold);
                else
                    AddRun(line, primary);
                return;
            }
        }
    }

    private static void AddValueRun(
        string val,
        IBrush primary,
        IBrush success,
        IBrush warning,
        Action<string, IBrush, FontWeight?, FontStyle?> addRun)
    {
        var t = val.Trim();
        if (t.Equals("true", StringComparison.OrdinalIgnoreCase) || t.Equals("false", StringComparison.OrdinalIgnoreCase))
            addRun(val, warning, FontWeight.SemiBold, null);
        else if (double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
            addRun(val, warning, null, null);
        else if ((t.StartsWith('"') && t.EndsWith('"')) || (t.StartsWith('\'') && t.EndsWith('\'')))
            addRun(val, success, null, null);
        else
            addRun(val, primary, null, null);
    }

    private static int FindUnquotedChar(string text, char target)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && (inSingle || inDouble)) { i++; continue; }
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == target && !inSingle && !inDouble) return i;
        }
        return -1;
    }

    private static int FindYamlComment(string text)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == '#' && !inSingle && !inDouble && (i == 0 || char.IsWhiteSpace(text[i - 1])))
                return i;
        }
        return -1;
    }

    private static int FindEndOfQuotedString(string text, int startQuote)
    {
        for (var i = startQuote + 1; i < text.Length; i++)
        {
            if (text[i] == '\\') { i++; continue; }
            if (text[i] == '"') return i;
        }
        return text.Length - 1;
    }
}

/// <summary>
/// Многострочная подсветка синтаксиса для редактируемого кода (цвет без смены ширины глифов,
/// чтобы курсор прозрачного TextBox поверх идеально совпадал попиксельно).
/// </summary>
public sealed class SyntaxDocumentTextBlock : TextBlock
{
    public static readonly StyledProperty<string?> DocumentTextProperty =
        AvaloniaProperty.Register<SyntaxDocumentTextBlock, string?>(nameof(DocumentText));

    public static readonly StyledProperty<FileSyntaxKind> SyntaxKindProperty =
        AvaloniaProperty.Register<SyntaxDocumentTextBlock, FileSyntaxKind>(nameof(SyntaxKind), FileSyntaxKind.Plain);

    static SyntaxDocumentTextBlock()
    {
        DocumentTextProperty.Changed.AddClassHandler<SyntaxDocumentTextBlock>((c, _) => c.RebuildDocument());
        SyntaxKindProperty.Changed.AddClassHandler<SyntaxDocumentTextBlock>((c, _) => c.RebuildDocument());
    }

    public string? DocumentText
    {
        get => GetValue(DocumentTextProperty);
        set => SetValue(DocumentTextProperty, value);
    }

    public FileSyntaxKind SyntaxKind
    {
        get => GetValue(SyntaxKindProperty);
        set => SetValue(SyntaxKindProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RebuildDocument();
    }

    private void RebuildDocument()
    {
        Inlines ??= new InlineCollection();
        Inlines.Clear();

        var doc = DocumentText;
        if (string.IsNullOrEmpty(doc))
            return;

        var palette = SyntaxTextLine.ResolvePalette(this);
        var normalized = doc.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        var maxLines = Math.Min(lines.Length, 4000);

        for (var i = 0; i < maxLines; i++)
        {
            if (lines[i].Length > 0)
                SyntaxTextLine.AppendHighlightedLine(Inlines, lines[i], SyntaxKind, palette, colorOnly: true);

            if (i < maxLines - 1)
                Inlines.Add(new Run("\n") { Foreground = palette.Primary });
        }

        if (lines.Length > maxLines)
        {
            Inlines.Add(new Run("\n") { Foreground = palette.Primary });
            Inlines.Add(new Run(string.Join('\n', lines.Skip(maxLines))) { Foreground = palette.Primary });
        }
    }
}
