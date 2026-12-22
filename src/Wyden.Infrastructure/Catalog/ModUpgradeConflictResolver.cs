using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Catalog;

/// <summary>
/// Evaluates mod dependency ranges for Fabric (fabric.mod.json SemVer), Forge (META-INF/mods.toml Maven ranges),
/// and NeoForge (META-INF/neoforge.mods.toml Maven ranges + incompatible edges), including embedded Jar-in-Jar
/// libraries, so instance upgrades, mod updates, and catalog installs produce a launchable, conflict-free mod set.
/// </summary>
public static class ModUpgradeConflictResolver
{
    private static readonly Regex TomlKeyValueRegex = new(@"^\s*([A-Za-z0-9_.-]+)\s*=\s*(.+?)\s*$", RegexOptions.Compiled);
    private static readonly Regex MavenIntervalRegex = new(@"([\[\(])\s*([^,\[\]\(\)]*)\s*(?:,\s*([^,\[\]\(\)]*)\s*)?([\]\)])", RegexOptions.Compiled);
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
        "fabric-api" or "fabric" or "quilted_fabric_api" or "kotlinforforge" => 100,
        "fabric-language-kotlin" or "architectury" or "cloth-config" or "cloth-config2" or "yet_another_config_lib_v3" or "geckolib" or "curios" or "balm" or "puzzleslib" => 90,
        "sodium" or "embeddium" or "lithium" or "rubidium" => 80,
        "iris" or "oculus" => 75,
        "indium" or "sodium-extra" or "reeses-sodium-options" or "embeddium_extra" => 30,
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
    /// Validates a full set of active Fabric, Forge, or NeoForge mods against target Minecraft version, loader version,
    /// inter-mod depends, breaks/incompatible edges, provides aliases, and embedded Jar-in-Jar libraries.
    /// </summary>
    public static List<FabricConstraintViolation> ValidateFabricModSet(
        IReadOnlyList<FabricJarConstraints?> mods,
        string targetMinecraftVersion,
        string? targetLoaderVersion = null,
        IReadOnlySet<int>? excludedIndices = null) =>
        ValidateModSet(mods, targetMinecraftVersion, ModLoaderType.Fabric, targetLoaderVersion, excludedIndices);

    public static List<FabricConstraintViolation> ValidateModSet(
        IReadOnlyList<FabricJarConstraints?> mods,
        string targetMinecraftVersion,
        ModLoaderType loaderType,
        string? targetLoaderVersion = null,
        IReadOnlySet<int>? excludedIndices = null)
    {
        var violations = new List<FabricConstraintViolation>();

        // Index all provided mod IDs (primary modId + provides + embedded META-INF/jars or jarjar) -> (ownerIndex, version)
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
                if (reqId.Equals("java", StringComparison.OrdinalIgnoreCase) ||
                    reqId.Equals("fml", StringComparison.OrdinalIgnoreCase) ||
                    reqId.Equals("mcp", StringComparison.OrdinalIgnoreCase))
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

                var isLoaderConstraint =
                    (loaderType == ModLoaderType.Fabric && reqId.Equals("fabricloader", StringComparison.OrdinalIgnoreCase)) ||
                    (loaderType == ModLoaderType.Quilt && reqId.Equals("quilt_loader", StringComparison.OrdinalIgnoreCase)) ||
                    (loaderType == ModLoaderType.Forge && reqId.Equals("forge", StringComparison.OrdinalIgnoreCase)) ||
                    (loaderType == ModLoaderType.NeoForge && reqId.Equals("neoforge", StringComparison.OrdinalIgnoreCase));

                if (isLoaderConstraint)
                {
                    if (!string.IsNullOrWhiteSpace(targetLoaderVersion) &&
                        !SatisfiesFabricVersionPredicate(targetLoaderVersion, preds))
                    {
                        violations.Add(new FabricConstraintViolation(
                            FabricViolationKind.LoaderVersionMismatch,
                            i,
                            -1,
                            reqId,
                            preds,
                            targetLoaderVersion));
                    }
                    continue;
                }

                if (reqId.Equals("fabricloader", StringComparison.OrdinalIgnoreCase) ||
                    reqId.Equals("quilt_loader", StringComparison.OrdinalIgnoreCase) ||
                    reqId.Equals("forge", StringComparison.OrdinalIgnoreCase) ||
                    reqId.Equals("neoforge", StringComparison.OrdinalIgnoreCase))
                {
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

            // 2. Validate breaks & conflicts / NeoForge incompatible
            foreach (var (brokenId, breakPreds) in mod.Breaks)
            {
                if (brokenId.Equals("minecraft", StringComparison.OrdinalIgnoreCase) ||
                    brokenId.Equals("fabricloader", StringComparison.OrdinalIgnoreCase) ||
                    brokenId.Equals("quilt_loader", StringComparison.OrdinalIgnoreCase) ||
                    brokenId.Equals("forge", StringComparison.OrdinalIgnoreCase) ||
                    brokenId.Equals("neoforge", StringComparison.OrdinalIgnoreCase) ||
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
    /// Reads mod constraints for the given loader: Fabric (fabric.mod.json), Quilt (quilt.mod.json with Fabric fallback),
    /// NeoForge (META-INF/neoforge.mods.toml), or Forge (META-INF/mods.toml).
    /// </summary>
    public static FabricJarConstraints? TryReadModJarConstraints(string jarPath, ModLoaderType loaderType)
    {
        if (loaderType == ModLoaderType.Fabric)
            return TryReadFabricJarConstraints(jarPath);
        if (loaderType == ModLoaderType.Quilt)
            return TryReadQuiltJarConstraints(jarPath);
        if (loaderType is ModLoaderType.Forge or ModLoaderType.NeoForge)
            return TryReadForgeOrNeoForgeJarConstraints(jarPath, preferNeoForge: loaderType == ModLoaderType.NeoForge);
        return null;
    }

    /// <summary>
    /// Reads quilt.mod.json (schema v1) from a local mod .jar, falling back to fabric.mod.json
    /// because Quilt Loader natively runs Fabric mods via QSL / Quilted Fabric API.
    /// </summary>
    public static FabricJarConstraints? TryReadQuiltJarConstraints(string jarPath)
    {
        if (string.IsNullOrWhiteSpace(jarPath) || !File.Exists(jarPath))
            return null;

        try
        {
            using var zip = ZipFile.OpenRead(jarPath);
            var quiltParsed = TryParseQuiltJsonFromZip(zip, includeNestedJars: true);
            if (quiltParsed is not null)
                return quiltParsed;

            return TryParseFabricJsonFromZip(zip, includeNestedJars: true);
        }
        catch
        {
            return null;
        }
    }

    private static FabricJarConstraints? TryParseQuiltJsonFromZip(ZipArchive zip, bool includeNestedJars)
    {
        var entry = zip.GetEntry("quilt.mod.json");
        if (entry is null)
            return null;

        using var stream = entry.Open();
        using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!doc.RootElement.TryGetProperty("quilt_loader", out var ql) || ql.ValueKind != JsonValueKind.Object)
            return null;

        var id = ql.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()?.Trim()
            : null;
        var ver = ql.TryGetProperty("version", out var verEl) && verEl.ValueKind == JsonValueKind.String
            ? verEl.GetString()?.Trim()
            : null;

        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(ver))
            return null;

        var depends = ParseQuiltConstraintArray(ql, "depends");
        var breaks = ParseQuiltConstraintArray(ql, "breaks");

        var provided = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [id] = ver
        };

        if (ql.TryGetProperty("provides", out var provEl) && provEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in provEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var alias = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(alias) && !provided.ContainsKey(alias))
                        provided[alias] = ver;
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    var alias = item.TryGetProperty("id", out var aid) && aid.ValueKind == JsonValueKind.String ? aid.GetString()?.Trim() : null;
                    var aliasVer = item.TryGetProperty("version", out var av) && av.ValueKind == JsonValueKind.String ? av.GetString()?.Trim() : ver;
                    if (!string.IsNullOrWhiteSpace(alias) && !provided.ContainsKey(alias))
                        provided[alias] = string.IsNullOrWhiteSpace(aliasVer) ? ver : aliasVer;
                }
            }
        }

        if (includeNestedJars && ql.TryGetProperty("jars", out var jarsEl) && jarsEl.ValueKind == JsonValueKind.Array)
        {
            var inspected = 0;
            foreach (var jarEl in jarsEl.EnumerateArray())
            {
                if (inspected >= 80) break;
                var nestedPath = jarEl.ValueKind == JsonValueKind.String
                    ? jarEl.GetString()?.TrimStart('/')
                    : (jarEl.ValueKind == JsonValueKind.Object && jarEl.TryGetProperty("file", out var fe) ? fe.GetString()?.TrimStart('/') : null);
                if (string.IsNullOrWhiteSpace(nestedPath)) continue;

                var nestedEntry = zip.GetEntry(nestedPath);
                if (nestedEntry is null) continue;

                inspected++;
                try
                {
                    using var ns = nestedEntry.Open();
                    using var ms = new MemoryStream();
                    ns.CopyTo(ms);
                    ms.Position = 0;
                    using var nestedZip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
                    var nestedInfo = TryParseQuiltJsonFromZip(nestedZip, includeNestedJars: false)
                        ?? TryParseFabricJsonFromZip(nestedZip, includeNestedJars: false);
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
                catch { /* skip malformed nested jar */ }
            }
        }

        return new FabricJarConstraints(id, ver, depends, breaks, provided);
    }

    private static Dictionary<string, IReadOnlyList<string>> ParseQuiltConstraintArray(JsonElement ql, string propertyName)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (!ql.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return map;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var depId = item.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(depId))
                    AddPredicate(map, depId, "*");
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                if (item.TryGetProperty("optional", out var optEl) && optEl.ValueKind == JsonValueKind.True)
                    continue;
                var depId = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString()?.Trim()
                    : null;
                if (string.IsNullOrWhiteSpace(depId)) continue;

                if (item.TryGetProperty("versions", out var verEl))
                {
                    if (verEl.ValueKind == JsonValueKind.String)
                    {
                        var v = verEl.GetString()?.Trim();
                        AddPredicate(map, depId, string.IsNullOrWhiteSpace(v) ? "*" : v);
                    }
                    else if (verEl.ValueKind == JsonValueKind.Array)
                    {
                        var added = false;
                        foreach (var vItem in verEl.EnumerateArray())
                        {
                            if (vItem.ValueKind == JsonValueKind.String)
                            {
                                var v = vItem.GetString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(v))
                                {
                                    AddPredicate(map, depId, v);
                                    added = true;
                                }
                            }
                        }
                        if (!added) AddPredicate(map, depId, "*");
                    }
                    else
                    {
                        AddPredicate(map, depId, "*");
                    }
                }
                else
                {
                    AddPredicate(map, depId, "*");
                }
            }
        }

        return map;
    }

    /// <summary>
    /// Reads META-INF/neoforge.mods.toml or META-INF/mods.toml (including META-INF/jarjar/metadata.json embedded libs
    /// and MANIFEST.MF Implementation-Version substitution for ${file.jarVersion}).
    /// </summary>
    public static FabricJarConstraints? TryReadForgeOrNeoForgeJarConstraints(string jarPath, bool preferNeoForge = true)
    {
        if (string.IsNullOrWhiteSpace(jarPath) || !File.Exists(jarPath))
            return null;

        try
        {
            using var zip = ZipFile.OpenRead(jarPath);
            var manifestVer = ReadManifestImplementationVersion(zip);

            var neoEntry = zip.GetEntry("META-INF/neoforge.mods.toml");
            var forgeEntry = zip.GetEntry("META-INF/mods.toml");

            var chosen = preferNeoForge
                ? (neoEntry ?? forgeEntry)
                : (forgeEntry ?? neoEntry);

            if (chosen is null)
                return null;

            var isNeoForge = chosen == neoEntry;
            return ParseModsTomlConstraints(zip, chosen, manifestVer, isNeoForge);
        }
        catch
        {
            return null;
        }
    }

    private static FabricJarConstraints? ParseModsTomlConstraints(
        ZipArchive zip,
        ZipArchiveEntry tomlEntry,
        string? manifestVersion,
        bool isNeoForge)
    {
        using var reader = new StreamReader(tomlEntry.Open(), Encoding.UTF8);
        var lines = reader.ReadToEnd().Split(['\r', '\n']);

        var modEntries = new List<(string Id, string Version)>();
        string? curModId = null;
        string? curModVer = null;

        var depends = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var breaks = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        var currentSection = string.Empty;
        string? depModId = null;
        string? depRange = null;
        bool? depMandatory = null;
        string? depType = null;
        string? depSide = null;

        void FlushMod()
        {
            if (!string.IsNullOrWhiteSpace(curModId))
            {
                var v = string.IsNullOrWhiteSpace(curModVer) ? "0.0.0" : curModVer;
                modEntries.Add((curModId.Trim(), v.Trim()));
            }
            curModId = null;
            curModVer = null;
        }

        void FlushDependency()
        {
            if (!string.IsNullOrWhiteSpace(depModId))
            {
                var isServerOnly = string.Equals(depSide, "SERVER", StringComparison.OrdinalIgnoreCase);
                if (!isServerOnly)
                {
                    var normalizedRange = string.IsNullOrWhiteSpace(depRange) ? "*" : depRange.Trim();
                    var isIncompatible = string.Equals(depType, "incompatible", StringComparison.OrdinalIgnoreCase);
                    var isRequired = isNeoForge
                        ? string.Equals(depType, "required", StringComparison.OrdinalIgnoreCase) || depMandatory == true
                        : depMandatory == true || string.Equals(depType, "required", StringComparison.OrdinalIgnoreCase);

                    if (isIncompatible)
                    {
                        AddPredicate(breaks, depModId.Trim(), normalizedRange);
                    }
                    else if (isRequired)
                    {
                        AddPredicate(depends, depModId.Trim(), normalizedRange);
                    }
                }
            }

            depModId = null;
            depRange = null;
            depMandatory = null;
            depType = null;
            depSide = null;
        }

        var inMultiline = false;
        var multilineDelim = string.Empty;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (inMultiline)
            {
                if (line.Contains(multilineDelim, StringComparison.Ordinal))
                    inMultiline = false;
                continue;
            }

            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;

            if ((line.StartsWith("[[") && line.EndsWith("]]")) || (line.StartsWith('[') && line.EndsWith(']')))
            {
                if (currentSection.Equals("mods", StringComparison.OrdinalIgnoreCase))
                    FlushMod();
                else if (currentSection.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase))
                    FlushDependency();

                currentSection = line.StartsWith("[[")
                    ? line[2..^2].Trim().Trim('"', '\'')
                    : line[1..^1].Trim().Trim('"', '\'');
                continue;
            }

            var clean = StripTomlComment(line);
            var m = TomlKeyValueRegex.Match(clean);
            if (!m.Success) continue;

            var key = m.Groups[1].Value;
            var rawVal = m.Groups[2].Value.Trim();

            if (rawVal.StartsWith("'''", StringComparison.Ordinal) || rawVal.StartsWith("\"\"\"", StringComparison.Ordinal))
            {
                var d = rawVal[..3];
                if (rawVal[3..].IndexOf(d, StringComparison.Ordinal) < 0)
                {
                    inMultiline = true;
                    multilineDelim = d;
                }
                continue;
            }

            var val = UnquoteToml(rawVal);

            if (currentSection.Equals("mods", StringComparison.OrdinalIgnoreCase))
            {
                if (key.Equals("modId", StringComparison.OrdinalIgnoreCase))
                    curModId = val;
                else if (key.Equals("version", StringComparison.OrdinalIgnoreCase))
                    curModVer = val.Contains("${file.jarVersion}", StringComparison.OrdinalIgnoreCase) ? (manifestVersion ?? "0.0.0") : val;
            }
            else if (currentSection.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase))
            {
                switch (key.ToLowerInvariant())
                {
                    case "modid":
                        depModId = val;
                        break;
                    case "versionrange":
                        depRange = val;
                        break;
                    case "mandatory":
                        if (bool.TryParse(val, out var b)) depMandatory = b;
                        break;
                    case "type":
                        depType = val;
                        break;
                    case "side":
                        depSide = val;
                        break;
                }
            }
        }

        if (currentSection.Equals("mods", StringComparison.OrdinalIgnoreCase))
            FlushMod();
        else if (currentSection.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase))
            FlushDependency();

        if (modEntries.Count == 0)
            return null;

        var primary = modEntries[0];
        var provided = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, ver) in modEntries)
        {
            if (!provided.ContainsKey(id))
                provided[id] = ver;
        }

        // Index embedded Jar-in-Jar artifacts (META-INF/jarjar/metadata.json)
        var jarJarMeta = zip.GetEntry("META-INF/jarjar/metadata.json");
        if (jarJarMeta is not null)
        {
            try
            {
                using var js = jarJarMeta.Open();
                using var jdoc = JsonDocument.Parse(js);
                if (jdoc.RootElement.TryGetProperty("jars", out var jarsArr) && jarsArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var jarEl in jarsArr.EnumerateArray())
                    {
                        var artifact = jarEl.TryGetProperty("identifier", out var idObj) &&
                                       idObj.TryGetProperty("artifact", out var artEl)
                            ? artEl.GetString()
                            : null;
                        var artifactVer = jarEl.TryGetProperty("version", out var vObj) &&
                                          vObj.TryGetProperty("artifactVersion", out var avEl)
                            ? avEl.GetString()
                            : null;
                        if (!string.IsNullOrWhiteSpace(artifact) && !string.IsNullOrWhiteSpace(artifactVer) && !provided.ContainsKey(artifact))
                            provided[artifact] = artifactVer;
                    }
                }
            }
            catch { /* ignore malformed jarjar metadata */ }
        }

        // Remove self-dependencies
        foreach (var selfId in provided.Keys)
            depends.Remove(selfId);

        return new FabricJarConstraints(primary.Id, primary.Version, depends, breaks, provided);
    }

    private static void AddPredicate(Dictionary<string, IReadOnlyList<string>> map, string modId, string range)
    {
        if (map.TryGetValue(modId, out var existing))
        {
            if (!existing.Contains(range, StringComparer.Ordinal))
                map[modId] = existing.Concat([range]).ToList();
        }
        else
        {
            map[modId] = [range];
        }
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

    private static string StripTomlComment(string line)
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
            var trimmed = clause.Trim();
            if (trimmed.StartsWith('[') || trimmed.StartsWith('('))
            {
                if (SatisfiesMavenVersionRange(cleanActual, trimmed))
                    return true;
            }
            else if (SatisfiesAndClause(cleanActual, trimmed))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Evaluates Maven / Forge / NeoForge version ranges (e.g. "[1.20.1,1.21)", "[47,)", "[1.21.1]",
    /// "(0.3.0,0.4.0]", or comma-separated unions "[1.20.1,1.20.4],[1.21,)").
    /// </summary>
    public static bool SatisfiesMavenVersionRange(string actualVersion, string mavenRange)
    {
        var trimmed = mavenRange.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "*" || trimmed == "(,)" || trimmed == "[,]")
            return true;

        var cleanActual = StripBuildMetadata(actualVersion);
        var matches = MavenIntervalRegex.Matches(trimmed);
        if (matches.Count == 0)
        {
            // Forge/NeoForge soft version spec (plain version without brackets means >= version)
            return CompareFabricSemVer(cleanActual, trimmed) >= 0;
        }

        foreach (Match match in matches)
        {
            var openBracket = match.Groups[1].Value;
            var low = match.Groups[2].Value.Trim();
            var hasComma = match.Value.Contains(',');
            var high = hasComma ? match.Groups[3].Value.Trim() : low;
            var closeBracket = match.Groups[4].Value;

            var lowOk = string.IsNullOrEmpty(low) || (openBracket == "["
                ? CompareFabricSemVer(cleanActual, low) >= 0
                : CompareFabricSemVer(cleanActual, low) > 0);

            var highOk = string.IsNullOrEmpty(high) || (closeBracket == "]"
                ? CompareFabricSemVer(cleanActual, high) <= 0
                : CompareFabricSemVer(cleanActual, high) < 0);

            if (lowOk && highOk)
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
