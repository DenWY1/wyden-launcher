using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.Infrastructure.Catalog;

namespace Wyden.Infrastructure.Mods;

public sealed class SkinModService : ISkinModService
{
    private const string BuiltInSteveId = "builtin:steve";
    private const string BuiltInAlexId = "builtin:alex";

    private static readonly string[] KnownSkinModIds =
    [
        "customskinloader",
        "ely4everyone",
        "skinshuffle",
        "skinsrestorer",
        "offlineskins",
        "offline-skins"
    ];

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly IPathService _pathService;
    private readonly IModManagementService _modManagement;
    private readonly IContentCatalogService _catalogService;
    private readonly ModrinthCatalogProvider _modrinthProvider;
    private readonly ISkinRepository _skinRepository;
    private readonly ISettingsStore _settingsStore;

    public SkinModService(
        IPathService pathService,
        IModManagementService modManagement,
        IContentCatalogService catalogService,
        ModrinthCatalogProvider modrinthProvider,
        ISkinRepository skinRepository,
        ISettingsStore settingsStore)
    {
        _pathService = pathService;
        _modManagement = modManagement;
        _catalogService = catalogService;
        _modrinthProvider = modrinthProvider;
        _skinRepository = skinRepository;
        _settingsStore = settingsStore;
    }

    public async Task<SkinModCheckResult> InspectBeforeLaunchAsync(
        Instance instance,
        Account account,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(account);

        if (account.AccountType is not (AccountType.ElyBy or AccountType.Offline))
            return new SkinModCheckResult(SkinModRequirementKind.None, account.AccountType, HasOfflineCustomSkin: false);

        var offlineSkin = account.AccountType == AccountType.Offline
            ? await ResolveOfflineCustomSkinAsync(account, ct).ConfigureAwait(false)
            : null;
        var hasOfflineCustomSkin = offlineSkin is not null;

        // For offline profiles without a custom PNG skin, don't nag on every launch
        if (account.AccountType == AccountType.Offline && !hasOfflineCustomSkin)
            return new SkinModCheckResult(SkinModRequirementKind.None, account.AccountType, HasOfflineCustomSkin: false);

        var suppressionKey = BuildSuppressionKey(instance, account.AccountType);

        if (instance.LoaderType == ModLoaderType.Vanilla)
        {
            return new SkinModCheckResult(
                SkinModRequirementKind.VanillaUnsupported,
                account.AccountType,
                hasOfflineCustomSkin,
                SuppressionKey: suppressionKey);
        }

        var installedMods = await _modManagement.ScanInstanceModsAsync(instance, ct).ConfigureAwait(false);
        var enabledSkinMod = installedMods.FirstOrDefault(m => m.IsEnabled && IsCompatibleSkinMod(m, account.AccountType));
        if (enabledSkinMod is not null)
        {
            return new SkinModCheckResult(
                SkinModRequirementKind.Ready,
                account.AccountType,
                hasOfflineCustomSkin,
                SuppressionKey: suppressionKey);
        }

        var disabledCsl = installedMods.FirstOrDefault(m => !m.IsEnabled && IsCustomSkinLoaderMod(m));
        if (disabledCsl is not null)
        {
            return new SkinModCheckResult(
                SkinModRequirementKind.DisabledOnModded,
                account.AccountType,
                hasOfflineCustomSkin,
                DisabledModEntry: disabledCsl,
                SuppressionKey: suppressionKey);
        }

        return new SkinModCheckResult(
            SkinModRequirementKind.MissingOnModded,
            account.AccountType,
            hasOfflineCustomSkin,
            SuppressionKey: suppressionKey);
    }

    public async Task<SkinModInstallResult> InstallOrEnableCustomSkinLoaderAsync(
        Instance instance,
        Account account,
        InstalledModEntry? disabledModEntry = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(account);

        if (instance.LoaderType == ModLoaderType.Vanilla)
        {
            return new SkinModInstallResult(
                Succeeded: false,
                ErrorMessage: "На чистую Vanilla моды не устанавливаются.");
        }

        if (disabledModEntry is not null)
        {
            progress?.Report($"Включение {disabledModEntry.DisplayName}...");
            var enabled = await _modManagement.SetModEnabledAsync(instance, disabledModEntry, enabled: true, ct).ConfigureAwait(false);
            await PrepareSkinModConfigBeforeLaunchAsync(instance, account, msg => progress?.Report(msg), ct).ConfigureAwait(false);
            return new SkinModInstallResult(Succeeded: true, InstalledFileName: enabled.FileName);
        }

        progress?.Report($"Поиск CustomSkinLoader для Minecraft {instance.MinecraftVersion} ({instance.LoaderType})...");

        var versions = await _catalogService.GetVersionsAsync(
            ModPlatform.Modrinth,
            ISkinModService.CustomSkinLoaderProjectId,
            instance.MinecraftVersion,
            instance.LoaderType,
            ModContentType.Mod,
            ct).ConfigureAwait(false);

        var bestVersion = ModUpgradeConflictResolver.OrderCandidatesForUpgrade(versions).FirstOrDefault();
        if (bestVersion is null)
        {
            return new SkinModInstallResult(
                Succeeded: false,
                ErrorMessage: $"На Modrinth пока нет версии CustomSkinLoader для Minecraft {instance.MinecraftVersion} ({instance.LoaderType}).");
        }

        ModSearchHit? projectHit = null;
        try
        {
            projectHit = await _modrinthProvider.GetProjectAsync(ISkinModService.CustomSkinLoaderProjectId, ct).ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal: fallback to minimal project metadata
        }

        projectHit ??= new ModSearchHit(
            Platform: ModPlatform.Modrinth,
            ProjectId: ISkinModService.CustomSkinLoaderProjectId,
            Slug: "customskinloader",
            Title: "CustomSkinLoader",
            Summary: "Load custom skins and capes from Ely.by and local files.",
            IconUrl: null,
            Downloads: 0,
            Categories: ["utility"],
            ContentType: ModContentType.Mod,
            Author: "xfl03",
            ProjectUrl: "https://modrinth.com/mod/customskinloader",
            AllowDistribution: true);

        progress?.Report($"Скачивание CustomSkinLoader {bestVersion.VersionNumber}...");
        var installResult = await _catalogService.InstallContentAsync(
            instance,
            projectHit,
            bestVersion,
            progress,
            targetSubDirectory: null,
            ct).ConfigureAwait(false);

        if (!installResult.Succeeded)
        {
            return new SkinModInstallResult(
                Succeeded: false,
                ErrorMessage: installResult.Message ?? "Не удалось установить CustomSkinLoader.");
        }

        await PrepareSkinModConfigBeforeLaunchAsync(instance, account, msg => progress?.Report(msg), ct).ConfigureAwait(false);
        return new SkinModInstallResult(Succeeded: true, InstalledFileName: installResult.InstalledFileName);
    }

    public async Task PrepareSkinModConfigBeforeLaunchAsync(
        Instance instance,
        Account account,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        if (instance.LoaderType == ModLoaderType.Vanilla)
            return;

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        var cslDir = Path.Combine(gameDir, "CustomSkinLoader");
        var configPath = Path.Combine(cslDir, "CustomSkinLoader.json");

        if (account.AccountType == AccountType.Microsoft)
        {
            if (File.Exists(configPath))
            {
                UpdateCustomSkinLoaderConfigForMojang(configPath);
                onLog?.Invoke("CustomSkinLoader.json переключён на приоритет Mojang для аккаунта Microsoft.");
            }
            return;
        }

        if (account.AccountType is not (AccountType.ElyBy or AccountType.Offline))
            return;

        var mods = await _modManagement.ScanInstanceModsAsync(instance, ct).ConfigureAwait(false);
        var hasEnabledCsl = mods.Any(m => m.IsEnabled && IsCustomSkinLoaderMod(m));
        if (!hasEnabledCsl)
            return;

        if (account.AccountType == AccountType.ElyBy)
        {
            Directory.CreateDirectory(cslDir);
            UpdateCustomSkinLoaderConfigForElyBy(configPath);
            onLog?.Invoke("Настроен CustomSkinLoader.json для Ely.by (ElyByAPI -> Mojang).");
            return;
        }

        // Offline account: sync chosen custom PNG into CustomSkinLoader/LocalSkin/skins/{USERNAME}.png
        var safeUser = SanitizeUsernameForFile(account.Username);
        if (string.IsNullOrWhiteSpace(safeUser))
            return;

        var localSkinsDir = Path.Combine(cslDir, "LocalSkin", "skins");
        var targetSkinPng = Path.Combine(localSkinsDir, $"{safeUser}.png");
        var offlineSkin = await ResolveOfflineCustomSkinAsync(account, ct).ConfigureAwait(false);

        if (offlineSkin is not null)
        {
            Directory.CreateDirectory(localSkinsDir);
            File.Copy(offlineSkin.FilePath, targetSkinPng, overwrite: true);
            try { File.SetLastWriteTimeUtc(targetSkinPng, DateTime.UtcNow); } catch { /* ignore */ }

            var effectiveVariant = !string.IsNullOrWhiteSpace(account.ActiveSkinId)
                ? account.SkinVariant
                : offlineSkin.Variant;
            var modelStr = effectiveVariant == SkinModelVariant.Slim ? "slim" : "default";

            UpdateCustomSkinLoaderConfigForLocalSkin(configPath, modelStr);
            onLog?.Invoke($"Локальный оффлайн-скин «{offlineSkin.Name}» ({modelStr}) подготовлен для CustomSkinLoader.");
        }
        else if (File.Exists(targetSkinPng))
        {
            try { File.Delete(targetSkinPng); } catch { /* ignore */ }
        }
    }

    public bool IsPromptDismissed(string? suppressionKey)
    {
        if (string.IsNullOrWhiteSpace(suppressionKey))
            return false;

        var list = _settingsStore.Current.SkinModPromptDismissedKeys;
        return list is not null && list.Any(k => string.Equals(k, suppressionKey, StringComparison.OrdinalIgnoreCase));
    }

    public async Task DismissPromptAsync(string suppressionKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(suppressionKey))
            return;

        var settings = _settingsStore.Current;
        settings.SkinModPromptDismissedKeys ??= [];
        if (!settings.SkinModPromptDismissedKeys.Any(k => string.Equals(k, suppressionKey, StringComparison.OrdinalIgnoreCase)))
        {
            settings.SkinModPromptDismissedKeys.Add(suppressionKey);
            await _settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
        }
    }

    public static void UpdateCustomSkinLoaderConfigForElyBy(string configPath)
    {
        var root = LoadOrCreateConfigRoot(configPath);
        var existingList = ExtractExistingLoadlist(root);

        var ordered = new JsonArray
        {
            CreateElyByProfileNode(),
            CreateMojangProfileNode()
        };

        foreach (var entry in existingList)
        {
            if (IsProfileMatch(entry, "ElyBy", "ElyByAPI") || IsProfileMatch(entry, "Mojang", "MojangAPI"))
                continue;
            ordered.Add(entry.DeepClone());
        }

        root["loadlist"] = ordered;
        WriteConfigAtomically(configPath, root);
    }

    public static void UpdateCustomSkinLoaderConfigForLocalSkin(string configPath, string modelStr)
    {
        var root = LoadOrCreateConfigRoot(configPath);
        var existingList = ExtractExistingLoadlist(root);

        var ordered = new JsonArray
        {
            CreateLocalSkinProfileNode(modelStr),
            CreateMojangProfileNode()
        };

        foreach (var entry in existingList)
        {
            if (IsProfileMatch(entry, "LocalSkin", "Legacy") || IsProfileMatch(entry, "Mojang", "MojangAPI"))
                continue;
            ordered.Add(entry.DeepClone());
        }

        root["loadlist"] = ordered;
        WriteConfigAtomically(configPath, root);
    }

    public static void UpdateCustomSkinLoaderConfigForMojang(string configPath)
    {
        var root = LoadOrCreateConfigRoot(configPath);
        var existingList = ExtractExistingLoadlist(root);

        var ordered = new JsonArray
        {
            CreateMojangProfileNode()
        };

        foreach (var entry in existingList)
        {
            if (IsProfileMatch(entry, "Mojang", "MojangAPI"))
                continue;
            ordered.Add(entry.DeepClone());
        }

        root["loadlist"] = ordered;
        WriteConfigAtomically(configPath, root);
    }

    private async Task<SkinItem?> ResolveOfflineCustomSkinAsync(Account account, CancellationToken ct)
    {
        if (string.Equals(account.ActiveSkinId, BuiltInSteveId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(account.ActiveSkinId, BuiltInAlexId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var savedSkins = await _skinRepository.GetAllAsync(ct).ConfigureAwait(false);
        if (savedSkins.Count == 0)
            return null;

        SkinItem? matched = !string.IsNullOrWhiteSpace(account.ActiveSkinId)
            ? savedSkins.FirstOrDefault(s => string.Equals(s.Id, account.ActiveSkinId, StringComparison.Ordinal))
            : savedSkins.FirstOrDefault();

        if (matched is null || string.IsNullOrWhiteSpace(matched.FilePath) || !File.Exists(matched.FilePath))
            return null;

        return matched;
    }

    private static bool IsCustomSkinLoaderMod(InstalledModEntry mod)
    {
        if (string.Equals(mod.ProjectId, ISkinModService.CustomSkinLoaderProjectId, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.IsNullOrWhiteSpace(mod.ModId) &&
            string.Equals(mod.ModId, "customskinloader", StringComparison.OrdinalIgnoreCase))
            return true;

        return mod.FileName.Contains("customskinloader", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCompatibleSkinMod(InstalledModEntry mod, AccountType accountType)
    {
        if (IsCustomSkinLoaderMod(mod))
            return true;

        // For offline local PNG injection, we specifically need CustomSkinLoader
        if (accountType == AccountType.Offline)
            return false;

        if (!string.IsNullOrWhiteSpace(mod.ModId) &&
            KnownSkinModIds.Any(id => string.Equals(mod.ModId, id, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return mod.FileName.Contains("ely4everyone", StringComparison.OrdinalIgnoreCase) ||
               mod.FileName.Contains("skinsrestorer", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildSuppressionKey(Instance instance, AccountType accountType) =>
        $"{instance.Id}:{instance.LoaderType}:{accountType}";

    private static string SanitizeUsernameForFile(string username)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(username.Length);
        foreach (var ch in username.Trim())
        {
            if (Array.IndexOf(invalid, ch) < 0 && ch != '/' && ch != '\\')
                sb.Append(ch);
        }

        return sb.ToString();
    }

    private static readonly JsonDocumentOptions LenientJsonDocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static JsonObject LoadOrCreateConfigRoot(string configPath)
    {
        if (File.Exists(configPath))
        {
            try
            {
                var raw = File.ReadAllText(configPath, Encoding.UTF8);
                if (JsonNode.Parse(raw, null, LenientJsonDocumentOptions) is JsonObject parsed)
                    return parsed;
            }
            catch
            {
                // Corrupt config: recreate
            }
        }

        return new JsonObject
        {
            ["enableTransparentSkin"] = true,
            ["forceLoadAllTextures"] = true,
            ["enableCape"] = true
        };
    }

    private static List<JsonObject> ExtractExistingLoadlist(JsonObject root)
    {
        var list = new List<JsonObject>();
        if (root["loadlist"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonObject obj)
                    list.Add(obj);
            }
        }

        return list;
    }

    private static string? TryGetJsonString(JsonObject obj, string key) =>
        obj[key] is JsonValue val && val.TryGetValue<string>(out var s) ? s : null;

    private static bool IsProfileMatch(JsonObject entry, string expectedName, string expectedType)
    {
        var name = TryGetJsonString(entry, "name");
        var type = TryGetJsonString(entry, "type");
        if (string.Equals(name, expectedName, StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(expectedType, "ElyByAPI", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(type, "ElyByAPI", StringComparison.OrdinalIgnoreCase))
        {
            var rootUrl = TryGetJsonString(entry, "root") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rootUrl) || rootUrl.Contains("ely.by", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (string.Equals(expectedType, "Legacy", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(type, "Legacy", StringComparison.OrdinalIgnoreCase))
        {
            var skinPath = TryGetJsonString(entry, "skin") ?? string.Empty;
            if (skinPath.StartsWith("LocalSkin/", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static JsonObject CreateElyByProfileNode() => new()
    {
        ["name"] = "ElyBy",
        ["type"] = "ElyByAPI",
        ["root"] = "http://skinsystem.ely.by/textures/"
    };

    private static JsonObject CreateMojangProfileNode() => new()
    {
        ["name"] = "Mojang",
        ["type"] = "MojangAPI",
        ["apiRoot"] = "https://api.mojang.com/",
        ["sessionRoot"] = "https://sessionserver.mojang.com/"
    };

    private static JsonObject CreateLocalSkinProfileNode(string modelStr) => new()
    {
        ["name"] = "LocalSkin",
        ["type"] = "Legacy",
        ["checkPNG"] = false,
        ["skin"] = "LocalSkin/skins/{USERNAME}.png",
        ["model"] = modelStr,
        ["cape"] = "LocalSkin/capes/{USERNAME}.png",
        ["elytra"] = "LocalSkin/elytras/{USERNAME}.png"
    };

    private static void WriteConfigAtomically(string configPath, JsonObject root)
    {
        var dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tmpPath = $"{configPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = root.ToJsonString(IndentedJsonOptions) + Environment.NewLine;
            File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, configPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* ignore */ }
        }
    }
}
