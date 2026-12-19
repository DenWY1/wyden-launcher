using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Sync;

/// <summary>
/// Безопасная синхронизация игровых настроек между сборками:
/// - Построчное слияние options.txt по ключам (никогда не перезаписывает файл целиком, сохраняя версионные и модовые ключи).
/// - Обязательная запись корректной строки version:&lt;world_version&gt; (из client.jar/version.json) при создании нового options.txt,
///   чтобы Minecraft DataFixer не принимал новый файл за 1.8 и не сбрасывал клавиши и настройки в дефолт.
/// - Защита от несовместимого смешивания форматов клавиш LWJGL2 (&lt;1.13) и LWJGL3 (1.13+).
/// - Автоматическое резервное копирование локальных файлов перед изменением.
/// - Синхронизация списка серверов (servers.dat) и настроек графических модов (optionsof.txt, sodium-options.json).
/// </summary>
public sealed class SettingsSyncService : ISettingsSyncService
{
    private static readonly HashSet<string> ControlsAndAudioExactKeys = new(StringComparer.Ordinal)
    {
        "mouseSensitivity", "invertYMouse", "touchscreen", "discrete_mouse_scroll",
        "mouseWheelSensitivity", "rawMouseInput", "toggleCrouch", "toggleSprint",
        "autoJump", "operatorItemsTab", "fov", "fovEffectScale", "darknessEffectScale",
        "screenEffectScale", "damageTiltStrength", "glintSpeed", "glintStrength",
        "lang", "narrator", "narratorHotkey", "showSubtitles", "directionalAudio", "soundDevice",
        "mainHand", "onboardAccessibility", "tutorialStep", "skipMultiplayerWarning",
        "hideBundleTutorial", "joinedFirstServer", "allowServerListing",
        "musicFrequency", "showNowPlayingToast"
    };

    private static readonly HashSet<string> GraphicsAndUiExactKeys = new(StringComparer.Ordinal)
    {
        "renderDistance", "simulationDistance", "entityDistanceScaling", "maxFps",
        "inactivityFpsLimit", "enableVsync", "graphicsMode", "graphicsPreset", "ao",
        "biomeBlendRadius", "renderClouds", "cloudRange", "particles", "entityShadows",
        "mipmapLevels", "textureFiltering", "maxAnisotropyBit", "weatherRadius",
        "prioritizeChunkUpdates", "gamma", "fullscreen", "fullscreenResolution",
        "guiScale", "bobView", "attackIndicator", "autoSuggestions",
        "chatVisibility", "chatColors", "chatLinks", "chatLinksPrompt",
        "chatOpacity", "textBackgroundOpacity", "backgroundForChatOnly", "chatScale",
        "chatWidth", "chatHeightFocused", "chatHeightUnfocused", "chatLineSpacing", "chatDelay",
        "forceUnicodeFont", "japaneseGlyphVariants", "reducedDebugInfo", "pauseOnLostFocus",
        "darkMojangStudiosBackground", "hideLightningFlashes", "hideSplashTexts", "highContrast",
        "menuBackgroundBlurriness", "notificationDisplayTime", "showAutosaveIndicator",
        "panoramaScrollSpeed", "advancedItemTooltips"
    };

    private static readonly Dictionary<string, int> Legacy113DataVersions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1.13"] = 1519,
        ["1.13.1"] = 1628,
        ["1.13.2"] = 1631
    };

    private readonly IPathService _pathService;
    private readonly ISettingsStore _settingsStore;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public SettingsSyncService(IPathService pathService, ISettingsStore settingsStore)
    {
        _pathService = pathService;
        _settingsStore = settingsStore;
    }

    public async Task ApplyToInstanceAsync(Instance instance, SyncProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(profile);

        if (!instance.SyncSettingsEnabled || profile.EnabledCategories == SyncCategories.None)
            return;

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
            Directory.CreateDirectory(gameDir);

            var syncDir = GetMasterSyncDirectory();
            Directory.CreateDirectory(syncDir);

            // 1. Line-by-line key merge for options.txt
            var optionCats = profile.EnabledCategories & (SyncCategories.ControlsAndAudio | SyncCategories.GraphicsAndUi);
            if (optionCats != SyncCategories.None && profile.MasterOptions.Count > 0)
            {
                var isLegacyLwjgl2 = IsLegacyLwjgl2Version(instance.MinecraftVersion);
                var keysToApply = new Dictionary<string, string>(StringComparer.Ordinal);

                foreach (var (key, val) in profile.MasterOptions)
                {
                    if (!ShouldSyncOptionKey(key, optionCats))
                        continue;

                    if (!IsKeyValueCompatibleWithVersion(key, val, isLegacyLwjgl2))
                        continue;

                    keysToApply[key] = val;
                }

                if (keysToApply.Count > 0)
                {
                    var optionsPath = Path.Combine(gameDir, "options.txt");
                    var optionsAlreadyExists = File.Exists(optionsPath);

                    if (optionsAlreadyExists)
                    {
                        await MergeKeyValueFileAsync(optionsPath, keysToApply, ct).ConfigureAwait(false);
                    }
                    else if (isLegacyLwjgl2)
                    {
                        // Pre-1.13 Minecraft does not rely on a modern DataFixer options version header
                        await MergeKeyValueFileAsync(optionsPath, keysToApply, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // Minecraft 1.13+ MUST have a valid `version:<world_version>` line in options.txt.
                        // Without it, Minecraft's DataFixer treats the file as dataVersion=0 (1.8) and wipes
                        // LWJGL3 keybinds and modern settings back to defaults on first launch!
                        var dataVersion = ResolveMinecraftDataVersion(instance.MinecraftVersion, profile);
                        if (dataVersion > 0)
                        {
                            var initialLines = new List<string>(keysToApply.Count + 1)
                            {
                                $"version:{dataVersion}"
                            };
                            foreach (var (k, v) in keysToApply)
                                initialLines.Add($"{k}:{v}");

                            await WriteLinesAtomicAsync(optionsPath, initialLines, ct).ConfigureAwait(false);
                        }
                        // If client.jar is not downloaded yet (e.g. manual "Sync Now" before first launch),
                        // intentionally skip creating a versionless options.txt — ApplyToInstanceAsync runs again
                        // right before launch once client.jar is downloaded and world_version is known exactly.
                    }
                }
            }

            // 2. servers.dat
            if (profile.EnabledCategories.HasFlag(SyncCategories.ServerList))
            {
                var masterServers = Path.Combine(syncDir, "master_servers.dat");
                if (File.Exists(masterServers))
                {
                    var targetServers = Path.Combine(gameDir, "servers.dat");
                    await CopyWithBackupIfChangedAsync(masterServers, targetServers, ct).ConfigureAwait(false);
                }
            }

            // 3. Graphics mods (OptiFine optionsof.txt + Sodium/Embeddium config/sodium-options.json)
            if (profile.EnabledCategories.HasFlag(SyncCategories.GraphicsMods))
            {
                var masterOf = Path.Combine(syncDir, "master_optionsof.txt");
                var localOf = Path.Combine(gameDir, "optionsof.txt");
                if (File.Exists(masterOf) && (File.Exists(localOf) || HasModJarMatching(gameDir, "optifine")))
                {
                    var masterOfMap = await ReadKeyValueFileAsync(masterOf, ct).ConfigureAwait(false);
                    if (masterOfMap.Count > 0)
                        await MergeKeyValueFileAsync(localOf, masterOfMap, ct).ConfigureAwait(false);
                }

                var masterSodium = Path.Combine(syncDir, "master_sodium-options.json");
                var localSodium = Path.Combine(gameDir, "config", "sodium-options.json");
                if (File.Exists(masterSodium) &&
                    (File.Exists(localSodium) || HasModJarMatching(gameDir, "sodium") || HasModJarMatching(gameDir, "embeddium")))
                {
                    await CopyWithBackupIfChangedAsync(masterSodium, localSodium, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task PullFromInstanceAsync(Instance instance, SyncProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(profile);

        if (!instance.SyncSettingsEnabled || profile.EnabledCategories == SyncCategories.None)
            return;

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
            if (!Directory.Exists(gameDir))
                return;

            var syncDir = GetMasterSyncDirectory();
            Directory.CreateDirectory(syncDir);

            var profileChanged = false;
            var isLegacyLwjgl2 = IsLegacyLwjgl2Version(instance.MinecraftVersion);

            // 1. Extract enabled keys from local options.txt into master SyncProfile
            var optionCats = profile.EnabledCategories & (SyncCategories.ControlsAndAudio | SyncCategories.GraphicsAndUi);
            var optionsPath = Path.Combine(gameDir, "options.txt");
            if (optionCats != SyncCategories.None && File.Exists(optionsPath))
            {
                var localMap = await ReadKeyValueFileAsync(optionsPath, ct).ConfigureAwait(false);

                // Remember the exact dataVersion written by this Minecraft version so sibling instances can seed cleanly
                if (!string.IsNullOrWhiteSpace(instance.MinecraftVersion) &&
                    localMap.TryGetValue("version", out var rawVer) &&
                    int.TryParse(rawVer.Trim(), out var parsedVer) &&
                    parsedVer > 0)
                {
                    if (!profile.VersionDataVersions.TryGetValue(instance.MinecraftVersion, out var prevVer) || prevVer != parsedVer)
                    {
                        profile.VersionDataVersions[instance.MinecraftVersion] = parsedVer;
                        profileChanged = true;
                    }
                }

                var hasModernKeybindsInMaster = profile.MasterOptions.Any(kv =>
                    kv.Key.StartsWith("key_", StringComparison.Ordinal) &&
                    kv.Value.StartsWith("key.", StringComparison.Ordinal));

                foreach (var (key, val) in localMap)
                {
                    if (!ShouldSyncOptionKey(key, optionCats))
                        continue;

                    // Do not let pre-1.13 numeric LWJGL2 scancodes overwrite modern LWJGL3 keybinds in MasterOptions
                    if (isLegacyLwjgl2 &&
                        key.StartsWith("key_", StringComparison.Ordinal) &&
                        hasModernKeybindsInMaster &&
                        !val.StartsWith("key.", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!profile.MasterOptions.TryGetValue(key, out var existing) || !string.Equals(existing, val, StringComparison.Ordinal))
                    {
                        profile.MasterOptions[key] = val;
                        profileChanged = true;
                    }
                }
            }

            // 2. Pull servers.dat into master cache
            if (profile.EnabledCategories.HasFlag(SyncCategories.ServerList))
            {
                var localServers = Path.Combine(gameDir, "servers.dat");
                if (File.Exists(localServers))
                {
                    var masterServers = Path.Combine(syncDir, "master_servers.dat");
                    await CopyAtomicAsync(localServers, masterServers, ct).ConfigureAwait(false);
                }
            }

            // 3. Pull OptiFine / Sodium graphics configs if present
            if (profile.EnabledCategories.HasFlag(SyncCategories.GraphicsMods))
            {
                var localOf = Path.Combine(gameDir, "optionsof.txt");
                if (File.Exists(localOf))
                {
                    var localOfMap = await ReadKeyValueFileAsync(localOf, ct).ConfigureAwait(false);
                    if (localOfMap.Count > 0)
                    {
                        var masterOf = Path.Combine(syncDir, "master_optionsof.txt");
                        await MergeKeyValueFileAsync(masterOf, localOfMap, ct, createBackup: false).ConfigureAwait(false);
                    }
                }

                var localSodium = Path.Combine(gameDir, "config", "sodium-options.json");
                if (File.Exists(localSodium))
                {
                    var masterSodium = Path.Combine(syncDir, "master_sodium-options.json");
                    await CopyAtomicAsync(localSodium, masterSodium, ct).ConfigureAwait(false);
                }
            }

            if (profileChanged)
            {
                await _settingsStore.SaveSyncProfileAsync(profile, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public static bool ShouldSyncOptionKey(string key, SyncCategories categories)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;

        if (categories.HasFlag(SyncCategories.ControlsAndAudio))
        {
            if (key.StartsWith("key_", StringComparison.Ordinal) ||
                key.StartsWith("soundCategory_", StringComparison.Ordinal) ||
                ControlsAndAudioExactKeys.Contains(key))
            {
                return true;
            }
        }

        if (categories.HasFlag(SyncCategories.GraphicsAndUi))
        {
            if (key.StartsWith("modelPart_", StringComparison.Ordinal) ||
                GraphicsAndUiExactKeys.Contains(key))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsLegacyLwjgl2Version(string? minecraftVersion)
    {
        if (string.IsNullOrWhiteSpace(minecraftVersion))
            return false;

        var parts = minecraftVersion.Split(['.', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], out var major) &&
            int.TryParse(parts[1], out var minor))
        {
            return major == 1 && minor < 13;
        }

        // Snapshots like 17w45a or 15w31a (year <= 17) are pre-1.13
        if (minecraftVersion.Length >= 3 &&
            char.IsDigit(minecraftVersion[0]) &&
            char.IsDigit(minecraftVersion[1]) &&
            minecraftVersion[2] == 'w' &&
            int.TryParse(minecraftVersion[..2], out var snapYear))
        {
            return snapYear < 18;
        }

        return false;
    }

    private static bool IsKeyValueCompatibleWithVersion(string key, string value, bool isLegacyLwjgl2)
    {
        if (key.StartsWith("key_", StringComparison.Ordinal))
        {
            var isLwjgl3Val = value.StartsWith("key.", StringComparison.Ordinal);
            var isLwjgl2Int = int.TryParse(value.Trim(), out _);

            if (isLegacyLwjgl2 && isLwjgl3Val)
                return false;

            if (!isLegacyLwjgl2 && isLwjgl2Int)
                return false;
        }

        return true;
    }

    private int ResolveMinecraftDataVersion(string? minecraftVersion, SyncProfile profile)
    {
        if (string.IsNullOrWhiteSpace(minecraftVersion))
            return 0;

        // 1. Authoritative source: read `world_version` from `version.json` inside the version's client.jar
        var fromJar = TryReadWorldVersionFromClientJar(minecraftVersion);
        if (fromJar > 0)
            return fromJar;

        // 2. Exact cached dataVersion previously captured from a sibling instance of the same Minecraft version
        if (profile.VersionDataVersions.TryGetValue(minecraftVersion, out var cachedVer) && cachedVer > 0)
            return cachedVer;

        // 3. Static table for 1.13.x (predates embedded version.json inside client.jar)
        if (Legacy113DataVersions.TryGetValue(minecraftVersion.Trim(), out var v113))
            return v113;

        return 0;
    }

    private int TryReadWorldVersionFromClientJar(string minecraftVersion)
    {
        var candidateJars = new List<string>
        {
            Path.Combine(_pathService.VersionsDirectory, minecraftVersion, $"{minecraftVersion}.jar")
        };

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        candidateJars.Add(Path.Combine(appData, ".minecraft", "versions", minecraftVersion, $"{minecraftVersion}.jar"));
        candidateJars.Add(Path.Combine(appData, "ModrinthApp", "meta", "versions", minecraftVersion, $"{minecraftVersion}.jar"));
        candidateJars.Add(Path.Combine(appData, "PrismLauncher", "libraries", "com", "mojang", "minecraft", minecraftVersion, $"minecraft-{minecraftVersion}-client.jar"));
        candidateJars.Add(Path.Combine(userProfile, "curseforge", "minecraft", "Install", "versions", minecraftVersion, $"{minecraftVersion}.jar"));

        foreach (var jarPath in candidateJars)
        {
            if (!File.Exists(jarPath))
                continue;

            var ver = ReadWorldVersionFromJarFile(jarPath);
            if (ver > 0)
                return ver;
        }

        return 0;
    }

    internal static int ReadWorldVersionFromJarFile(string jarPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(jarPath);
            var entry = zip.GetEntry("version.json");
            if (entry is null)
                return 0;

            using var stream = entry.Open();
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.TryGetProperty("world_version", out var wv) && wv.ValueKind == JsonValueKind.Number)
                return wv.GetInt32();
        }
        catch
        {
            // Ignore malformed or locked archives
        }

        return 0;
    }

    private static bool HasModJarMatching(string gameDir, string token)
    {
        try
        {
            var modsDir = Path.Combine(gameDir, "mods");
            if (!Directory.Exists(modsDir))
                return false;

            foreach (var file in Directory.EnumerateFiles(modsDir, "*.jar"))
            {
                var name = Path.GetFileName(file);
                if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch
        {
            // Ignore directory probe errors
        }

        return false;
    }

    private string GetMasterSyncDirectory() => Path.Combine(_pathService.RootDirectory, "sync");

    private static async Task<Dictionary<string, string>> ReadKeyValueFileAsync(string path, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path))
            return result;

        var lines = await File.ReadAllLinesAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
        foreach (var line in lines)
        {
            var idx = line.IndexOf(':');
            if (idx <= 0) continue;
            var k = line[..idx].Trim();
            var v = line[(idx + 1)..];
            if (!string.IsNullOrWhiteSpace(k))
                result[k] = v;
        }
        return result;
    }

    private static async Task MergeKeyValueFileAsync(
        string targetPath,
        IReadOnlyDictionary<string, string> incoming,
        CancellationToken ct,
        bool createBackup = true)
    {
        var outputLines = new List<string>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var anyChange = false;

        if (File.Exists(targetPath))
        {
            var existingLines = await File.ReadAllLinesAsync(targetPath, Encoding.UTF8, ct).ConfigureAwait(false);
            foreach (var line in existingLines)
            {
                var idx = line.IndexOf(':');
                if (idx > 0)
                {
                    var key = line[..idx].Trim();
                    var oldVal = line[(idx + 1)..];
                    if (incoming.TryGetValue(key, out var newVal))
                    {
                        seenKeys.Add(key);
                        if (!string.Equals(oldVal, newVal, StringComparison.Ordinal))
                            anyChange = true;
                        outputLines.Add($"{key}:{newVal}");
                        continue;
                    }
                }

                outputLines.Add(line);
            }
        }
        else
        {
            anyChange = incoming.Count > 0;
        }

        foreach (var (k, v) in incoming)
        {
            if (seenKeys.Add(k))
            {
                outputLines.Add($"{k}:{v}");
                anyChange = true;
            }
        }

        if (!anyChange)
            return;

        if (createBackup && File.Exists(targetPath))
        {
            CreateLocalBackup(targetPath);
        }

        await WriteLinesAtomicAsync(targetPath, outputLines, ct).ConfigureAwait(false);
    }

    private static async Task WriteLinesAtomicAsync(string targetPath, IEnumerable<string> lines, CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(parent))
            Directory.CreateDirectory(parent);

        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllLinesAsync(tempPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static async Task CopyWithBackupIfChangedAsync(string sourcePath, string targetPath, CancellationToken ct)
    {
        var srcBytes = await File.ReadAllBytesAsync(sourcePath, ct).ConfigureAwait(false);
        if (File.Exists(targetPath))
        {
            var dstBytes = await File.ReadAllBytesAsync(targetPath, ct).ConfigureAwait(false);
            if (srcBytes.AsSpan().SequenceEqual(dstBytes))
                return;

            CreateLocalBackup(targetPath);
        }

        var parent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(parent))
            Directory.CreateDirectory(parent);

        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllBytesAsync(tempPath, srcBytes, ct).ConfigureAwait(false);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static async Task CopyAtomicAsync(string sourcePath, string targetPath, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(sourcePath, ct).ConfigureAwait(false);
        var parent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(parent))
            Directory.CreateDirectory(parent);

        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllBytesAsync(tempPath, bytes, ct).ConfigureAwait(false);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static void CreateLocalBackup(string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrWhiteSpace(dir)) return;

            var backupDir = Path.Combine(dir, ".sync-backups");
            Directory.CreateDirectory(backupDir);
            var fileName = Path.GetFileName(filePath);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backupPath = Path.Combine(backupDir, $"{fileName}.{stamp}.bak");
            File.Copy(filePath, backupPath, overwrite: true);

            // Keep only the latest 3 backups per file name to avoid disk bloat
            var oldBackups = Directory.EnumerateFiles(backupDir, $"{fileName}.*.bak")
                .Select(p => new FileInfo(p))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .Skip(3)
                .ToList();
            foreach (var old in oldBackups)
            {
                try { old.Delete(); } catch { /* ignore */ }
            }
        }
        catch
        {
            // Non-critical backup failure
        }
    }
}
