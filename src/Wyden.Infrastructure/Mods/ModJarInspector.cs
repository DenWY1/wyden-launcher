using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;

namespace Wyden.Infrastructure.Mods;

/// <summary>
/// Читает метаданные и обязательные зависимости непосредственно из локальных .jar / .jar.disabled модов:
/// Fabric (fabric.mod.json + вложенные META-INF/jars), Quilt (quilt.mod.json),
/// NeoForge (META-INF/neoforge.mods.toml), Forge (META-INF/mods.toml) и Legacy Forge (mcmod.info).
/// </summary>
internal static class ModJarInspector
{
    private static readonly HashSet<string> BuiltInRuntimeIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "minecraft",
        "java",
        "fabricloader",
        "fabric-loader",
        "forge",
        "neoforge",
        "fml",
        "mcp",
        "mixinextras",
        "quilt_loader"
    };

    private static readonly Regex TomlKeyValueRegex = new(
        @"^\s*([A-Za-z0-9_.-]+)\s*=\s*(.+?)\s*$",
        RegexOptions.Compiled);

    public static ParsedModMetadata Inspect(string jarFilePath)
    {
        try
        {
            using var fs = new FileStream(jarFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

            var manifestVersion = ReadManifestImplementationVersion(zip);

            var quiltEntry = zip.GetEntry("quilt.mod.json");
            if (quiltEntry is not null)
                return ParseQuiltModJson(zip, quiltEntry);

            var fabricEntry = zip.GetEntry("fabric.mod.json");
            if (fabricEntry is not null)
                return ParseFabricModJson(zip, fabricEntry);

            var neoToml = zip.GetEntry("META-INF/neoforge.mods.toml");
            if (neoToml is not null)
                return ParseModsToml(neoToml, manifestVersion, isNeoForge: true);

            var forgeToml = zip.GetEntry("META-INF/mods.toml");
            if (forgeToml is not null)
                return ParseModsToml(forgeToml, manifestVersion, isNeoForge: false);

            var mcmodInfo = zip.GetEntry("mcmod.info");
            if (mcmodInfo is not null)
                return ParseLegacyMcmodInfo(mcmodInfo);
        }
        catch
        {
            // Non-standard or corrupted archive — gracefully fall back to filename
        }

        return new ParsedModMetadata(null, null, null, null, [], []);
    }

    private static ParsedModMetadata ParseQuiltModJson(ZipArchive zip, ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        var json = reader.ReadToEnd();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        if (!root.TryGetProperty("quilt_loader", out var ql) || ql.ValueKind != JsonValueKind.Object)
        {
            var fabricFallback = zip.GetEntry("fabric.mod.json");
            return fabricFallback is not null
                ? ParseFabricModJson(zip, fabricFallback)
                : new ParsedModMetadata(null, null, null, null, [], []);
        }

        var id = GetString(ql, "id");
        var version = GetString(ql, "version");
        string? name = null;
        string? description = null;
        if (ql.TryGetProperty("metadata", out var metaEl) && metaEl.ValueKind == JsonValueKind.Object)
        {
            name = GetString(metaEl, "name");
            description = GetString(metaEl, "description");
        }

        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(id))
            provided.Add(id);

        if (ql.TryGetProperty("provides", out var provEl) && provEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in provEl.EnumerateArray())
            {
                if (p.ValueKind == JsonValueKind.String)
                {
                    var pv = p.GetString();
                    if (!string.IsNullOrWhiteSpace(pv)) provided.Add(pv);
                }
                else if (p.ValueKind == JsonValueKind.Object)
                {
                    var pv = GetString(p, "id");
                    if (!string.IsNullOrWhiteSpace(pv)) provided.Add(pv);
                }
            }
        }

        IndexNestedJarIds(zip, provided);

        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ql.TryGetProperty("depends", out var depEl) && depEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in depEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var depId = item.GetString();
                    if (!string.IsNullOrWhiteSpace(depId) && !BuiltInRuntimeIds.Contains(depId) && !provided.Contains(depId))
                        required.Add(depId);
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    var isOptional = item.TryGetProperty("optional", out var optEl) && optEl.ValueKind == JsonValueKind.True;
                    if (isOptional) continue;
                    var depId = GetString(item, "id");
                    if (!string.IsNullOrWhiteSpace(depId) && !BuiltInRuntimeIds.Contains(depId) && !provided.Contains(depId))
                        required.Add(depId);
                }
            }
        }

        return new ParsedModMetadata(id, name, version, description, provided.ToList(), required.ToList());
    }

    private static void IndexNestedJarIds(ZipArchive zip, HashSet<string> provided)
    {
        foreach (var nestedEntry in zip.Entries)
        {
            var full = nestedEntry.FullName.Replace('\\', '/');
            if (!full.StartsWith("META-INF/jars/", StringComparison.OrdinalIgnoreCase) ||
                !full.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                using var ms = new MemoryStream();
                using (var nes = nestedEntry.Open())
                    nes.CopyTo(ms);
                ms.Position = 0;

                using var nestedZip = new ZipArchive(ms, ZipArchiveMode.Read);
                var nestedQmj = nestedZip.GetEntry("quilt.mod.json");
                if (nestedQmj is not null)
                {
                    using var qr = new StreamReader(nestedQmj.Open(), Encoding.UTF8);
                    using var qdoc = JsonDocument.Parse(qr.ReadToEnd(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                    if (qdoc.RootElement.TryGetProperty("quilt_loader", out var nql))
                    {
                        var qid = GetString(nql, "id");
                        if (!string.IsNullOrWhiteSpace(qid)) provided.Add(qid);
                    }
                }

                var nestedFmj = nestedZip.GetEntry("fabric.mod.json");
                if (nestedFmj is not null)
                {
                    using var nr = new StreamReader(nestedFmj.Open(), Encoding.UTF8);
                    using var ndoc = JsonDocument.Parse(nr.ReadToEnd(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                    var nestedId = GetString(ndoc.RootElement, "id");
                    if (!string.IsNullOrWhiteSpace(nestedId))
                        provided.Add(nestedId);
                }
            }
            catch
            {
                // Ignore malformed nested jar
            }
        }
    }

    private static ParsedModMetadata ParseFabricModJson(ZipArchive zip, ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        var json = reader.ReadToEnd();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;

        var id = GetString(root, "id");
        var name = GetString(root, "name");
        var version = GetString(root, "version");
        var description = GetString(root, "description");

        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(id))
            provided.Add(id);

        if (root.TryGetProperty("provides", out var provEl) && provEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in provEl.EnumerateArray())
            {
                var pv = p.GetString();
                if (!string.IsNullOrWhiteSpace(pv))
                    provided.Add(pv);
            }
        }

        // Also index embedded JiJ (Jar-in-Jar) mod IDs (critical for Fabric API & bundled library mods)
        IndexNestedJarIds(zip, provided);

        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("depends", out var depEl) && depEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in depEl.EnumerateObject())
            {
                if (!BuiltInRuntimeIds.Contains(prop.Name) && !provided.Contains(prop.Name))
                    required.Add(prop.Name);
            }
        }

        return new ParsedModMetadata(id, name, version, description, provided.ToList(), required.ToList());
    }

    private static ParsedModMetadata ParseModsToml(ZipArchiveEntry entry, string? manifestVersion, bool isNeoForge)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        var lines = reader.ReadToEnd().Split(['\r', '\n']);

        string? modId = null;
        string? displayName = null;
        string? version = null;
        string? description = null;
        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var currentSection = string.Empty;
        string? depModId = null;
        bool? depMandatory = null;
        string? depType = null;
        string? depSide = null;

        void FlushDependency()
        {
            if (string.IsNullOrWhiteSpace(depModId))
                return;

            var isRequired = isNeoForge
                ? string.Equals(depType, "required", StringComparison.OrdinalIgnoreCase) || depMandatory == true
                : depMandatory == true || string.Equals(depType, "required", StringComparison.OrdinalIgnoreCase);

            var isServerOnly = string.Equals(depSide, "SERVER", StringComparison.OrdinalIgnoreCase);

            if (isRequired && !isServerOnly && !BuiltInRuntimeIds.Contains(depModId))
                required.Add(depModId);

            depModId = null;
            depMandatory = null;
            depType = null;
            depSide = null;
        }

        var inMultilineDesc = false;
        var descBuilder = new StringBuilder();

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();

            if (inMultilineDesc)
            {
                var endIdx = line.IndexOf("'''", StringComparison.Ordinal);
                if (endIdx < 0) endIdx = line.IndexOf("\"\"\"", StringComparison.Ordinal);
                if (endIdx >= 0)
                {
                    descBuilder.Append(line[..endIdx]);
                    description ??= descBuilder.ToString().Trim();
                    inMultilineDesc = false;
                }
                else
                {
                    descBuilder.AppendLine(line);
                }
                continue;
            }

            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;

            if (line.StartsWith("[[") && line.EndsWith("]]"))
            {
                if (currentSection.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase))
                    FlushDependency();

                currentSection = line[2..^2].Trim().Trim('"', '\'');
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (currentSection.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase))
                    FlushDependency();

                currentSection = line[1..^1].Trim().Trim('"', '\'');
                continue;
            }

            // Strip inline comments outside quotes
            var cleanLine = StripTomlInlineComment(line);
            var match = TomlKeyValueRegex.Match(cleanLine);
            if (!match.Success)
                continue;

            var key = match.Groups[1].Value;
            var rawVal = match.Groups[2].Value.Trim();

            if (currentSection.Equals("mods", StringComparison.OrdinalIgnoreCase))
            {
                if (key.Equals("description", StringComparison.OrdinalIgnoreCase) &&
                    (rawVal.StartsWith("'''", StringComparison.Ordinal) || rawVal.StartsWith("\"\"\"", StringComparison.Ordinal)))
                {
                    var delim = rawVal[..3];
                    var afterOpen = rawVal[3..];
                    var closeIdx = afterOpen.IndexOf(delim, StringComparison.Ordinal);
                    if (closeIdx >= 0)
                    {
                        description ??= afterOpen[..closeIdx].Trim();
                    }
                    else
                    {
                        descBuilder.Clear();
                        if (!string.IsNullOrWhiteSpace(afterOpen)) descBuilder.AppendLine(afterOpen);
                        inMultilineDesc = true;
                    }
                    continue;
                }

                var unquoted = UnquoteToml(rawVal);
                switch (key.ToLowerInvariant())
                {
                    case "modid":
                        modId ??= unquoted;
                        if (!string.IsNullOrWhiteSpace(unquoted)) provided.Add(unquoted);
                        break;
                    case "displayname":
                        displayName ??= unquoted;
                        break;
                    case "version":
                        version ??= unquoted == "${file.jarVersion}" ? manifestVersion : unquoted;
                        break;
                    case "description":
                        description ??= unquoted;
                        break;
                }
            }
            else if (currentSection.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase))
            {
                var unquoted = UnquoteToml(rawVal);
                switch (key.ToLowerInvariant())
                {
                    case "modid":
                        depModId = unquoted;
                        break;
                    case "mandatory":
                        if (bool.TryParse(unquoted, out var b)) depMandatory = b;
                        break;
                    case "type":
                        depType = unquoted;
                        break;
                    case "side":
                        depSide = unquoted;
                        break;
                }
            }
        }

        if (currentSection.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase))
            FlushDependency();

        required.ExceptWith(provided);
        return new ParsedModMetadata(modId, displayName, version, description, provided.ToList(), required.ToList());
    }

    private static ParsedModMetadata ParseLegacyMcmodInfo(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        var json = reader.ReadToEnd();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

        JsonElement firstMod = default;
        if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
        {
            firstMod = doc.RootElement[0];
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                 doc.RootElement.TryGetProperty("modList", out var ml) &&
                 ml.ValueKind == JsonValueKind.Array &&
                 ml.GetArrayLength() > 0)
        {
            firstMod = ml[0];
        }

        if (firstMod.ValueKind != JsonValueKind.Object)
            return new ParsedModMetadata(null, null, null, null, [], []);

        var id = GetString(firstMod, "modid");
        var name = GetString(firstMod, "name");
        var version = GetString(firstMod, "version");
        var description = GetString(firstMod, "description");

        var provided = new List<string>();
        if (!string.IsNullOrWhiteSpace(id)) provided.Add(id);

        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (firstMod.TryGetProperty("requiredMods", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in reqEl.EnumerateArray())
            {
                var raw = r.GetString();
                if (string.IsNullOrWhiteSpace(raw)) continue;
                // Legacy Forge format can be "required-after:codechickenlib@[3.2,)" -> extract ID
                var cleaned = raw.Contains(':') ? raw[(raw.IndexOf(':') + 1)..] : raw;
                var atIdx = cleaned.IndexOf('@');
                if (atIdx > 0) cleaned = cleaned[..atIdx];
                cleaned = cleaned.Trim();
                if (!string.IsNullOrWhiteSpace(cleaned) && !BuiltInRuntimeIds.Contains(cleaned))
                    required.Add(cleaned);
            }
        }

        return new ParsedModMetadata(id, name, version, description, provided, required.ToList());
    }

    private static string? ReadManifestImplementationVersion(ZipArchive zip)
    {
        var manifest = zip.GetEntry("META-INF/MANIFEST.MF");
        if (manifest is null) return null;

        using var reader = new StreamReader(manifest.Open(), Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("Implementation-Version:", StringComparison.OrdinalIgnoreCase))
                return line["Implementation-Version:".Length..].Trim();
        }

        return null;
    }

    private static string? GetString(JsonElement el, string propName) =>
        el.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static string StripTomlInlineComment(string line)
    {
        var inDouble = false;
        var inSingle = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"' && !inSingle && (i == 0 || line[i - 1] != '\\')) inDouble = !inDouble;
            else if (ch == '\'' && !inDouble) inSingle = !inSingle;
            else if (ch == '#' && !inDouble && !inSingle) return line[..i].TrimEnd();
        }
        return line;
    }

    private static string UnquoteToml(string val)
    {
        if (val.Length >= 2 && ((val.StartsWith('"') && val.EndsWith('"')) || (val.StartsWith('\'') && val.EndsWith('\''))))
            return val[1..^1];
        return val;
    }
}
