using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Diagnostics;

/// <summary>
/// Rule-based offline crash analyzer for crash-reports/, hs_err_pid*.log, and latest.log.
/// Cross-references stack traces, Mixin configs, and dependency errors against installed JAR metadata
/// to pinpoint mod conflicts (such as Sodium/Iris/Indium), wrong-loader JARs, shader errors, and JVM/GPU failures.
/// </summary>
public sealed class OfflineCrashAnalyzer : ICrashAnalyzer
{
    private sealed record InstalledModInfo(
        string ModId,
        string DisplayName,
        string Version,
        string FileName,
        bool IsFabric,
        bool IsForgeLike,
        IReadOnlyList<string> PackagePrefixes,
        IReadOnlyList<string> MixinConfigs);

    private static readonly Regex UnsupportedClassVerRegex = new(@"class file version (\d+)\.(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FabricJavaReqRegex = new(@"requires version (\d+)[^\r\n]*of 'java'", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FabricModDepRegex = new(@"Mod '([^']+)' \(([^)]+)\)(?:\s+([^\s]+))?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FabricRequiresLineRegex = new(@"-\s*(Mod '[^']+' \([^)]+\)[^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ForgeModErrRegex = new(@"Mod File:\s*([^\r\n]+)|Mod ID:\s*'([^']+)'|mod\s+([a-z0-9_\-]{2,32})\s+(?:has failed|requires)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DuplicateModRegex = new(@"(?:duplicate mod(?:s)?(?:\s+id)?[:\s]+|mod id\s+')([a-z0-9_\-]{2,40})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MixinSourceRegex = new(@"from mod ([a-z0-9_\-]+)|mixin config ([a-z0-9_\-\.]+\.json)|in ([a-z0-9_\-\.]+\.mixins\.json)|\[([a-z0-9_\-\.]+\.mixins\.json)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ConfigFileRegex = new(@"([a-z0-9_\-\./\\]+\.(?:toml|json|json5|cfg|properties))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CausedByRegex = new(@"Caused by:\s*([^\r\n]+)", RegexOptions.Compiled);
    private static readonly Regex CrashDescRegex = new(@"Description:\s*([^\r\n]+)", RegexOptions.Compiled);
    private static readonly Regex StackFrameRegex = new(@"^\s*at\s+(?:[A-Z0-9\-\./@]+//)?([a-zA-Z0-9_$\.]+)\.[a-zA-Z0-9_$<>]+\(", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex NativeFrameRegex = new(@"^#\s*[CVJ]\s+\[([^\]]+)\]", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex EntityTypeRegex = new(@"(?:Entity Type|Block):\s*([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ShaderErrorRegex = new(@"(?:Failed to compile|Error compiling|Program)\s+([^\r\n]{3,90})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TomlFieldRegex = new(@"^\s*(modId|displayName|version)\s*=\s*""([^""]+)""", RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly (string PackagePrefix, string DisplayName)[] WellKnownModPackages =
    [
        ("net.irisshaders.iris", "Iris Shaders"),
        ("net.coderbot.iris", "Iris Shaders"),
        ("net.caffeinemc.mods.sodium", "Sodium"),
        ("me.jellysquid.mods.sodium", "Sodium"),
        ("org.embeddedt.embeddium", "Embeddium"),
        ("net.irisshaders.oculus", "Oculus"),
        ("me.flashyreese.mods.sodiumextra", "Sodium Extra"),
        ("me.flashyreese.mods.reeses_sodium_options", "Reese's Sodium Options"),
        ("link.infra.indium", "Indium"),
        ("com.simibubi.create", "Create"),
        ("dev.engine_room.flywheel", "Flywheel"),
        ("com.jozufozu.flywheel", "Flywheel"),
        ("software.bernie.geckolib", "GeckoLib"),
        ("dev.architectury", "Architectury API"),
        ("me.shedaniel.clothconfig", "Cloth Config"),
        ("me.shedaniel.rei", "Roughly Enough Items (REI)"),
        ("mezz.jei", "Just Enough Items (JEI)"),
        ("dev.emi.emi", "EMI"),
        ("xaero.map", "Xaero's World Map"),
        ("xaero.common", "Xaero's Minimap"),
        ("journeymap.", "JourneyMap"),
        ("net.optifine", "OptiFine"),
        ("de.maxhenkel.voicechat", "Simple Voice Chat"),
        ("com.terraformersmc.modmenu", "Mod Menu"),
        ("net.fabricmc.fabric.api", "Fabric API"),
        ("org.lithium", "Lithium"),
        ("net.caffeinemc.mods.lithium", "Lithium"),
        ("me.jellysquid.mods.lithium", "Lithium"),
        ("com.ishland.c2me", "C2ME"),
        ("com.seibel.distanthorizons", "Distant Horizons"),
        ("io.github.foundationgames", "FoundationGames Mod"),
        ("vazkii.patchouli", "Patchouli"),
        ("com.replaymod", "Replay Mod")
    ];

    private static readonly string[] IgnoredStackPrefixes =
    [
        "java.", "javax.", "jdk.", "sun.", "com.sun.",
        "net.minecraft.", "com.mojang.", "org.lwjgl.",
        "net.fabricmc.loader.", "net.minecraftforge.", "net.neoforged.", "cpw.mods.",
        "org.spongepowered.", "io.netty.", "com.google.", "org.apache.", "org.slf4j.", "it.unimi."
    ];

    private readonly IPathService _pathService;
    private readonly IInstanceRepository _instanceRepository;
    private readonly ISettingsStore _settingsStore;

    public OfflineCrashAnalyzer(
        IPathService pathService,
        IInstanceRepository instanceRepository,
        ISettingsStore settingsStore)
    {
        _pathService = pathService;
        _instanceRepository = instanceRepository;
        _settingsStore = settingsStore;
    }

    public async Task<CrashReport> AnalyzeAsync(
        string instanceId,
        int exitCode,
        string recentLogOutput,
        CancellationToken ct = default)
    {
        var isEn = string.Equals(_settingsStore.Current.Language, "en", StringComparison.OrdinalIgnoreCase);
        var instance = !string.IsNullOrWhiteSpace(instanceId)
            ? await _instanceRepository.GetInstanceByIdAsync(instanceId, ct).ConfigureAwait(false)
            : null;

        var gameDir = instance is not null
            ? _pathService.GetInstanceGameDirectory(instance.EffectiveFolderKey)
            : null;

        var (crashFilePath, crashFileText) = await Task.Run(() => ReadLatestCrashFile(gameDir), ct).ConfigureAwait(false);
        var latestLogTail = await Task.Run(() => ReadLatestLogTail(gameDir), ct).ConfigureAwait(false);
        var installedMods = await Task.Run(() => ScanInstalledMods(gameDir), ct).ConfigureAwait(false);

        var combined = BuildCombinedCorpus(crashFileText, recentLogOutput, latestLogTail);
        var excerpt = BuildExcerpt(crashFileText, recentLogOutput, latestLogTail);

        var report = new CrashReport
        {
            InstanceId = instanceId,
            InstanceName = instance?.Name ?? (isEn ? "Unknown Instance" : "Сборка"),
            ExitCode = exitCode,
            CrashReportFilePath = crashFilePath,
            LogExcerpt = excerpt,
            TechnicalRootCause = ExtractPrimaryRootCause(combined),
            OccurredAt = DateTimeOffset.UtcNow
        };

        ApplyDiagnosticRules(report, combined, instance, installedMods, isEn);
        return report;
    }

    private static (string? Path, string Text) ReadLatestCrashFile(string? gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return (null, string.Empty);

        var candidates = new List<FileInfo>();
        try
        {
            var crashDir = Path.Combine(gameDir, "crash-reports");
            if (Directory.Exists(crashDir))
            {
                foreach (var f in Directory.EnumerateFiles(crashDir, "crash-*.txt"))
                    candidates.Add(new FileInfo(f));
            }

            foreach (var f in Directory.EnumerateFiles(gameDir, "hs_err_pid*.log"))
                candidates.Add(new FileInfo(f));
        }
        catch
        {
            // Ignore directory enumeration failures
        }

        var newest = candidates.OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
        if (newest is null)
            return (null, string.Empty);

        try
        {
            var lines = File.ReadLines(newest.FullName).Take(280);
            return (newest.FullName, string.Join(Environment.NewLine, lines));
        }
        catch
        {
            return (newest.FullName, string.Empty);
        }
    }

    private static string ReadLatestLogTail(string? gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir))
            return string.Empty;

        var latestLog = Path.Combine(gameDir, "logs", "latest.log");
        if (!File.Exists(latestLog))
            return string.Empty;

        try
        {
            return string.Join(Environment.NewLine, File.ReadLines(latestLog).TakeLast(240));
        }
        catch
        {
            return string.Empty;
        }
    }

    private static List<InstalledModInfo> ScanInstalledMods(string? gameDir)
    {
        var result = new List<InstalledModInfo>();
        if (string.IsNullOrWhiteSpace(gameDir))
            return result;

        var modsDir = Path.Combine(gameDir, "mods");
        if (!Directory.Exists(modsDir))
            return result;

        try
        {
            foreach (var jarPath in Directory.EnumerateFiles(modsDir, "*.jar").Take(250))
            {
                var info = TryInspectModJar(jarPath);
                if (info is not null)
                    result.Add(info);
            }
        }
        catch
        {
            // Non-fatal mod inspection error
        }

        return result;
    }

    private static InstalledModInfo? TryInspectModJar(string jarPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(jarPath);
            var fileName = Path.GetFileName(jarPath);
            var quiltEntry = zip.GetEntry("quilt.mod.json");
            var fabricEntry = zip.GetEntry("fabric.mod.json");
            var neoEntry = zip.GetEntry("META-INF/neoforge.mods.toml");
            var forgeEntry = zip.GetEntry("META-INF/mods.toml");

            string? modId = null;
            string? displayName = null;
            string? version = null;
            var packages = new List<string>();
            var mixins = new List<string>();

            if (quiltEntry is not null)
            {
                using var stream = quiltEntry.Open();
                using var doc = JsonDocument.Parse(stream);
                var root = doc.RootElement;
                if (root.TryGetProperty("quilt_loader", out var ql) && ql.ValueKind == JsonValueKind.Object)
                {
                    modId = ql.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                    version = ql.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.String ? vEl.GetString() : null;
                    if (ql.TryGetProperty("metadata", out var metaEl) && metaEl.ValueKind == JsonValueKind.Object)
                        displayName = metaEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                }

                if (root.TryGetProperty("mixin", out var mixSingle))
                {
                    if (mixSingle.ValueKind == JsonValueKind.String)
                    {
                        var cfg = mixSingle.GetString();
                        if (!string.IsNullOrWhiteSpace(cfg)) mixins.Add(cfg);
                    }
                    else if (mixSingle.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in mixSingle.EnumerateArray())
                        {
                            var cfg = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(cfg) && !mixins.Contains(cfg, StringComparer.OrdinalIgnoreCase))
                                mixins.Add(cfg);
                        }
                    }
                }
            }

            if (fabricEntry is not null && string.IsNullOrWhiteSpace(modId))
            {
                using var stream = fabricEntry.Open();
                using var doc = JsonDocument.Parse(stream);
                var root = doc.RootElement;
                modId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                displayName = root.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                version = root.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.String ? vEl.GetString() : null;

                if (root.TryGetProperty("entrypoints", out var epEl) && epEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in epEl.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                        foreach (var item in prop.Value.EnumerateArray())
                        {
                            var cls = item.ValueKind == JsonValueKind.String
                                ? item.GetString()
                                : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("value", out var valEl)
                                    ? valEl.GetString()
                                    : null;
                            var pkg = ExtractPackagePrefix(cls);
                            if (!string.IsNullOrWhiteSpace(pkg) && !packages.Contains(pkg, StringComparer.OrdinalIgnoreCase))
                                packages.Add(pkg);
                        }
                    }
                }

                if (root.TryGetProperty("mixins", out var mixEl) && mixEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in mixEl.EnumerateArray())
                    {
                        var cfg = item.ValueKind == JsonValueKind.String
                            ? item.GetString()
                            : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("config", out var cfgEl)
                                ? cfgEl.GetString()
                                : null;
                        if (!string.IsNullOrWhiteSpace(cfg) && !mixins.Contains(cfg, StringComparer.OrdinalIgnoreCase))
                            mixins.Add(cfg);
                    }
                }
            }

            var isForgeLike = neoEntry is not null || forgeEntry is not null;
            if (isForgeLike && string.IsNullOrWhiteSpace(modId))
            {
                var tomlEntry = neoEntry ?? forgeEntry!;
                using var reader = new StreamReader(tomlEntry.Open(), Encoding.UTF8);
                var toml = reader.ReadToEnd();
                foreach (Match m in TomlFieldRegex.Matches(toml))
                {
                    var key = m.Groups[1].Value;
                    var val = m.Groups[2].Value.Trim();
                    if (key == "modId" && string.IsNullOrWhiteSpace(modId)) modId = val;
                    else if (key == "displayName" && string.IsNullOrWhiteSpace(displayName)) displayName = val;
                    else if (key == "version" && string.IsNullOrWhiteSpace(version) && !val.Contains("${")) version = val;
                }
            }

            if (string.IsNullOrWhiteSpace(modId) && !isForgeLike && fabricEntry is null && quiltEntry is null)
                return null;

            return new InstalledModInfo(
                ModId: modId ?? Path.GetFileNameWithoutExtension(fileName),
                DisplayName: string.IsNullOrWhiteSpace(displayName) ? (modId ?? fileName) : displayName,
                Version: version ?? string.Empty,
                FileName: fileName,
                IsFabric: fabricEntry is not null || quiltEntry is not null,
                IsForgeLike: isForgeLike,
                PackagePrefixes: packages,
                MixinConfigs: mixins);
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractPackagePrefix(string? className)
    {
        if (string.IsNullOrWhiteSpace(className))
            return null;

        var cleaned = className.Split("::", 2)[0].Trim();
        var parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
            return null;

        // Use 3 segments (e.g. "net.irisshaders.iris" or "com.simibubi.create") to avoid overly broad "net.fabricmc" matches
        var prefix = string.Join('.', parts.Take(3));
        return IgnoredStackPrefixes.Any(p => (prefix + ".").StartsWith(p, StringComparison.OrdinalIgnoreCase))
            ? null
            : prefix;
    }

    private static string BuildCombinedCorpus(string crashFileText, string liveLog, string latestLogTail)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(crashFileText))
        {
            sb.AppendLine(crashFileText);
            sb.AppendLine("---");
        }
        if (!string.IsNullOrWhiteSpace(liveLog))
        {
            sb.AppendLine(liveLog);
            sb.AppendLine("---");
        }
        if (!string.IsNullOrWhiteSpace(latestLogTail))
        {
            sb.AppendLine(latestLogTail);
        }
        return sb.ToString();
    }

    private static string BuildExcerpt(string crashFileText, string liveLog, string latestLogTail)
    {
        // Crash reports carry their most critical diagnostic header ("Description:", root exception & top frames) at the TOP.
        if (!string.IsNullOrWhiteSpace(crashFileText))
        {
            var crashLines = crashFileText.Split(["\r\n", "\n"], StringSplitOptions.None);
            if (crashLines.Length <= 130)
                return crashFileText;

            var top = crashLines.Take(100).ToList();
            var causedLines = crashLines.Skip(100)
                .Where(l => l.Contains("Caused by:", StringComparison.Ordinal) ||
                            l.Contains("Entity Type:", StringComparison.OrdinalIgnoreCase) ||
                            l.Contains("Block:", StringComparison.OrdinalIgnoreCase) ||
                            l.Contains("Minecraft Version:", StringComparison.OrdinalIgnoreCase) ||
                            l.Contains("Java Version:", StringComparison.OrdinalIgnoreCase))
                .Take(25)
                .ToList();

            if (causedLines.Count > 0)
            {
                top.Add("... [truncated] ...");
                top.AddRange(causedLines);
            }

            return string.Join(Environment.NewLine, top);
        }

        var source = !string.IsNullOrWhiteSpace(liveLog) ? liveLog : latestLogTail;
        if (string.IsNullOrWhiteSpace(source))
            return string.Empty;

        var lines = source.Split(["\r\n", "\n"], StringSplitOptions.None);
        if (lines.Length <= 125)
            return source;

        // Anchor around the first critical error marker instead of blindly chopping the top off
        string[] anchors =
        [
            "Incompatible mods found!",
            "ModResolutionException",
            "ModLoadingException",
            "MixinApplyError",
            "OutOfMemoryError",
            "UnsupportedClassVersionError",
            "Failed to compile shader",
            "EXCEPTION_ACCESS_VIOLATION",
            "Caused by:",
            "ERROR]",
            "FATAL]"
        ];

        var anchorIdx = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (anchors.Any(a => lines[i].Contains(a, StringComparison.OrdinalIgnoreCase)))
            {
                anchorIdx = i;
                break;
            }
        }

        if (anchorIdx >= 0)
        {
            var start = Math.Max(0, anchorIdx - 10);
            var slice = lines.Skip(start).Take(125);
            return string.Join(Environment.NewLine, slice);
        }

        return string.Join(Environment.NewLine, lines.TakeLast(125));
    }

    private static string? ExtractPrimaryRootCause(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var caused = CausedByRegex.Matches(text).Cast<Match>().LastOrDefault();
        if (caused is { Success: true })
            return TrimCause(caused.Groups[1].Value);

        var fabricReq = FabricRequiresLineRegex.Match(text);
        if (fabricReq.Success)
            return TrimCause(fabricReq.Groups[1].Value);

        var nativeFrame = NativeFrameRegex.Match(text);
        if (nativeFrame.Success)
            return TrimCause($"Native frame [{nativeFrame.Groups[1].Value}]");

        var desc = CrashDescRegex.Match(text);
        if (desc.Success)
            return TrimCause(desc.Groups[1].Value);

        return null;
    }

    private static string TrimCause(string raw)
    {
        var s = raw.Trim();
        return s.Length > 180 ? s[..177] + "..." : s;
    }

    private static void ApplyDiagnosticRules(
        CrashReport report,
        string text,
        Instance? instance,
        List<InstalledModInfo> installedMods,
        bool isEn)
    {
        // 0. Minecraft 26.x ClientShutdownWatchdog (graceful exit via menu delayed by a mod's lingering background thread)
        if (ContainsAny(text, "ClientShutdownWatchdog", "Client shutdown from post-main"))
        {
            report.RuleId = "client_shutdown_watchdog";
            report.Severity = CrashSeverity.Info;
            report.Title = isEn
                ? "Delayed Exit Watchdog (Not an In-Game Crash)"
                : "Задержка выхода из игры (ClientShutdownWatchdog)";
            report.Explanation = isEn
                ? "Minecraft closed normally from the menu, but a mod left a background thread running (commonly Essential Mod or HTTP/audio helpers), so the shutdown watchdog terminated the JVM after ~5 seconds with exit code -8. Your worlds and settings are safe."
                : "Minecraft закрылся штатно через меню, но один из модов оставил активный фоновый поток (часто Essential Mod, LyricsPlus или сетевые потоки). Через ~5 секунд встроенный сторожевой таймер Minecraft завершил процесс с кодом -8 — для миров и сохранений это безопасно.";
            report.SuggestedActions = isEn
                ? ["No action is required — your game session ended normally.", "If you want instant exits, check recently added mods that keep background HTTP/media threads alive."]
                : ["Ничего чинить не нужно — игровая сессия завершилась нормально.", "Если хочется мгновенного выхода без задержки в 5 секунд, проверьте моды с фоновыми потоками (например, Essential или LyricsPlus)."];
            return;
        }

        // 1. OutOfMemoryError (Heap / Metaspace / Direct Buffer)
        if (ContainsAny(text, "OutOfMemoryError", "Java heap space", "GC overhead limit exceeded", "Direct buffer memory", "OutOfMemoryError: Metaspace"))
        {
            var isDirect = text.Contains("Direct buffer memory", StringComparison.OrdinalIgnoreCase);
            report.RuleId = "oom_heap";
            report.Severity = CrashSeverity.Critical;
            report.Title = isDirect
                ? (isEn ? "Out of Direct Memory (Shaders / Rendering)" : "Нехватка буферной памяти (Direct Buffer Memory)")
                : (isEn ? "Out of Memory (RAM Exhausted)" : "Нехватка оперативной памяти (OutOfMemoryError)");
            report.Explanation = isDirect
                ? (isEn
                    ? "Minecraft ran out of off-heap native buffer memory, usually caused by heavy shaders, Distant Horizons, or high render distance."
                    : "Minecraft исчерпал нативную буферную память (Direct Buffer). Обычно это происходит из-за тяжёлых шейдеров, высокой дальности прорисовки или модов вроде Distant Horizons.")
                : (isEn
                    ? "Minecraft ran out of allocated Java heap memory. Large modpacks, high render distance, or shaders require more RAM."
                    : "Minecraft исчерпал выделенную память Java (RAM). Крупные модпаки, шейдеры и высокая дальность прорисовки требуют больше памяти.");
            report.SuggestedActions = isEn
                ? ["Increase allocated RAM in Instance Settings → Memory & Java (4–6 GB for medium packs, 6–8 GB for large packs).", "Lower render/simulation distance or temporarily disable heavy shaders.", "Avoid allocating more than 75% of total system memory."]
                : ["Увеличьте объём RAM в «Настройки сборки → Память и Java» (4–6 ГБ для средних сборок, 6–8 ГБ для крупных).", "Снизьте дальность прорисовки или временно отключите тяжёлые шейдеры.", "Не выделяйте игре больше 70–75% от общей оперативной памяти ПК."];
            return;
        }

        // 2. Invalid JVM Arguments / Unable to Reserve Heap
        if (ContainsAny(text, "Unrecognized VM option", "Could not create the Java Virtual Machine", "Invalid maximum heap size", "Could not reserve enough space for", "Improperly specified VM option"))
        {
            report.RuleId = "invalid_jvm_args";
            report.Severity = CrashSeverity.Critical;
            report.Title = isEn ? "Invalid JVM Arguments or RAM Allocation" : "Неверные аргументы JVM или объём памяти";
            report.Explanation = isEn
                ? "Java failed to start because one of the custom JVM flags is unsupported by this Java version, or the requested RAM exceeds available system memory."
                : "Java не смогла запуститься: один из пользовательских JVM-флагов не поддерживается этой версией Java, либо выделено больше RAM, чем свободно в системе.";
            report.SuggestedActions = isEn
                ? ["Open Instance Settings → Memory & Java and clear custom JVM arguments (or remove deprecated flags like -XX:+UseConcMarkSweepGC).", "Lower the allocated RAM slider and verify you are using 64-bit Java."]
                : ["Откройте «Настройки сборки → Память и Java» и очистите пользовательские JVM-аргументы.", "Уменьшите выделенный объём RAM и убедитесь, что используется 64-битная Java."];
            return;
        }

        // 3. Java Version Mismatch
        if (ContainsAny(text, "UnsupportedClassVersionError", "has been compiled by a more recent version of the Java Runtime") ||
            FabricJavaReqRegex.IsMatch(text))
        {
            var m = UnsupportedClassVerRegex.Match(text);
            var jm = FabricJavaReqRegex.Match(text);
            var requiredJava = jm.Success
                ? jm.Groups[1].Value
                : (m.Success && int.TryParse(m.Groups[1].Value, out var major) && major >= 45
                    ? (major - 44).ToString()
                    : "21");

            report.RuleId = "java_mismatch";
            report.Severity = CrashSeverity.Critical;
            report.Title = isEn ? $"Incompatible Java Version (Java {requiredJava} Required)" : $"Несовместимая версия Java (требуется Java {requiredJava})";
            report.Explanation = isEn
                ? $"Minecraft or one of its mods was compiled for Java {requiredJava}, but an older Java runtime was used to launch the game."
                : $"Эта версия Minecraft или один из модов требует Java {requiredJava}, но сборка была запущена на более старой версии Java.";
            report.SuggestedActions = isEn
                ? ["Open Instance Settings → Memory & Java and clear the custom javaw.exe path so Wyden auto-selects Eclipse Temurin.", "Verify Auto-Download Java is enabled in global Settings → Game & Java."]
                : ["Откройте «Настройки сборки → Память и Java» и очистите ручной путь к javaw.exe, чтобы Wyden сам подобрал нужную Eclipse Temurin Java.", "Убедитесь, что в глобальных настройках включено автоскачивание Java."];
            return;
        }

        // 4. OptiFine + Sodium / Iris / Embeddium Conflict
        // Guard carefully against false positives like "[Render thread/INFO]: OptiFine not detected."
        var hasOptiFineInstalled = installedMods.Any(m =>
            m.ModId.Equals("optifine", StringComparison.OrdinalIgnoreCase) ||
            m.ModId.Equals("optifabric", StringComparison.OrdinalIgnoreCase) ||
            m.FileName.Contains("optifine", StringComparison.OrdinalIgnoreCase) ||
            m.FileName.Contains("optifabric", StringComparison.OrdinalIgnoreCase));
        var hasOptiFineEvidence = hasOptiFineInstalled ||
            ContainsAny(text, "net.optifine.", "optifabric", "OptiFine_", "OptiFine HD");
        if (hasOptiFineEvidence && ContainsAny(text, "sodium", "iris", "embeddium", "rubidium"))
        {
            report.RuleId = "optifine_sodium_conflict";
            report.Severity = CrashSeverity.Error;
            AddUnique(report.SuspectedMods, "OptiFine");
            AddUnique(report.SuspectedMods, "Sodium / Iris");
            report.Title = isEn ? "OptiFine Conflicts with Sodium / Iris" : "Конфликт OptiFine с Sodium / Iris";
            report.Explanation = isEn
                ? "OptiFine modifies the same rendering pipeline as Sodium, Iris, and Embeddium, causing an immediate startup crash."
                : "OptiFine несовместим с Sodium, Iris и Embeddium — они одновременно перезаписывают рендер Minecraft.";
            report.SuggestedActions = isEn
                ? ["Open the Mods tab and disable or delete OptiFine.", "Use Iris Shaders (for shaders) + Sodium/Embeddium (for FPS) instead."]
                : ["Откройте вкладку «Моды» и отключите или удалите OptiFine.", "Для шейдеров и высокого FPS используйте связку Sodium + Iris (или Embeddium + Oculus)."];
            return;
        }

        // 5. Sodium <-> Iris Shaders / Indium / Embeddium <-> Oculus Version Conflict
        var hasSodiumIrisPair =
            (ContainsAny(text, "sodium", "me.jellysquid.mods.sodium", "net.caffeinemc.mods.sodium") &&
             ContainsAny(text, "iris", "net.irisshaders.iris", "net.coderbot.iris", "indium", "link.infra.indium")) ||
            (ContainsAny(text, "embeddium", "org.embeddedt.embeddium") &&
             ContainsAny(text, "oculus", "net.irisshaders.oculus"));

        if (hasSodiumIrisPair &&
            ContainsAny(text, "Incompatible mods found!", "ModResolutionException", "ModLoadingException",
                "MixinApplyError", "InvalidMixinException", "MixinTransformerError",
                "NoSuchMethodError", "NoClassDefFoundError", "IncompatibleClassChangeError",
                "breaks", "conflicts with", "requires version"))
        {
            var isIndiumIssue = ContainsAny(text, "indium", "link.infra.indium");
            var isEmbeddiumOculus = ContainsAny(text, "embeddium", "oculus");

            var sodiumInstalled = installedMods.FirstOrDefault(m => m.ModId.Equals("sodium", StringComparison.OrdinalIgnoreCase) || m.ModId.Equals("embeddium", StringComparison.OrdinalIgnoreCase));
            var irisInstalled = installedMods.FirstOrDefault(m => m.ModId.Equals("iris", StringComparison.OrdinalIgnoreCase) || m.ModId.Equals("oculus", StringComparison.OrdinalIgnoreCase));
            var indiumInstalled = installedMods.FirstOrDefault(m => m.ModId.Equals("indium", StringComparison.OrdinalIgnoreCase));

            if (sodiumInstalled is not null) AddUnique(report.SuspectedMods, FormatModChip(sodiumInstalled));
            else AddUnique(report.SuspectedMods, isEmbeddiumOculus ? "Embeddium" : "Sodium");

            if (irisInstalled is not null) AddUnique(report.SuspectedMods, FormatModChip(irisInstalled));
            else if (!isIndiumIssue) AddUnique(report.SuspectedMods, isEmbeddiumOculus ? "Oculus" : "Iris Shaders");

            if (isIndiumIssue)
            {
                if (indiumInstalled is not null) AddUnique(report.SuspectedMods, FormatModChip(indiumInstalled));
                else AddUnique(report.SuspectedMods, "Indium");
            }

            report.RuleId = isIndiumIssue ? "sodium_indium_conflict" : "sodium_iris_conflict";
            report.Severity = CrashSeverity.Error;
            report.Title = isIndiumIssue
                ? (isEn ? "Sodium & Indium Incompatibility" : "Конфликт Sodium и Indium")
                : (isEmbeddiumOculus
                    ? (isEn ? "Embeddium & Oculus Version Mismatch" : "Несовместимые версии Embeddium и Oculus")
                    : (isEn ? "Sodium & Iris Shaders Version Mismatch" : "Конфликт версий Sodium и Iris Shaders"));

            report.Explanation = isIndiumIssue
                ? (isEn
                    ? "Sodium 0.6+ includes built-in Fabric Rendering API (FRAPI) support and breaks older Indium builds."
                    : "Sodium 0.6 и выше уже включает встроенную поддержку Fabric Rendering API, поэтому Indium больше не нужен и вызывает конфликт при запуске.")
                : (isEn
                    ? "Iris Shaders / Oculus requires an exact matching major/minor version of Sodium / Embeddium. Updating one without aligning the other breaks rendering hooks."
                    : "Iris Shaders (или Oculus) жёстко привязан к конкретной ветке версий Sodium (или Embeddium). Если один из модов новее другого, игра падает при запуске.");

            report.SuggestedActions = isIndiumIssue
                ? (isEn
                    ? ["Open the Mods tab and disable or remove Indium (Sodium 0.6+ replaces it natively).", "Alternatively, use 'Upgrade MC' in the instance header to auto-align all rendering mods."]
                    : ["Откройте вкладку «Моды» и отключите или удалите Indium — в Sodium 0.6+ он уже встроен.", "Либо нажмите «Обновить MC» в шапке сборки, чтобы автоматически выровнять совместимые версии."])
                : (isEn
                    ? ["Open the Mods tab and click the version pill next to Sodium or Iris to pick a mutually compatible release.", "Or click 'Upgrade MC' in the instance header — Wyden automatically checks Iris ↔ Sodium dependencies and aligns both without conflicts."]
                    : ["Откройте вкладку «Моды» и нажмите на бейдж версии рядом с Sodium или Iris, чтобы выбрать совместимую пару версий.", "Либо воспользуйтесь кнопкой «Обновить MC» в шапке сборки — Wyden автоматически подбирает совместимую связку Sodium и Iris без конфликтов."]);
            return;
        }

        // 6. Wrong-Loader Mod Installed (e.g. Fabric JAR in Forge/NeoForge or Forge JAR in Fabric)
        var wrongLoaderMods = DetectWrongLoaderMods(instance, installedMods);

        // 7. Fabric Incompatible Mods / Missing Dependencies
        if (ContainsAny(text, "Incompatible mods found!", "ModResolutionException", "Uncaught exception in thread \"main\" net.fabricmc.loader"))
        {
            var mods = ResolveFabricSuspects(text, installedMods);
            foreach (var mod in mods) AddUnique(report.SuspectedMods, mod);
            foreach (var wl in wrongLoaderMods) AddUnique(report.SuspectedMods, wl);

            var reqLines = FabricRequiresLineRegex.Matches(text)
                .Cast<Match>()
                .Select(m => m.Groups[1].Value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();

            if (reqLines.Count > 0)
                report.TechnicalRootCause = TrimCause(reqLines[0]);

            report.RuleId = "fabric_incompatible";
            report.Severity = CrashSeverity.Error;
            report.Title = isEn ? "Incompatible or Missing Fabric Mods" : "Несовместимые моды или нехватка зависимостей (Fabric)";

            if (reqLines.Count > 0)
            {
                report.Explanation = isEn
                    ? $"Fabric Loader reported a dependency conflict: {string.Join(" | ", reqLines)}"
                    : $"Fabric Loader обнаружил конфликт версий или недостающую библиотеку: {string.Join(" | ", reqLines)}";
            }
            else if (mods.Count > 0)
            {
                report.Explanation = isEn
                    ? $"Fabric Loader detected a dependency conflict involving: {string.Join(", ", mods)}."
                    : $"Fabric Loader обнаружил конфликт или недостающие зависимости. Затронутые моды: {string.Join(", ", mods)}.";
            }
            else
            {
                report.Explanation = isEn
                    ? "Fabric Loader could not resolve mod dependencies or detected a mod built for a different Minecraft version."
                    : "Fabric Loader не смог разрешить зависимости модов — не хватает библиотеки (например, Fabric API) либо один из модов под другую версию Minecraft.";
            }

            var actions = new List<string>();
            if (wrongLoaderMods.Count > 0)
            {
                actions.Add(isEn
                    ? $"Remove or replace Forge/NeoForge-only mod(s) found in this Fabric instance: {string.Join(", ", wrongLoaderMods)}."
                    : $"В Fabric-сборке найдены моды только под Forge/NeoForge ({string.Join(", ", wrongLoaderMods)}) — удалите их или замените на Fabric-версии.");
            }
            actions.Add(isEn
                ? "Install any missing required library mods (such as Fabric API, Cloth Config, or GeckoLib) from Browse."
                : "Установите недостающие библиотеки (часто это Fabric API, Cloth Config, Architectury и т.д.) через Каталог.");
            actions.Add(isEn
                ? "Click the version pill on a conflicting mod in the Mods tab to switch to a compatible version, or use 'Upgrade MC'."
                : "Нажмите на бейдж версии проблемного мода на вкладке «Моды», чтобы выбрать совместимую сборку, или используйте «Обновить MC».");
            report.SuggestedActions = actions;
            return;
        }

        // 8. Forge / NeoForge Mod Loading & Dependency Errors
        if (ContainsAny(text, "ModLoadingException", "MissingOrUnsupportedMandatoryDependencies", "Failed to load mod", "Mod Loading has failed", "Missing or unsupported mandatory dependencies"))
        {
            var mods = ExtractForgeMods(text, installedMods);
            foreach (var mod in mods) AddUnique(report.SuspectedMods, mod);
            foreach (var wl in wrongLoaderMods) AddUnique(report.SuspectedMods, wl);

            report.RuleId = "forge_mod_loading";
            report.Severity = CrashSeverity.Error;
            report.Title = isEn ? "Mod Loading Error (Forge / NeoForge)" : "Ошибка загрузки модов (Forge / NeoForge)";
            report.Explanation = mods.Count > 0
                ? (isEn
                    ? $"One or more mods failed during Forge/NeoForge initialization: {string.Join(", ", mods)}."
                    : $"Один или несколько модов не смогли загрузиться в Forge/NeoForge: {string.Join(", ", mods)}.")
                : (isEn
                    ? "Forge/NeoForge encountered a missing dependency or incompatible mod build during startup."
                    : "Forge/NeoForge не смог загрузить один из модов из-за отсутствующей библиотеки или несовместимой версии загрузчика.");

            var actions = new List<string>();
            if (wrongLoaderMods.Count > 0)
            {
                actions.Add(isEn
                    ? $"Remove Fabric-only mod(s) found in this Forge/NeoForge instance: {string.Join(", ", wrongLoaderMods)}."
                    : $"В папке mods найдены Fabric-моды ({string.Join(", ", wrongLoaderMods)}) — они не работают на Forge/NeoForge, отключите или замените их.");
            }
            actions.Add(isEn
                ? "Switch the failing mod to another version directly in the Mods tab, or install its required library from Browse."
                : "Попробуйте выбрать другую версию проблемного мода на вкладке «Моды» или установите требуемую библиотеку из Каталога.");
            actions.Add(isEn
                ? "Temporarily toggle off recently added mods on the Mods tab to isolate the culprit."
                : "Временно отключите недавно добавленные моды тумблером на вкладке «Моды» и перезапустите сборку.");
            report.SuggestedActions = actions;
            return;
        }

        // 9. Duplicate Mods
        if (ContainsAny(text, "DuplicateModsFoundException", "Found duplicate mods", "duplicate mod id", "Duplicate mod"))
        {
            var dups = ExtractUniqueMatches(DuplicateModRegex, text, 1, 5);
            foreach (var d in dups) AddUnique(report.SuspectedMods, ResolveModDisplay(d, installedMods));

            report.RuleId = "duplicate_mods";
            report.Severity = CrashSeverity.Error;
            report.Title = isEn ? "Duplicate Mod Files Detected" : "Обнаружены дубликаты одного мода";
            report.Explanation = dups.Count > 0
                ? (isEn
                    ? $"Two .jar files provide the same mod ID ({string.Join(", ", dups)}) inside the mods folder."
                    : $"В папке mods оказались две версии одного и того же мода ({string.Join(", ", dups)}).")
                : (isEn
                    ? "Two .jar files providing the same mod ID exist in the mods folder simultaneously."
                    : "В папке mods оказались две версии одного и того же мода (два .jar с одинаковым mod ID).");
            report.SuggestedActions = isEn
                ? ["Open the Mods tab and remove the older duplicate .jar file."]
                : ["Откройте вкладку «Моды» и удалите старую копию дублирующегося .jar-файла."];
            return;
        }

        // 10. Shader Pack Compilation Error (Iris / Oculus / OptiFine GLSL)
        if (ContainsAny(text, "Failed to compile shader", "Shader compilation failed", "Program compilation failed", "net.irisshaders.iris.gl.shader.ShaderCompileException", "ShaderCompileException") ||
            (ContainsAny(text, ".fsh", ".vsh", ".gsh") && ContainsAny(text, "GLSL", "Iris", "shader", "compile")))
        {
            var shaderMatch = ShaderErrorRegex.Match(text);
            if (shaderMatch.Success)
                report.TechnicalRootCause = TrimCause(shaderMatch.Value);

            report.RuleId = "shader_compile_error";
            report.Severity = CrashSeverity.Error;
            AddUnique(report.SuspectedMods, "Shader Pack / Iris");
            report.Title = isEn ? "Shader Pack Compilation Error" : "Ошибка компиляции шейдеров";
            report.Explanation = isEn
                ? "Your active shader pack failed to compile on this GPU driver or Iris/Minecraft version."
                : "Выбранный шейдерпак не смог скомпилироваться на текущем драйвере видеокарты или версии Iris / Minecraft.";
            report.SuggestedActions = isEn
                ? ["Open the Shaders tab in the instance and switch to a different shader pack (or disable shaders temporarily).", "Update Iris Shaders and your GPU driver to the latest stable version."]
                : ["Откройте вкладку «Шейдеры» в сборке и выберите другой шейдерпак (либо временно отключите шейдеры).", "Обновите Iris Shaders и драйвер видеокарты до актуальной стабильной версии."];
            return;
        }

        // 11. Mixin Apply / Transformation Error
        if (ContainsAny(text, "MixinApplyError", "InvalidMixinException", "MixinTransformerError", "Critical injection failure"))
        {
            var mixins = ExtractMixinHints(text, installedMods);
            var stackMods = ExtractModsFromStackTrace(text, installedMods);
            foreach (var m in mixins) AddUnique(report.SuspectedMods, m);
            foreach (var sm in stackMods) AddUnique(report.SuspectedMods, sm);

            report.RuleId = "mixin_crash";
            report.Severity = CrashSeverity.Error;
            report.Title = isEn ? "Mod Mixin Conflict" : "Конфликт Mixin между модами";
            report.Explanation = report.SuspectedMods.Count > 0
                ? (isEn
                    ? $"A bytecode patch (Mixin) failed to apply, likely caused by: {string.Join(", ", report.SuspectedMods)}."
                    : $"Один из модов не смог применить Mixin-патч к игре. Вероятный источник: {string.Join(", ", report.SuspectedMods)}.")
                : (isEn
                    ? "Two mods attempted to modify the same Minecraft code in incompatible ways, or a mod does not match this Minecraft patch version."
                    : "Два мода конфликтуют при изменении одного и того же кода Minecraft, либо мод не подходит для точной патч-версии игры.");
            report.SuggestedActions = isEn
                ? ["Open the Mods tab and switch the suspected mod to a newer/compatible version, or click 'Check Updates'.", "Disable the suspected mod temporarily to verify the fix."]
                : ["Откройте вкладку «Моды», нажмите «Обновления» или переключите версию подозреваемого мода.", "Временно отключите подозреваемый мод тумблером и проверьте запуск."];
            return;
        }

        // 12. GPU / OpenGL / GLFW Driver Issue
        if (ContainsAny(text, "GLFW error 65542", "WGL: The driver does not appear to support OpenGL", "Pixel format not accelerated", "OpenGL context"))
        {
            report.RuleId = "opengl_glfw";
            report.Severity = CrashSeverity.Critical;
            report.Title = isEn ? "Graphics Driver / OpenGL Error" : "Ошибка видеодрайвера / OpenGL (GLFW 65542)";
            report.Explanation = isEn
                ? "Windows could not create an OpenGL context for Minecraft. This happens with outdated/generic GPU drivers or Remote Desktop sessions."
                : "Не удалось создать графический контекст OpenGL. Обычно это происходит из-за устаревших драйверов видеокарты или запуска по удалённому рабочему столу (RDP).";
            report.SuggestedActions = isEn
                ? ["Update your NVIDIA, AMD, or Intel GPU driver from the manufacturer's website.", "On laptops, assign javaw.exe to the dedicated GPU in Windows Graphics Settings."]
                : ["Обновите драйвер видеокарты с официального сайта NVIDIA, AMD или Intel.", "На ноутбуках назначьте javaw.exe высокопроизводительную видеокарту в «Параметры Windows → Дисплей → Графика»."];
            return;
        }

        // 13. Native JVM / GPU Access Violation (hs_err_pid)
        if (ContainsAny(text, "EXCEPTION_ACCESS_VIOLATION", "atio6axx.dll", "nvoglv64.dll", "ig75icd64.dll", "igxelpicd64.dll", "A fatal error has been detected by the Java Runtime Environment"))
        {
            var gpuVendor = text.Contains("atio6axx", StringComparison.OrdinalIgnoreCase) ? "AMD (atio6axx.dll)"
                : text.Contains("nvoglv64", StringComparison.OrdinalIgnoreCase) ? "NVIDIA (nvoglv64.dll)"
                : text.Contains("ig75icd", StringComparison.OrdinalIgnoreCase) || text.Contains("igxelpicd", StringComparison.OrdinalIgnoreCase) ? "Intel Graphics"
                : null;

            report.RuleId = "gpu_access_violation";
            report.Severity = CrashSeverity.Critical;
            report.Title = gpuVendor is not null
                ? (isEn ? $"Graphics Driver Crash — {gpuVendor}" : $"Сбой драйвера видеокарты — {gpuVendor}")
                : (isEn ? "Native JVM Access Violation (0xC0000005)" : "Критический сбой JVM / видеодрайвера (ACCESS_VIOLATION)");
            report.Explanation = isEn
                ? "The Java process crashed inside native graphics or OS driver code rather than Java itself."
                : "Игра аварийно завершилась на уровне нативного драйвера видеокарты или ОС (создан файл hs_err_pid).";
            report.SuggestedActions = isEn
                ? ["Install the latest stable GPU driver (avoid beta drivers if crashes started recently).", "Disable third-party overlays (RivaTuner, Overwolf, Discord Overlay) while testing.", "Try toggling off shaders or reducing mipmap levels."]
                : ["Установите последнюю стабильную версию драйвера видеокарты.", "Попробуйте временно отключить оверлеи (Discord Overlay, RivaTuner, MSI Afterburner) и шейдеры.", "Проверьте целостность ОЗУ и не перегревается ли видеокарта."];
            return;
        }

        // 14. Disk Full
        if (ContainsAny(text, "No space left on device", "There is not enough space on the disk", "ENOSPC"))
        {
            report.RuleId = "disk_full";
            report.Severity = CrashSeverity.Critical;
            report.Title = isEn ? "Insufficient Disk Space" : "Недостаточно места на диске";
            report.Explanation = isEn
                ? "Minecraft could not write world saves, logs, or cache files because the drive is full."
                : "Minecraft не смог сохранить данные мира или кэш, так как на диске закончилось свободное место.";
            report.SuggestedActions = isEn
                ? ["Free up several gigabytes on the drive storing your Wyden instances.", "Remove unused old world backups or screenshots if needed."]
                : ["Освободите несколько гигабайт свободного места на диске со сборками Wyden.", "Удалите ненужные старые резервные копии миров или лишние сборки."];
            return;
        }

        // 15. World Session Lock
        if (ContainsAny(text, "SessionLock$ExceptionFailedLock", "already locked (possibly by other Minecraft instance?)", "session.lock"))
        {
            report.RuleId = "world_session_lock";
            report.Severity = CrashSeverity.Warning;
            report.Title = isEn ? "World Save Is Locked by Another Process" : "Мир заблокирован другим процессом";
            report.Explanation = isEn
                ? "Another Minecraft process is still holding the session.lock file for this world, or a previous crash left a stale lock."
                : "Файл session.lock этого мира всё ещё занят другим запущенным процессом Minecraft или остался после зависания игры.";
            report.SuggestedActions = isEn
                ? ["Check Task Manager for any lingering javaw.exe processes and close them.", "If no game is running, delete the session.lock file inside that world's folder and relaunch."]
                : ["Проверьте Диспетчер задач и завершите зависшие процессы javaw.exe.", "Если игра точно не запущена, удалите файл session.lock внутри папки нужного мира."];
            return;
        }

        // 16. Corrupted config (TOML / JSON)
        if (ContainsAny(text, "TomlParsingException", "JsonSyntaxException", "MalformedJsonException", "ConfigLoadingException", "Not enough data available"))
        {
            var cfg = ConfigFileRegex.Match(text);
            var cfgName = cfg.Success ? cfg.Groups[1].Value : null;
            if (!string.IsNullOrWhiteSpace(cfgName))
                AddUnique(report.SuspectedMods, cfgName);

            report.RuleId = "corrupted_config";
            report.Severity = CrashSeverity.Error;
            report.Title = isEn ? "Corrupted Mod Configuration File" : "Повреждённый файл конфигурации мода";
            report.Explanation = cfgName is not null
                ? (isEn
                    ? $"Minecraft failed to parse configuration file '{cfgName}' (often happens after a sudden power loss or improper edit)."
                    : $"Не удалось прочитать конфиг «{cfgName}» — файл повреждён или содержит синтаксическую ошибку.")
                : (isEn
                    ? "A .toml or .json file inside the instance's config/ folder is corrupted."
                    : "Один из файлов .toml / .json в папке config/ повреждён (часто бывает после резкого выключения ПК).");
            report.SuggestedActions = isEn
                ? ["Open the instance's config/ folder and delete or rename the broken config file — the mod will regenerate a clean default on next launch."]
                : ["Откройте папку сборки → config/ и удалите (или переименуйте) повреждённый файл — при следующем запуске мод создаст чистый конфиг заново."];
            return;
        }

        // 17. Ticking Entity / Block Entity / World Corruption
        if (ContainsAny(text, "Ticking entity", "Ticking block entity", "Ticking world", "Exception in server tick loop"))
        {
            var entityMatch = EntityTypeRegex.Match(text);
            var entityInfo = entityMatch.Success ? entityMatch.Groups[1].Value.Trim() : null;
            if (!string.IsNullOrWhiteSpace(entityInfo))
            {
                AddUnique(report.SuspectedMods, entityInfo);
                var colonIdx = entityInfo.IndexOf(':');
                if (colonIdx > 0)
                {
                    var ns = entityInfo[..colonIdx].Trim();
                    if (!ns.Equals("minecraft", StringComparison.OrdinalIgnoreCase))
                        AddUnique(report.SuspectedMods, ResolveModDisplay(ns, installedMods));
                }
            }

            foreach (var sm in ExtractModsFromStackTrace(text, installedMods))
                AddUnique(report.SuspectedMods, sm);

            report.RuleId = "ticking_world";
            report.Severity = CrashSeverity.Error;
            report.Title = isEn ? "World Entity / Block Tick Crash" : "Ошибка сущности или блока в мире (Ticking Entity)";
            report.Explanation = !string.IsNullOrWhiteSpace(entityInfo)
                ? (isEn
                    ? $"Entity or block '{entityInfo}' threw an unhandled error while ticking inside your saved world."
                    : $"Сущность или блок «{entityInfo}» вызвал необработанную ошибку при обновлении тика мира.")
                : (isEn
                    ? "A specific entity or modded block inside your saved world threw an unhandled error while updating."
                    : "Конкретный моб или блок из мода в вашем сохранении вызвал необработанную ошибку при обновлении тика мира.");
            report.SuggestedActions = isEn
                ? ["Restore a recent world ZIP backup from the Worlds tab if you created one.", "Update the offending mod on the Mods tab — ticking crashes are frequently fixed in newer patch builds."]
                : ["Восстановите недавний ZIP-бэкап мира на вкладке «Миры» (если делали резервную копию).", "Обновите подозреваемый мод на вкладке «Моды» — такие ошибки часто исправляют в свежих патчах."];
            return;
        }

        // 18. API Mismatch (NoSuchMethodError / NoClassDefFoundError / AbstractMethodError)
        if (ContainsAny(text, "NoClassDefFoundError", "NoSuchMethodError", "IncompatibleClassChangeError", "ClassNotFoundException", "AbstractMethodError", "LinkageError"))
        {
            foreach (var sm in ExtractModsFromStackTrace(text, installedMods))
                AddUnique(report.SuspectedMods, sm);
            foreach (var wl in wrongLoaderMods)
                AddUnique(report.SuspectedMods, wl);

            report.RuleId = "api_mismatch";
            report.Severity = CrashSeverity.Error;
            report.Title = isEn ? "Mod Version / Library API Mismatch" : "Несовместимость версий модов или библиотек";
            report.Explanation = report.SuspectedMods.Count > 0
                ? (isEn
                    ? $"A mod called a missing class or method from a mismatched dependency. Involved: {string.Join(", ", report.SuspectedMods)}."
                    : $"Мод обратился к отсутствующему классу или методу библиотеки. Затронутые моды: {string.Join(", ", report.SuspectedMods)}.")
                : (isEn
                    ? "A mod tried to call a class or method that does not exist in the currently installed library or Minecraft version."
                    : "Мод обратился к классу или методу, которого нет в установленной библиотеке или в этой версии Minecraft/загрузчика.");
            report.SuggestedActions = isEn
                ? ["Open the Mods tab and click 'Check Updates', or switch the suspected mod to a version matching your Minecraft build.", "Verify all library mods (Fabric API, Architectury, Cloth Config, etc.) are up to date."]
                : ["Откройте вкладку «Моды», нажмите «Обновления» или переключите версию указанного мода на подходящую под ваш Minecraft.", "Проверьте, что все библиотеки (Fabric API, Architectury, Cloth Config и др.) обновлены."];
            return;
        }

        // 19. LWJGL / UnsatisfiedLinkError
        if (ContainsAny(text, "UnsatisfiedLinkError", "Failed to locate library"))
        {
            report.RuleId = "lwjgl_natives";
            report.Severity = CrashSeverity.Error;
            report.Title = isEn ? "Missing or Blocked Native Libraries (LWJGL)" : "Отсутствуют или заблокированы нативные библиотеки (LWJGL)";
            report.Explanation = isEn
                ? "Minecraft could not load a native .dll library. This can happen if antivirus quarantined a DLL or if an x86 (32-bit) Java was selected."
                : "Не удалось загрузить нативную библиотеку .dll — возможно, антивирус заблокировал файл или выбрана 32-битная Java.";
            report.SuggestedActions = isEn
                ? ["Make sure you use 64-bit Java (let Wyden auto-manage Eclipse Temurin x64).", "Check Windows Security / antivirus quarantine and relaunch."]
                : ["Убедитесь, что используется 64-битная Java (отключите ручной путь в настройках для автоподбора Temurin x64).", "Проверьте карантин антивируса / Защитника Windows и повторите запуск."];
            return;
        }

        // 20. Generic Fallback with Stack-Trace Mod Attribution + Wrong-Loader Check
        foreach (var sm in ExtractModsFromStackTrace(text, installedMods))
            AddUnique(report.SuspectedMods, sm);
        foreach (var wl in wrongLoaderMods)
            AddUnique(report.SuspectedMods, wl);

        var rootLine = report.TechnicalRootCause;
        report.RuleId = "generic_crash";
        report.Severity = CrashSeverity.Error;
        report.Title = isEn
            ? $"Unexpected Minecraft Crash (Exit Code {report.ExitCode})"
            : $"Аварийное завершение Minecraft (код {report.ExitCode})";

        if (!string.IsNullOrWhiteSpace(rootLine) && report.SuspectedMods.Count > 0)
        {
            report.Explanation = isEn
                ? $"Crash occurred in stack involving {string.Join(", ", report.SuspectedMods)}. Error: {rootLine}"
                : $"Сбой произошёл в стеке с участием: {string.Join(", ", report.SuspectedMods)}. Ошибка: {rootLine}";
        }
        else if (!string.IsNullOrWhiteSpace(rootLine))
        {
            report.Explanation = isEn ? $"Detected error: {rootLine}" : $"Обнаруженная ошибка: {rootLine}";
        }
        else
        {
            report.Explanation = isEn
                ? "Minecraft exited unexpectedly without matching a known offline rule. Inspect the log excerpt below or use the AI Assistant for deeper analysis."
                : "Игра завершилась аварийно, но причина не совпала с типовыми оффлайн-правилами. Изучите фрагмент лога ниже или используйте ИИ-анализ.";
        }

        report.SuggestedActions = isEn
            ? ["Review the log excerpt below or open the full crash report file.", "If you recently added or updated mods, try disabling or switching versions of the suspected ones in the Mods tab.", "Enable the optional AI Assistant in Settings → Integrations & AI for automated stack-trace analysis."]
            : ["Изучите фрагмент лога ниже или откройте полный файл краш-репорта.", "Если недавно добавляли или обновляли моды — отключите их или переключите версию на вкладке «Моды».", "При желании включите ИИ-помощника в «Настройки → Интеграции и ИИ» для глубокого разбора стектрейса."];
    }

    private static List<string> DetectWrongLoaderMods(Instance? instance, List<InstalledModInfo> installedMods)
    {
        var wrong = new List<string>();
        if (instance is null || installedMods.Count == 0)
            return wrong;

        if (instance.LoaderType is ModLoaderType.Fabric or ModLoaderType.Quilt)
        {
            foreach (var m in installedMods.Where(m => m.IsForgeLike && !m.IsFabric).Take(4))
                wrong.Add($"{m.DisplayName} ({m.FileName})");
        }
        else if (instance.LoaderType is ModLoaderType.Forge or ModLoaderType.NeoForge)
        {
            foreach (var m in installedMods.Where(m => m.IsFabric && !m.IsForgeLike).Take(4))
                wrong.Add($"{m.DisplayName} ({m.FileName})");
        }

        return wrong;
    }

    private static List<string> ResolveFabricSuspects(string text, List<InstalledModInfo> installedMods)
    {
        var list = new List<string>();
        foreach (Match m in FabricModDepRegex.Matches(text))
        {
            var display = m.Groups[1].Value.Trim();
            var modId = m.Groups[2].Value.Trim();
            var ver = m.Groups[3].Value.Trim();

            if (modId.Equals("minecraft", StringComparison.OrdinalIgnoreCase) ||
                modId.Equals("java", StringComparison.OrdinalIgnoreCase) ||
                modId.Equals("fabricloader", StringComparison.OrdinalIgnoreCase) ||
                modId.Equals("quilt_loader", StringComparison.OrdinalIgnoreCase))
                continue;

            var installed = installedMods.FirstOrDefault(im => im.ModId.Equals(modId, StringComparison.OrdinalIgnoreCase));
            var label = installed is not null
                ? FormatModChip(installed)
                : (!string.IsNullOrWhiteSpace(ver) ? $"{display} {ver}" : display);

            AddUnique(list, label);
            if (list.Count >= 6) break;
        }
        return list;
    }

    private static List<string> ExtractForgeMods(string text, List<InstalledModInfo> installedMods)
    {
        var list = new List<string>();
        foreach (Match m in ForgeModErrRegex.Matches(text))
        {
            for (var g = 1; g <= 3; g++)
            {
                var val = m.Groups[g].Value.Trim();
                if (string.IsNullOrWhiteSpace(val) ||
                    val.Equals("minecraft", StringComparison.OrdinalIgnoreCase) ||
                    val.Equals("forge", StringComparison.OrdinalIgnoreCase) ||
                    val.Equals("neoforge", StringComparison.OrdinalIgnoreCase))
                    continue;

                AddUnique(list, ResolveModDisplay(val, installedMods));
            }
            if (list.Count >= 6) break;
        }
        return list;
    }

    private static List<string> ExtractMixinHints(string text, List<InstalledModInfo> installedMods)
    {
        var list = new List<string>();
        foreach (Match m in MixinSourceRegex.Matches(text))
        {
            for (var g = 1; g <= 4; g++)
            {
                var val = m.Groups[g].Value.Trim();
                if (string.IsNullOrWhiteSpace(val))
                    continue;

                var byMixin = installedMods.FirstOrDefault(im =>
                    im.MixinConfigs.Any(c => c.Equals(val, StringComparison.OrdinalIgnoreCase)));
                if (byMixin is not null)
                {
                    AddUnique(list, FormatModChip(byMixin));
                }
                else
                {
                    var normalizedId = val.Replace(".mixins.json", string.Empty, StringComparison.OrdinalIgnoreCase)
                                          .Replace("mixins.", string.Empty, StringComparison.OrdinalIgnoreCase)
                                          .Replace(".json", string.Empty, StringComparison.OrdinalIgnoreCase);
                    AddUnique(list, ResolveModDisplay(normalizedId, installedMods, fallbackRaw: val));
                }
            }
            if (list.Count >= 5) break;
        }
        return list;
    }

    private static List<string> ExtractModsFromStackTrace(string text, List<InstalledModInfo> installedMods)
    {
        var list = new List<string>();
        foreach (Match m in StackFrameRegex.Matches(text))
        {
            var cls = m.Groups[1].Value;
            if (string.IsNullOrWhiteSpace(cls))
                continue;

            if (IgnoredStackPrefixes.Any(p => cls.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                continue;

            // 1. Check installed mods' entrypoint package prefixes
            var matchedInstalled = installedMods.FirstOrDefault(im =>
                im.PackagePrefixes.Any(prefix => cls.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase) ||
                                                 cls.Equals(prefix, StringComparison.OrdinalIgnoreCase)));
            if (matchedInstalled is not null)
            {
                AddUnique(list, FormatModChip(matchedInstalled));
                if (list.Count >= 5) break;
                continue;
            }

            // 2. Check well-known mod packages
            foreach (var (pkg, name) in WellKnownModPackages)
            {
                if (cls.StartsWith(pkg, StringComparison.OrdinalIgnoreCase))
                {
                    var inst = installedMods.FirstOrDefault(im =>
                        im.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                        im.ModId.Equals(name.Split(' ')[0], StringComparison.OrdinalIgnoreCase));
                    AddUnique(list, inst is not null ? FormatModChip(inst) : name);
                    break;
                }
            }

            if (list.Count >= 5) break;
        }
        return list;
    }

    private static string ResolveModDisplay(string modIdOrFile, List<InstalledModInfo> installedMods, string? fallbackRaw = null)
    {
        var inst = installedMods.FirstOrDefault(im =>
            im.ModId.Equals(modIdOrFile, StringComparison.OrdinalIgnoreCase) ||
            im.FileName.Equals(modIdOrFile, StringComparison.OrdinalIgnoreCase));
        if (inst is not null)
            return FormatModChip(inst);

        return fallbackRaw ?? modIdOrFile;
    }

    private static string FormatModChip(InstalledModInfo mod) =>
        string.IsNullOrWhiteSpace(mod.Version)
            ? mod.DisplayName
            : $"{mod.DisplayName} ({mod.Version})";

    private static void AddUnique(List<string> target, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        if (!target.Contains(value, StringComparer.OrdinalIgnoreCase))
            target.Add(value);
    }

    private static bool ContainsAny(string text, params string[] needles) =>
        needles.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static List<string> ExtractUniqueMatches(Regex regex, string text, int groupIndex, int max)
    {
        var list = new List<string>();
        foreach (Match m in regex.Matches(text))
        {
            var val = m.Groups[groupIndex].Value.Trim();
            if (!string.IsNullOrWhiteSpace(val) && !list.Contains(val, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(val);
                if (list.Count >= max) break;
            }
        }
        return list;
    }
}
