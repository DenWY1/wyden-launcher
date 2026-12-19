using System.Text;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Sync;

/// <summary>
/// Безопасная синхронизация игровых настроек между сборками:
/// - Построчное слияние options.txt по ключам (никогда не перезаписывает файл целиком, сохраняя версионные и модовые ключи).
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
        "lang", "narrator", "showSubtitles", "directionalAudio", "soundDevice"
    };

    private static readonly HashSet<string> GraphicsAndUiExactKeys = new(StringComparer.Ordinal)
    {
        "renderDistance", "simulationDistance", "entityDistanceScaling", "maxFps",
        "enableVsync", "graphicsMode", "ao", "biomeBlendRadius", "renderClouds",
        "particles", "entityShadows", "mipmapLevels", "gamma", "fullscreen",
        "guiScale", "bobView", "attackIndicator", "autoSuggestions",
        "chatVisibility", "chatColors", "chatLinks", "chatLinksPrompt",
        "chatOpacity", "textBackgroundOpacity", "chatScale", "chatWidth",
        "chatHeightFocused", "chatHeightUnfocused", "chatLineSpacing",
        "forceUnicodeFont", "reducedDebugInfo", "pauseOnLostFocus"
    };

    private readonly IPathService _pathService;
    private readonly ISettingsStore _settingsStore;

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

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        Directory.CreateDirectory(gameDir);

        var syncDir = GetMasterSyncDirectory();
        Directory.CreateDirectory(syncDir);

        // 1. Line-by-line key merge for options.txt
        var optionCats = profile.EnabledCategories & (SyncCategories.ControlsAndAudio | SyncCategories.GraphicsAndUi);
        if (optionCats != SyncCategories.None && profile.MasterOptions.Count > 0)
        {
            var keysToApply = profile.MasterOptions
                .Where(kv => ShouldSyncOptionKey(kv.Key, optionCats))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

            if (keysToApply.Count > 0)
            {
                var optionsPath = Path.Combine(gameDir, "options.txt");
                await MergeKeyValueFileAsync(optionsPath, keysToApply, ct).ConfigureAwait(false);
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

        // 3. Graphics mods (OptiFine optionsof.txt + Sodium config/sodium-options.json when present)
        if (profile.EnabledCategories.HasFlag(SyncCategories.GraphicsMods))
        {
            var masterOf = Path.Combine(syncDir, "master_optionsof.txt");
            var localOf = Path.Combine(gameDir, "optionsof.txt");
            if (File.Exists(masterOf) && File.Exists(localOf))
            {
                var masterOfMap = await ReadKeyValueFileAsync(masterOf, ct).ConfigureAwait(false);
                if (masterOfMap.Count > 0)
                    await MergeKeyValueFileAsync(localOf, masterOfMap, ct).ConfigureAwait(false);
            }

            var masterSodium = Path.Combine(syncDir, "master_sodium-options.json");
            var localSodium = Path.Combine(gameDir, "config", "sodium-options.json");
            if (File.Exists(masterSodium) && File.Exists(localSodium))
            {
                await CopyWithBackupIfChangedAsync(masterSodium, localSodium, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task PullFromInstanceAsync(Instance instance, SyncProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(profile);

        if (!instance.SyncSettingsEnabled || profile.EnabledCategories == SyncCategories.None)
            return;

        var gameDir = _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey);
        if (!Directory.Exists(gameDir))
            return;

        var syncDir = GetMasterSyncDirectory();
        Directory.CreateDirectory(syncDir);

        var profileChanged = false;

        // 1. Extract enabled keys from local options.txt into master SyncProfile
        var optionCats = profile.EnabledCategories & (SyncCategories.ControlsAndAudio | SyncCategories.GraphicsAndUi);
        var optionsPath = Path.Combine(gameDir, "options.txt");
        if (optionCats != SyncCategories.None && File.Exists(optionsPath))
        {
            var localMap = await ReadKeyValueFileAsync(optionsPath, ct).ConfigureAwait(false);
            foreach (var (key, val) in localMap)
            {
                if (!ShouldSyncOptionKey(key, optionCats))
                    continue;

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
            if (GraphicsAndUiExactKeys.Contains(key))
                return true;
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

        var parent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(parent))
            Directory.CreateDirectory(parent);

        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllLinesAsync(tempPath, outputLines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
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
