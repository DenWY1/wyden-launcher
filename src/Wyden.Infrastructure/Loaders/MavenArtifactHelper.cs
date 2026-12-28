namespace Wyden.Infrastructure.Loaders;

internal static class MavenArtifactHelper
{
    public static string ToRelativePath(string rawCoordinates)
    {
        if (string.IsNullOrWhiteSpace(rawCoordinates))
            return string.Empty;

        var coords = rawCoordinates.Trim();
        if (coords.StartsWith('[') && coords.EndsWith(']') && coords.Length > 2)
            coords = coords[1..^1];

        var extension = "jar";
        var atIndex = coords.IndexOf('@');
        if (atIndex > 0)
        {
            extension = coords[(atIndex + 1)..];
            coords = coords[..atIndex];
        }

        var parts = coords.Split(':');
        if (parts.Length < 3)
            return string.Empty;

        var groupPath = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3])
            ? $"-{parts[3]}"
            : string.Empty;

        return $"{groupPath}/{artifact}/{version}/{artifact}-{version}{classifier}.{extension}";
    }

    public static string GetDeduplicationKey(string rawCoordinates)
    {
        if (string.IsNullOrWhiteSpace(rawCoordinates))
            return string.Empty;

        var coords = rawCoordinates.Trim();
        if (coords.StartsWith('[') && coords.EndsWith(']') && coords.Length > 2)
            coords = coords[1..^1];

        var atIndex = coords.IndexOf('@');
        if (atIndex > 0)
            coords = coords[..atIndex];

        var parts = coords.Split(':');
        if (parts.Length < 3)
            return coords.ToLowerInvariant();

        var classifier = parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3])
            ? $":{parts[3]}"
            : string.Empty;

        return $"{parts[0]}:{parts[1]}{classifier}".ToLowerInvariant();
    }

    public static string ToLocalFilePath(string librariesDirectory, string rawCoordinates)
    {
        var rel = ToRelativePath(rawCoordinates);
        return string.IsNullOrWhiteSpace(rel)
            ? string.Empty
            : Path.Combine(librariesDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
    }

    public static string NormalizeMavenUrl(string? baseUrl, string relativePath)
    {
        var effectiveBase = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://libraries.minecraft.net/"
            : baseUrl.Trim();

        if (effectiveBase.Contains("files.minecraftforge.net/maven", StringComparison.OrdinalIgnoreCase))
            effectiveBase = "https://maven.minecraftforge.net/";

        if (!effectiveBase.EndsWith('/'))
            effectiveBase += "/";

        return effectiveBase + relativePath.TrimStart('/');
    }
}
