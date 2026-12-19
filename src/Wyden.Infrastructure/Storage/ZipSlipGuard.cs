namespace Wyden.Infrastructure.Storage;

/// <summary>
/// Защита от Path Traversal (Zip Slip) при распаковке .mrpack / .zip модпаков и архивов.
/// </summary>
public static class ZipSlipGuard
{
    public static string GetSafeExtractPath(string rootDirectory, string relativeEntryPath)
    {
        if (string.IsNullOrWhiteSpace(relativeEntryPath))
            throw new InvalidOperationException("Пустой путь внутри архива.");

        var normalizedRoot = Path.GetFullPath(rootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        var cleanedRelative = relativeEntryPath
            .Replace('\\', '/')
            .TrimStart('/');

        var candidate = Path.GetFullPath(Path.Combine(normalizedRoot, cleanedRelative.Replace('/', Path.DirectorySeparatorChar)));

        if (!candidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Обнаружена попытка выхода за пределы папки сборки (Zip Slip): {relativeEntryPath}");

        return candidate;
    }
}
