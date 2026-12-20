using System.IO.Compression;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Catalog;

/// <summary>
/// Evaluates Fabric SemVer dependency ranges (fabric.mod.json depends/breaks/conflicts/provides + nested META-INF/jars)
/// and resolves cross-mod version constraints (such as Sodium ↔ Iris Shaders ↔ Sodium Extra ↔ Indium)
/// so instance upgrades, mod updates, and catalog installs produce a launchable, conflict-free mod set.
/// </summary>
public static class ModUpgradeConflictResolver
{
    public sealed record FabricJarConstraints(
        string ModId,
        string Version,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Depends,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Breaks,
        IReadOnlyDictionary<string, string>? ProvidedVersions = null);

    public sealed record ResolvedModSelection(
        string Key,
        ModVersionFile? SelectedVersion,
        bool MarkedIncompatible,
        string? ResolutionNote);

    public enum FabricViolationKind
    {
        MinecraftVersionMismatch,
        LoaderVersionMismatch,
        ModDependencyVersionMismatch,
        ModBreaksConflict
    }

    public sealed record FabricConstraintViolation(
        FabricViolationKind Kind,
        int SourceIndex,
        int TargetIndex,
        string TargetModId,
        IReadOnlyList<string> Predicates,
        string ActualVersion);

    /// <summary>
    /// Orders candidate versions so stable releases are preferred over betas/alphas, newest first within each tier.
    /// </summary>
    public static List<ModVersionFile> OrderCandidatesForUpgrade(IEnumerable<ModVersionFile> candidates) =>
        candidates
            .OrderBy(v => GetChannelPriority(v.VersionType))
            .ThenByDescending(v => v.PublishedAt)
            .ToList();

    private static int GetChannelPriority(string? versionType) => versionType?.ToLowerInvariant() switch
    {
        "release" => 0,
        "beta" => 1,
        "alpha" => 2,
        _ => 0
    };

    /// <summary>
    /// Returns structural importance weight for deciding which mod to preserve when an unresolvable conflict forces auto-disable.
    /// Core libraries and primary rendering engines are preserved ahead of auxiliary add-ons.
    /// </summary>
    public static int GetModKeepPriority(string? modId) => (modId ?? string.Empty).ToLowerInvariant() switch
    {
        "fabric-api" or "fabric" or "quilted_fabric_api" => 100,
        "fabric-language-kotlin" or "architectury" or "cloth-config" or "cloth-config2" or "yet_another_config_lib_v3" => 90,
        "sodium" or "embeddium" or "lithium" => 80,
        "iris" or "oculus" => 75,
        "indium" or "sodium-extra" or "reeses-sodium-options" => 30,
        _ => 50
    };

    /// <summary>
    /// Resolves Modrinth/CurseForge version_id pins and Incompatible edges across all mods being upgraded.
    /// Guarantees that if Mod A (e.g. Iris Shaders) pins a specific VersionId of Mod B (e.g. Sodium),
    /// or if Mod B marks Mod C (e.g. Indium) as Incompatible, the resulting selection is mutually consistent.
    /// </summary>
    public static Dictionary<string, ResolvedModSelection> ResolveMetadataConstraints(
        IReadOnlyDictionary<string, IReadOnlyList<ModVersionFile>> candidatesByKey,
        IReadOnlyDictionary<string, string> displayNameByKey,
        List<string> conflictNotes)
    {
        var selectedIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var disabledKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var notesByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, list) in candidatesByKey)
        {
            if (list.Count > 0)
                selectedIdx[key] = 0;
        }

        // Map (Platform, ProjectId) -> key for fast cross-mod lookups
        var keyByProj = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, list) in candidatesByKey)
        {
            var first = list.FirstOrDefault();
            if (first is not null && !string.IsNullOrWhiteSpace(first.ProjectId))
                keyByProj[$"{first.Platform}:{first.ProjectId}"] = key;
        }

        // Fixed-point constraint relaxation (up to 16 passes — converges in 1–3 passes in practice)
        for (var pass = 0; pass < 16; pass++)
        {
            var changed = false;

            // Pass A: Enforce explicit Required VersionId pins (e.g., Iris -> exact Sodium version_id)
            foreach (var (modKey, list) in candidatesByKey)
            {
                if (disabledKeys.Contains(modKey) || !selectedIdx.TryGetValue(modKey, out var idx) || idx >= list.Count)
                    continue;

                var chosen = list[idx];
                foreach (var dep in chosen.Dependencies)
                {
                    if (dep.DependencyType != ModDependencyType.Required ||
                        string.IsNullOrWhiteSpace(dep.ProjectId) ||
                        string.IsNullOrWhiteSpace(dep.VersionId))
                    {
                        continue;
                    }

                    var depLookupKey = $"{chosen.Platform}:{dep.ProjectId}";
                    if (!keyByProj.TryGetValue(depLookupKey, out var depModKey) || disabledKeys.Contains(depModKey))
                        continue;

                    if (!candidatesByKey.TryGetValue(depModKey, out var depCandidates) || depCandidates.Count == 0)
                        continue;

                    var currentDepVer = depCandidates[selectedIdx[depModKey]];
                    if (string.Equals(currentDepVer.VersionId, dep.VersionId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var pinnedIdx = -1;
                    for (var c = 0; c < depCandidates.Count; c++)
                    {
                        if (string.Equals(depCandidates[c].VersionId, dep.VersionId, StringComparison.OrdinalIgnoreCase))
                        {
                            pinnedIdx = c;
                            break;
                        }
                    }

                    if (pinnedIdx >= 0)
                    {
                        selectedIdx[depModKey] = pinnedIdx;
                        var modName = displayNameByKey.GetValueOrDefault(modKey, modKey);
                        var depName = displayNameByKey.GetValueOrDefault(depModKey, depModKey);
                        var note = $"Подобрана совместимая версия {depName} ({depCandidates[pinnedIdx].VersionNumber}) для {modName}";
                        notesByKey[depModKey] = note;
                        if (!conflictNotes.Contains(note, StringComparer.Ordinal))
                            conflictNotes.Add(note);
                        changed = true;
                    }
                    else if (idx + 1 < list.Count)
                    {
                        selectedIdx[modKey] = idx + 1;
                        changed = true;
                        break;
                    }
                }
            }

            // Pass B: Resolve Incompatible edges (e.g., Sodium 0.6+ declares Indium as Incompatible)
            foreach (var (modKey, list) in candidatesByKey)
            {
                if (disabledKeys.Contains(modKey) || !selectedIdx.TryGetValue(modKey, out var idx) || idx >= list.Count)
                    continue;

                var chosen = list[idx];
                foreach (var dep in chosen.Dependencies)
                {
                    if (dep.DependencyType != ModDependencyType.Incompatible || string.IsNullOrWhiteSpace(dep.ProjectId))
                        continue;

                    var incLookupKey = $"{chosen.Platform}:{dep.ProjectId}";
                    if (!keyByProj.TryGetValue(incLookupKey, out var incModKey) || disabledKeys.Contains(incModKey))
                        continue;

                    if (!string.IsNullOrWhiteSpace(dep.VersionId) &&
                        candidatesByKey.TryGetValue(incModKey, out var incCandidates))
                    {
                        var curInc = incCandidates[selectedIdx[incModKey]];
                        if (!string.Equals(curInc.VersionId, dep.VersionId, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var altIdx = -1;
                        for (var c = 0; c < incCandidates.Count; c++)
                        {
                            if (!string.Equals(incCandidates[c].VersionId, dep.VersionId, StringComparison.OrdinalIgnoreCase))
                            {
                                altIdx = c;
                                break;
                            }
                        }

                        if (altIdx >= 0)
                        {
                            selectedIdx[incModKey] = altIdx;
                            changed = true;
                            continue;
                        }
                    }

                    disabledKeys.Add(incModKey);
                    var modName = displayNameByKey.GetValueOrDefault(modKey, modKey);
                    var incName = displayNameByKey.GetValueOrDefault(incModKey, incModKey);
                    var note = $"{incName} несовместим с {modName} на целевой версии — будет отключён";
                    notesByKey[incModKey] = note;
                    if (!conflictNotes.Contains(note, StringComparer.Ordinal))
                        conflictNotes.Add(note);
                    changed = true;
                }
            }

            if (!changed)
                break;
        }

        var result = new Dictionary<string, ResolvedModSelection>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, list) in candidatesByKey)
        {
            if (disabledKeys.Contains(key))
            {
                result[key] = new ResolvedModSelection(key, null, MarkedIncompatible: true, notesByKey.GetValueOrDefault(key));
            }
            else if (selectedIdx.TryGetValue(key, out var idx) && idx < list.Count)
            {
                result[key] = new ResolvedModSelection(key, list[idx], MarkedIncompatible: false, notesByKey.GetValueOrDefault(key));
            }
            else
            {
                result[key] = new ResolvedModSelection(key, null, MarkedIncompatible: false, notesByKey.GetValueOrDefault(key));
            }
        }

        return result;
    }

    /// <summary>
    /// Validates a full set of active Fabric mods against target Minecraft version, Fabric Loader version,
    /// inter-mod depends, breaks/conflicts, provides aliases, and embedded META-INF/jars libraries.
    /// </summary>
    public static List<FabricConstraintViolation> ValidateFabricModSet(
        IReadOnlyList<FabricJarConstraints?> mods,
        string targetMinecraftVersion,
        string? targetLoaderVersion = null,
        IReadOnlySet<int>? excludedIndices = null)
    {
        var violations = new List<FabricConstraintViolation>();

        // Index all provided mod IDs (primary modId + provides + embedded META-INF/jars) -> (ownerIndex, version)
        var providedIndex = new Dictionary<string, (int OwnerIndex, string Version)>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < mods.Count; i++)
        {
            if (excludedIndices is not null && excludedIndices.Contains(i))
                continue;
            var mod = mods[i];
            if (mod is null)
                continue;

            providedIndex[mod.ModId] = (i, mod.Version);
            if (mod.ProvidedVersions is not null)
            {
                foreach (var (provId, provVer) in mod.ProvidedVersions)
                {
                    if (!providedIndex.ContainsKey(provId))
                        providedIndex[provId] = (i, provVer);
                }
            }
        }

        for (var i = 0; i < mods.Count; i++)
        {
            if (excludedIndices is not null && excludedIndices.Contains(i))
                continue;
            var mod = mods[i];
            if (mod is null)
                continue;

            // 1. Validate depends
            foreach (var (reqId, preds) in mod.Depends)
            {
                if (reqId.Equals("java", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (reqId.Equals("minecraft", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(targetMinecraftVersion) &&
                        !SatisfiesFabricVersionPredicate(targetMinecraftVersion, preds))
                    {
                        violations.Add(new FabricConstraintViolation(
                            FabricViolationKind.MinecraftVersionMismatch,
                            i,
                            -1,
                            "minecraft",
                            preds,
                            targetMinecraftVersion));
                    }
                    continue;
                }

                if (reqId.Equals("fabricloader", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(targetLoaderVersion) &&
                        !SatisfiesFabricVersionPredicate(targetLoaderVersion, preds))
                    {
                        violations.Add(new FabricConstraintViolation(
                            FabricViolationKind.LoaderVersionMismatch,
                            i,
                            -1,
                            "fabricloader",
                            preds,
                            targetLoaderVersion));
                    }
                    continue;
                }

                if (providedIndex.TryGetValue(reqId, out var found) && found.OwnerIndex != i)
                {
                    if (!SatisfiesFabricVersionPredicate(found.Version, preds))
                    {
                        violations.Add(new FabricConstraintViolation(
                            FabricViolationKind.ModDependencyVersionMismatch,
                            i,
                            found.OwnerIndex,
                            reqId,
                            preds,
                            found.Version));
                    }
                }
            }

            // 2. Validate breaks & conflicts
            foreach (var (brokenId, breakPreds) in mod.Breaks)
            {
                if (brokenId.Equals("minecraft", StringComparison.OrdinalIgnoreCase) ||
                    brokenId.Equals("fabricloader", StringComparison.OrdinalIgnoreCase) ||
                    brokenId.Equals("java", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (providedIndex.TryGetValue(brokenId, out var found) && found.OwnerIndex != i)
                {
                    if (SatisfiesFabricVersionPredicate(found.Version, breakPreds))
                    {
                        violations.Add(new FabricConstraintViolation(
                            FabricViolationKind.ModBreaksConflict,
                            i,
                            found.OwnerIndex,
                            brokenId,
                            breakPreds,
                            found.Version));
                    }
                }
            }
        }

        return violations;
    }

    /// <summary>
    /// Reads fabric.mod.json from a local mod .jar (including provides aliases, conflicts, and embedded META-INF/jars/*.jar).
    /// </summary>
    public static FabricJarConstraints? TryReadFabricJarConstraints(string jarPath)
    {
        if (string.IsNullOrWhiteSpace(jarPath) || !File.Exists(jarPath))
            return null;

        try
        {
            using var zip = ZipFile.OpenRead(jarPath);
            var parsed = TryParseFabricJsonFromZip(zip, includeNestedJars: true);
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private static FabricJarConstraints? TryParseFabricJsonFromZip(ZipArchive zip, bool includeNestedJars)
    {
        var entry = zip.GetEntry("fabric.mod.json");
        if (entry is null)
            return null;

        using var stream = entry.Open();
        using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;

        var id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()?.Trim()
            : null;
        var ver = root.TryGetProperty("version", out var verEl) && verEl.ValueKind == JsonValueKind.String
            ? verEl.GetString()?.Trim()
            : null;

        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(ver))
            return null;

        var depends = ParseConstraintMap(root, "depends");
        var breaks = ParseConstraintMap(root, "breaks");
        // Merge Fabric "conflicts" section into breaks so incompatibilities declared there are also respected
        foreach (var (k, v) in ParseConstraintMap(root, "conflicts"))
        {
            if (breaks.TryGetValue(k, out var existing))
                breaks[k] = existing.Concat(v).Distinct(StringComparer.Ordinal).ToList();
            else
                breaks[k] = v;
        }

        var provided = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [id] = ver
        };

        if (root.TryGetProperty("provides", out var provEl) && provEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in provEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var alias = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(alias) && !provided.ContainsKey(alias))
                        provided[alias] = ver;
                }
            }
        }

        // Inspect embedded Jar-in-Jar mods (e.g. fabric-api sub-modules, spruceui, yumi_mc_core)
        if (includeNestedJars && root.TryGetProperty("jars", out var jarsEl) && jarsEl.ValueKind == JsonValueKind.Array)
        {
            var inspected = 0;
            foreach (var jarObj in jarsEl.EnumerateArray())
            {
                if (inspected >= 80) break;
                if (jarObj.ValueKind != JsonValueKind.Object ||
                    !jarObj.TryGetProperty("file", out var fileEl) ||
                    fileEl.ValueKind != JsonValueKind.String)
                    continue;

                var nestedPath = fileEl.GetString()?.TrimStart('/');
                if (string.IsNullOrWhiteSpace(nestedPath))
                    continue;

                var nestedEntry = zip.GetEntry(nestedPath);
                if (nestedEntry is null)
                    continue;

                inspected++;
                try
                {
                    using var ns = nestedEntry.Open();
                    using var ms = new MemoryStream();
                    ns.CopyTo(ms);
                    ms.Position = 0;
                    using var nestedZip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
                    var nestedInfo = TryParseFabricJsonFromZip(nestedZip, includeNestedJars: false);
                    if (nestedInfo is not null)
                    {
                        if (!provided.ContainsKey(nestedInfo.ModId))
                            provided[nestedInfo.ModId] = nestedInfo.Version;
                        if (nestedInfo.ProvidedVersions is not null)
                        {
                            foreach (var (pk, pv) in nestedInfo.ProvidedVersions)
                            {
                                if (!provided.ContainsKey(pk))
                                    provided[pk] = pv;
                            }
                        }
                    }
                }
                catch
                {
                    // Skip malformed nested jars
                }
            }
        }

        return new FabricJarConstraints(id, ver, depends, breaks, provided);
    }

    private static Dictionary<string, IReadOnlyList<string>> ParseConstraintMap(JsonElement root, string propertyName)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty(propertyName, out var obj) || obj.ValueKind != JsonValueKind.Object)
            return map;

        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var s = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    map[prop.Name] = [s];
            }
            else if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                var arr = new List<string>();
                foreach (var item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var s = item.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                            arr.Add(s);
                    }
                }
                if (arr.Count > 0)
                    map[prop.Name] = arr;
            }
        }

        return map;
    }

    /// <summary>
    /// Evaluates Fabric Loader SemVer constraint predicates (OR across list items, AND across space-separated terms).
    /// Supports *, x-ranges (0.6.x, 26.4.x), ^, ~, >=, <=, >, <, =, trailing '-' pre-release wildcards (>=0.9.3-, ~26.4-),
    /// exact versions, and +mc build metadata stripping.
    /// </summary>
    public static bool SatisfiesFabricVersionPredicate(string actualVersion, IReadOnlyList<string> orPredicates)
    {
        if (orPredicates.Count == 0)
            return true;

        var cleanActual = StripBuildMetadata(actualVersion);
        foreach (var clause in orPredicates)
        {
            if (SatisfiesAndClause(cleanActual, clause))
                return true;
        }
        return false;
    }

    private static bool SatisfiesAndClause(string actual, string clause)
    {
        var trimmed = clause.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "*")
            return true;

        var terms = trimmed.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawTerm in terms)
        {
            if (!SatisfiesSingleTerm(actual, rawTerm.Trim()))
                return false;
        }
        return true;
    }

    private static bool SatisfiesSingleTerm(string actual, string term)
    {
        if (string.IsNullOrEmpty(term) || term == "*")
            return true;

        if (term.StartsWith(">=", StringComparison.Ordinal))
            return CompareFabricSemVer(actual, term[2..]) >= 0;

        if (term.StartsWith("<=", StringComparison.Ordinal))
            return CompareFabricSemVer(actual, term[2..]) <= 0;

        if (term.StartsWith('>') && !term.StartsWith(">=", StringComparison.Ordinal))
            return CompareFabricSemVer(actual, term[1..]) > 0;

        if (term.StartsWith('<') && !term.StartsWith("<=", StringComparison.Ordinal))
            return CompareFabricSemVer(actual, term[1..]) < 0;

        if (term.StartsWith('='))
            return CompareFabricSemVer(actual, term[1..]) == 0;

        if (term.StartsWith('^'))
        {
            var baseStr = StripBuildMetadata(term[1..]);
            var (maj, min, _, _, _) = ParseCoreVersion(baseStr);
            if (CompareFabricSemVer(actual, baseStr) < 0)
                return false;
            // Fabric Loader: ^1.2.3 -> <2.0.0- ; ^0.9.2 -> <0.10.0-
            var upper = maj > 0 ? $"{maj + 1}.0.0-" : $"0.{min + 1}.0-";
            return CompareFabricSemVer(actual, upper) < 0;
        }

        if (term.StartsWith('~'))
        {
            var baseStr = StripBuildMetadata(term[1..]);
            var (maj, min, _, _, compCount) = ParseCoreVersion(baseStr);
            if (CompareFabricSemVer(actual, baseStr) < 0)
                return false;
            // Fabric Loader: ~26.4 or ~26.4- or ~26.4.0 -> <26.5.0- ; ~26 -> <27.0.0-
            var upper = compCount <= 1 ? $"{maj + 1}.0.0-" : $"{maj}.{min + 1}.0-";
            return CompareFabricSemVer(actual, upper) < 0;
        }

        // Wildcard ranges like 0.9.x, 26.4.x, 0.6.*, 26.x
        if (term.EndsWith(".x", StringComparison.OrdinalIgnoreCase) ||
            term.EndsWith(".*", StringComparison.Ordinal))
        {
            var prefix = term[..^2];
            var (aMaj, aMin, _, _, _) = ParseCoreVersion(actual);
            var parts = prefix.Split('.');
            if (parts.Length == 1 && int.TryParse(parts[0], out var pMaj))
                return aMaj == pMaj;
            if (parts.Length >= 2 && int.TryParse(parts[0], out var pMaj2) && int.TryParse(parts[1], out var pMin2))
                return aMaj == pMaj2 && aMin == pMin2;
            return true;
        }

        return CompareFabricSemVer(actual, term) == 0;
    }

    /// <summary>
    /// Compares two Fabric SemVer strings, honoring Fabric's trailing '-' syntax (e.g. "0.9.3-" &lt; "0.9.3-alpha.1" &lt; "0.9.3").
    /// </summary>
    public static int CompareFabricSemVer(string left, string right)
    {
        var l = StripBuildMetadata(left);
        var r = StripBuildMetadata(right);

        var lOpenPre = l.EndsWith('-');
        var rOpenPre = r.EndsWith('-');

        if (!lOpenPre && !rOpenPre)
            return SemanticVersionComparer.Compare(l, r);

        var (lMaj, lMin, lPat, lPre, _) = ParseCoreVersion(l);
        var (rMaj, rMin, rPat, rPre, _) = ParseCoreVersion(r);

        var cmp = lMaj.CompareTo(rMaj);
        if (cmp != 0) return cmp;
        cmp = lMin.CompareTo(rMin);
        if (cmp != 0) return cmp;
        cmp = lPat.CompareTo(rPat);
        if (cmp != 0) return cmp;

        // Same major.minor.patch: trailing '-' is strictly lower than any concrete pre-release or release
        if (lOpenPre && rOpenPre) return 0;
        if (lOpenPre) return -1;
        if (rOpenPre) return 1;

        return SemanticVersionComparer.Compare(lPre ?? string.Empty, rPre ?? string.Empty);
    }

    private static string StripBuildMetadata(string ver)
    {
        var s = ver.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];
        var plusIdx = s.IndexOf('+');
        if (plusIdx > 0)
            s = s[..plusIdx];
        return s;
    }

    private static (int Major, int Minor, int Patch, string? Pre, int NumericCount) ParseCoreVersion(string ver)
    {
        var clean = StripBuildMetadata(ver);
        string? pre = null;
        var dash = clean.IndexOf('-');
        if (dash > 0)
        {
            pre = clean[(dash + 1)..];
            clean = clean[..dash];
        }

        var parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var maj = parts.Length > 0 && int.TryParse(parts[0], out var m) ? m : 0;
        var min = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 0;
        var pat = parts.Length > 2 && int.TryParse(parts[2], out var p) ? p : 0;
        return (maj, min, pat, pre, parts.Length);
    }
}
