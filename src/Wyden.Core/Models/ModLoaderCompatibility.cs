namespace Wyden.Core.Models;

/// <summary>
/// Базовая проверка совместимости загрузчика модов и версии Minecraft (работает мгновенно и в оффлайн-режиме;
/// при наличии сети дополняется точным списком поддерживаемых версий от API загрузчиков).
/// </summary>
public static class ModLoaderCompatibility
{
    public static bool IsPlausiblySupported(
        ModLoaderType loader,
        string? minecraftVersion,
        bool isOldBetaOrAlpha = false,
        bool isSnapshot = false)
    {
        if (loader == ModLoaderType.Vanilla)
            return true;

        if (string.IsNullOrWhiteSpace(minecraftVersion))
            return false;

        var ver = minecraftVersion.Trim();
        if (isOldBetaOrAlpha || IsLegacyBetaAlphaVersion(ver))
            return false;

        var looksLikeSnapshot = isSnapshot || IsSnapshotVersionId(ver);

        if (TryParseModernRelease(ver, out var major, out var minor, out var patch))
        {
            return loader switch
            {
                // Fabric и Quilt работают начиная с Minecraft 1.14 (включая новые версии 26.x+)
                ModLoaderType.Fabric or ModLoaderType.Quilt => major >= 26 || (major == 1 && minor >= 14),
                // NeoForge появился с 1.20.1 (legacy) и 1.20.2+ / 26.x+
                ModLoaderType.NeoForge => major >= 26 || (major == 1 && (minor > 20 || (minor == 20 && patch >= 1))),
                // Minecraft Forge поддерживает релизы с 1.1+ (включая 1.7.10, 1.12.2, 1.20.1, 1.21.x, 26.x)
                ModLoaderType.Forge => major >= 26 || (major == 1 && minor >= 1),
                _ => true
            };
        }

        if (looksLikeSnapshot)
        {
            return loader switch
            {
                // Fabric и Quilt поддерживают снапшоты начиная с 18w49a / 1.14+
                ModLoaderType.Fabric or ModLoaderType.Quilt => IsFabricEraSnapshot(ver),
                // Forge и NeoForge для обычных снапшотов, как правило, не выходят (проверяется живым API)
                ModLoaderType.Forge => false,
                ModLoaderType.NeoForge => false,
                _ => true
            };
        }

        return false;
    }

    public static bool IsLegacyBetaAlphaVersion(string ver)
    {
        return ver.StartsWith("b1.", StringComparison.OrdinalIgnoreCase)
            || ver.StartsWith("a1.", StringComparison.OrdinalIgnoreCase)
            || ver.StartsWith("c0.", StringComparison.OrdinalIgnoreCase)
            || ver.StartsWith("rd-", StringComparison.OrdinalIgnoreCase)
            || ver.StartsWith("inf-", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSnapshotVersionId(string ver)
    {
        if (ver.Contains("-pre", StringComparison.OrdinalIgnoreCase)
            || ver.Contains("-rc", StringComparison.OrdinalIgnoreCase)
            || ver.Contains("snapshot", StringComparison.OrdinalIgnoreCase)
            || ver.Contains("combat", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Standard Mojang snapshot pattern: YYwWWx (e.g. 25w06a, 18w49a)
        var wIdx = ver.IndexOf('w', StringComparison.OrdinalIgnoreCase);
        return wIdx == 2 && ver.Length >= 5 && char.IsDigit(ver[0]) && char.IsDigit(ver[1]) && char.IsDigit(ver[3]);
    }

    private static bool IsFabricEraSnapshot(string ver)
    {
        // Pre-releases / RCs of 1.14+ or 26.x+
        var dashIdx = ver.IndexOf('-');
        if (dashIdx > 0 && TryParseModernRelease(ver[..dashIdx], out var major, out var minor, out _))
            return major >= 26 || (major == 1 && minor >= 14);

        // Weekly snapshots YYwWWa: Fabric started at 18w49a
        var wIdx = ver.IndexOf('w', StringComparison.OrdinalIgnoreCase);
        if (wIdx == 2 && ver.Length >= 5 &&
            int.TryParse(ver[..2], out var year) &&
            int.TryParse(ver.Substring(3, 2), out var week))
        {
            return year > 18 || (year == 18 && week >= 49);
        }

        return false;
    }

    private static bool TryParseModernRelease(string ver, out int major, out int minor, out int patch)
    {
        major = 0;
        minor = 0;
        patch = 0;

        if (ver.Contains('-') || ver.Contains(' '))
            return false;

        var parts = ver.Split('.');
        if (parts.Length is < 2 or > 3)
            return false;

        if (!int.TryParse(parts[0], out major) || !int.TryParse(parts[1], out minor))
            return false;

        if (parts.Length == 3 && !int.TryParse(parts[2], out patch))
            return false;

        return true;
    }
}
