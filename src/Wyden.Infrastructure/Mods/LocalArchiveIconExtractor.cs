using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wyden.Infrastructure.Mods;

public static class LocalArchiveIconExtractor
{
    private static readonly Regex TomlLogoFileRegex = new(
        @"logoFile\s*=\s*[""']([^""']+)[""']",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TomlModIdRegex = new(
        @"^\s*modId\s*=\s*[""']([^""']+)[""']",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp"
    };

    private sealed record CachedArchiveIcon(string? IconPath, string? DisplayName);

    // Negative + positive session cache keyed by "fullPath|size|mtimeTicks" so iconless JARs are scanned only once
    private static readonly ConcurrentDictionary<string, CachedArchiveIcon> ResolvedCache = new(StringComparer.OrdinalIgnoreCase);

    public static string? TryExtractIconToCache(string archiveOrDirPath, string cacheDirectory, out string? parsedDisplayName)
    {
        parsedDisplayName = null;
        if (string.IsNullOrWhiteSpace(archiveOrDirPath))
            return null;

        if (Directory.Exists(archiveOrDirPath))
        {
            var packPng = Path.Combine(archiveOrDirPath, "pack.png");
            return File.Exists(packPng) ? packPng : null;
        }

        if (!File.Exists(archiveOrDirPath))
            return null;

        FileInfo fi;
        try
        {
            fi = new FileInfo(archiveOrDirPath);
        }
        catch
        {
            return null;
        }

        var stampKey = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        if (ResolvedCache.TryGetValue(stampKey, out var cached))
        {
            if (cached.IconPath is null || File.Exists(cached.IconPath))
            {
                parsedDisplayName = cached.DisplayName;
                return cached.IconPath;
            }
        }

        var extracted = ExtractFromArchiveCore(fi.FullName, stampKey, cacheDirectory, out parsedDisplayName, out var transientFailure);
        if (!transientFailure)
        {
            if (ResolvedCache.Count > 1024)
                ResolvedCache.Clear();
            ResolvedCache[stampKey] = new CachedArchiveIcon(extracted, parsedDisplayName);
        }
        return extracted;
    }

    public static string? TryExtractIconToCache(string archiveOrDirPath, string cacheDirectory) =>
        TryExtractIconToCache(archiveOrDirPath, cacheDirectory, out _);

    private static string? ExtractFromArchiveCore(
        string archivePath,
        string stampKey,
        string cacheDirectory,
        out string? parsedDisplayName,
        out bool transientFailure)
    {
        parsedDisplayName = null;
        transientFailure = false;
        try
        {
            var extractDir = Path.Combine(cacheDirectory, "archive-icons");
            Directory.CreateDirectory(extractDir);
            var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(stampKey))).ToLowerInvariant()[..20];

            var isZipPack = archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                            archivePath.EndsWith(".zip.disabled", StringComparison.OrdinalIgnoreCase);

            // Fast disk-cache hit check before opening the ZIP when display name is not needed (zip packs)
            string? diskCachedPath = null;
            foreach (var ext in SupportedImageExtensions)
            {
                var candidate = Path.Combine(extractDir, $"{hash}{ext}");
                if (File.Exists(candidate))
                {
                    diskCachedPath = candidate;
                    break;
                }
            }

            if (diskCachedPath is not null && isZipPack)
                return diskCachedPath;

            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

            ZipArchiveEntry? imgEntry = isZipPack
                ? FindPackIconEntry(zip)
                : FindModIconEntry(zip, out parsedDisplayName);

            if (diskCachedPath is not null)
                return diskCachedPath;

            if (imgEntry is null || imgEntry.Length < 64 || imgEntry.Length > 4 * 1024 * 1024)
                return null;

            var extOut = Path.GetExtension(imgEntry.Name);
            if (string.IsNullOrWhiteSpace(extOut) || !SupportedImageExtensions.Contains(extOut))
                extOut = ".png";

            var outPath = Path.Combine(extractDir, $"{hash}{extOut.ToLowerInvariant()}");
            var tempPath = $"{outPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var src = imgEntry.Open())
                using (var dst = File.Create(tempPath))
                    src.CopyTo(dst);

                File.Move(tempPath, outPath, overwrite: true);
                return outPath;
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
            }
        }
        catch (IOException)
        {
            transientFailure = true;
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            transientFailure = true;
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static ZipArchiveEntry? FindPackIconEntry(ZipArchive zip)
    {
        var rootPack = FindEntryIgnoreCase(zip, "pack.png");
        if (rootPack is not null)
            return rootPack;

        // Some packs wrap everything inside a single top-level folder
        foreach (var entry in zip.Entries)
        {
            var norm = NormalizeEntryPath(entry.FullName);
            if (norm.EndsWith("/pack.png", StringComparison.OrdinalIgnoreCase) &&
                norm.Count(c => c == '/') == 1)
            {
                return entry;
            }
        }

        return null;
    }

    private static ZipArchiveEntry? FindModIconEntry(ZipArchive zip, out string? parsedDisplayName)
    {
        parsedDisplayName = null;
        var candidatePaths = new List<string>();
        string? discoveredModId = null;

        // Quilt: quilt.mod.json -> quilt_loader.metadata.icon
        var quiltEntry = FindEntryIgnoreCase(zip, "quilt.mod.json");
        if (quiltEntry is not null)
        {
            try
            {
                using var sr = new StreamReader(quiltEntry.Open(), Encoding.UTF8);
                using var doc = JsonDocument.Parse(sr.ReadToEnd(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (doc.RootElement.TryGetProperty("quilt_loader", out var ql) && ql.ValueKind == JsonValueKind.Object)
                {
                    if (ql.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                        discoveredModId = idEl.GetString();
                    if (ql.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
                    {
                        if (meta.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                            parsedDisplayName ??= nameEl.GetString();
                        if (meta.TryGetProperty("icon", out var iconEl))
                            AddJsonIconCandidates(iconEl, candidatePaths);
                    }
                }
            }
            catch { /* ignore malformed json */ }
        }

        // Fabric: fabric.mod.json -> icon
        var fabricEntry = FindEntryIgnoreCase(zip, "fabric.mod.json");
        if (fabricEntry is not null)
        {
            try
            {
                using var sr = new StreamReader(fabricEntry.Open(), Encoding.UTF8);
                using var doc = JsonDocument.Parse(sr.ReadToEnd(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    discoveredModId ??= idEl.GetString();
                if (root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                    parsedDisplayName ??= nameEl.GetString();
                if (root.TryGetProperty("icon", out var iconEl))
                    AddJsonIconCandidates(iconEl, candidatePaths);
            }
            catch { /* ignore malformed json */ }
        }

        // NeoForge / Forge: META-INF/neoforge.mods.toml or META-INF/mods.toml -> logoFile
        var tomlEntry = FindEntryIgnoreCase(zip, "META-INF/neoforge.mods.toml") ?? FindEntryIgnoreCase(zip, "META-INF/mods.toml");
        if (tomlEntry is not null)
        {
            try
            {
                using var sr = new StreamReader(tomlEntry.Open(), Encoding.UTF8);
                var text = sr.ReadToEnd();
                var idMatch = TomlModIdRegex.Match(text);
                if (idMatch.Success)
                    discoveredModId ??= idMatch.Groups[1].Value.Trim();

                foreach (Match match in TomlLogoFileRegex.Matches(text))
                {
                    var logo = match.Groups[1].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(logo))
                    {
                        candidatePaths.Add(logo);
                        if (!logo.Contains('/') && !string.IsNullOrWhiteSpace(discoveredModId))
                            candidatePaths.Add($"assets/{discoveredModId}/{logo}");
                    }
                }
            }
            catch { /* ignore malformed toml */ }
        }

        // Legacy Forge: mcmod.info -> logoFile
        var mcmodEntry = FindEntryIgnoreCase(zip, "mcmod.info");
        if (mcmodEntry is not null)
        {
            try
            {
                using var sr = new StreamReader(mcmodEntry.Open(), Encoding.UTF8);
                using var doc = JsonDocument.Parse(sr.ReadToEnd(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var listEl = doc.RootElement.ValueKind == JsonValueKind.Array
                    ? doc.RootElement
                    : (doc.RootElement.TryGetProperty("modList", out var ml) && ml.ValueKind == JsonValueKind.Array ? ml : default);

                if (listEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in listEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        if (item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                            parsedDisplayName ??= n.GetString();
                        if (item.TryGetProperty("logoFile", out var lf) && lf.ValueKind == JsonValueKind.String)
                        {
                            var logo = lf.GetString();
                            if (!string.IsNullOrWhiteSpace(logo))
                                candidatePaths.Add(logo);
                        }
                    }
                }
            }
            catch { /* ignore malformed mcmod.info */ }
        }

        // Try declared paths first (exact, then case-insensitive)
        foreach (var raw in candidatePaths)
        {
            var clean = NormalizeEntryPath(raw);
            if (string.IsNullOrWhiteSpace(clean)) continue;

            var found = FindEntryIgnoreCase(zip, clean);
            if (IsValidImageEntry(found))
                return found;
        }

        // Fallback probe for common mod icon locations inside the JAR
        string[] commonRoots = ["icon.png", "logo.png", "pack.png"];
        foreach (var rootName in commonRoots)
        {
            var found = FindEntryIgnoreCase(zip, rootName);
            if (IsValidImageEntry(found))
                return found;
        }

        if (!string.IsNullOrWhiteSpace(discoveredModId))
        {
            foreach (var name in new[] { $"assets/{discoveredModId}/icon.png", $"assets/{discoveredModId}/logo.png" })
            {
                var found = FindEntryIgnoreCase(zip, name);
                if (IsValidImageEntry(found))
                    return found;
            }
        }

        foreach (var entry in zip.Entries)
        {
            var norm = NormalizeEntryPath(entry.FullName);
            if (!norm.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)) continue;
            if (norm.Count(c => c == '/') != 2) continue;
            if ((norm.EndsWith("/icon.png", StringComparison.OrdinalIgnoreCase) ||
                 norm.EndsWith("/logo.png", StringComparison.OrdinalIgnoreCase)) &&
                IsValidImageEntry(entry))
            {
                return entry;
            }
        }

        return null;
    }

    private static void AddJsonIconCandidates(JsonElement iconEl, List<string> targets)
    {
        if (iconEl.ValueKind == JsonValueKind.String)
        {
            var s = iconEl.GetString();
            if (!string.IsNullOrWhiteSpace(s))
                targets.Add(s);
        }
        else if (iconEl.ValueKind == JsonValueKind.Object)
        {
            var ordered = new List<(int Size, string Path)>();
            foreach (var prop in iconEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                var val = prop.Value.GetString();
                if (string.IsNullOrWhiteSpace(val)) continue;
                _ = int.TryParse(prop.Name, out var size);
                ordered.Add((size, val));
            }

            foreach (var item in ordered.OrderByDescending(x => x.Size))
                targets.Add(item.Path);
        }
    }

    private static ZipArchiveEntry? FindEntryIgnoreCase(ZipArchive zip, string relativePath)
    {
        var clean = NormalizeEntryPath(relativePath);
        var exact = zip.GetEntry(clean);
        if (exact is not null)
            return exact;

        foreach (var entry in zip.Entries)
        {
            if (string.Equals(NormalizeEntryPath(entry.FullName), clean, StringComparison.OrdinalIgnoreCase))
                return entry;
        }

        return null;
    }

    private static bool IsValidImageEntry(ZipArchiveEntry? entry)
    {
        if (entry is null || entry.Length < 64 || entry.Length > 4 * 1024 * 1024)
            return false;

        var ext = Path.GetExtension(entry.Name);
        return SupportedImageExtensions.Contains(ext);
    }

    private static string NormalizeEntryPath(string raw)
    {
        var s = raw.Replace('\\', '/').Trim();
        while (s.StartsWith("./", StringComparison.Ordinal))
            s = s[2..];
        return s.TrimStart('/');
    }
}
