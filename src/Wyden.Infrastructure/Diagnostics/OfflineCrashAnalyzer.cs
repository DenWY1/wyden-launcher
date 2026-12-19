using System.Text;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Diagnostics;

/// <summary>
/// Rule-based offline crash analyzer for crash-reports/, hs_err_pid*.log, and latest.log.
/// Identifies common RAM, Java, loader, Mixin, GPU/OpenGL, config, and world failures.
/// </summary>
public sealed class OfflineCrashAnalyzer : ICrashAnalyzer
{
    private static readonly Regex UnsupportedClassVerRegex = new(@"class file version (\d+)\.(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FabricModDepRegex = new(@"Mod '([^']+)' \(([^)]+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ForgeModErrRegex = new(@"Mod File:\s*([^\r\n]+)|Mod ID:\s*'([^']+)'|mod\s+([a-z0-9_\-]{2,32})\s+(?:has failed|requires)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MixinSourceRegex = new(@"from mod ([a-z0-9_\-]+)|mixin config ([a-z0-9_\-\.]+\.json)|in ([a-z0-9_\-]+\.mixins\.json)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ConfigFileRegex = new(@"([a-z0-9_\-\.]+\.(?:toml|json|json5|cfg|properties))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CausedByRegex = new(@"Caused by:\s*([^\r\n]+)", RegexOptions.Compiled);
    private static readonly Regex CrashDescRegex = new(@"Description:\s*([^\r\n]+)", RegexOptions.Compiled);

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

        var combined = BuildCombinedCorpus(crashFileText, recentLogOutput, latestLogTail);
        var excerpt = BuildExcerpt(crashFileText, recentLogOutput, latestLogTail);

        var report = new CrashReport
        {
            InstanceId = instanceId,
            InstanceName = instance?.Name ?? (isEn ? "Unknown Instance" : "Сборка"),
            ExitCode = exitCode,
            CrashReportFilePath = crashFilePath,
            LogExcerpt = excerpt,
            OccurredAt = DateTimeOffset.UtcNow
        };

        ApplyDiagnosticRules(report, combined, instance, isEn);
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
            var lines = File.ReadLines(newest.FullName).Take(240);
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
            return string.Join(Environment.NewLine, File.ReadLines(latestLog).TakeLast(180));
        }
        catch
        {
            return string.Empty;
        }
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
        var source = !string.IsNullOrWhiteSpace(crashFileText)
            ? crashFileText
            : !string.IsNullOrWhiteSpace(liveLog)
                ? liveLog
                : latestLogTail;

        if (string.IsNullOrWhiteSpace(source))
            return string.Empty;

        var lines = source.Split(["\r\n", "\n"], StringSplitOptions.None);
        return lines.Length > 120
            ? string.Join(Environment.NewLine, lines.TakeLast(120))
            : source;
    }

    private static void ApplyDiagnosticRules(CrashReport report, string text, Instance? instance, bool isEn)
    {
        // 1. OutOfMemoryError
        if (ContainsAny(text, "OutOfMemoryError", "Java heap space", "GC overhead limit exceeded", "Direct buffer memory"))
        {
            report.RuleId = "oom_heap";
            report.Severity = CrashSeverity.Critical;
            report.Title = isEn ? "Out of Memory (RAM Exhausted)" : "Нехватка оперативной памяти (OutOfMemoryError)";
            report.Explanation = isEn
                ? "Minecraft ran out of allocated Java heap memory. Large modpacks, high render distance, or shaders require more RAM."
                : "Minecraft исчерпал выделенную память Java (RAM). Крупные модпаки, шейдеры и высокая дальность прорисовки требуют больше памяти.";
            report.SuggestedActions = isEn
                ? ["Increase allocated RAM in Instance Settings → Memory & Java (6–8 GB for modded packs).", "Lower render/simulation distance or disable heavy shaders if your PC has limited RAM.", "Avoid allocating more than 75% of total system memory."]
                : ["Увеличьте объём RAM в «Настройки сборки → Память и Java» (4–6 ГБ для средних сборок, 6–8 ГБ для крупных).", "Снизьте дальность прорисовки или временно отключите тяжёлые шейдеры.", "Не выделяйте игре больше 70–75% от общей оперативной памяти ПК."];
            return;
        }

        // 2. Java version mismatch (UnsupportedClassVersionError)
        if (ContainsAny(text, "UnsupportedClassVersionError", "has been compiled by a more recent version of the Java Runtime"))
        {
            var m = UnsupportedClassVerRegex.Match(text);
            var requiredJava = m.Success && int.TryParse(m.Groups[1].Value, out var major) && major >= 45
                ? (major - 44).ToString()
                : "21";

            report.RuleId = "java_mismatch";
            report.Severity = CrashSeverity.Critical;
            report.Title = isEn ? $"Incompatible Java Version (Java {requiredJava} Required)" : $"Несовместимая версия Java (требуется Java {requiredJava})";
            report.Explanation = isEn
                ? $"Minecraft or one of its mods was compiled for Java {requiredJava}, but an older Java runtime was used to launch the game."
                : $"Эта версия Minecraft или один из модов требует Java {requiredJava}, но сборка была запущена на более старой версии Java.";
            report.SuggestedActions = isEn
                ? ["Open Instance Settings → Memory & Java and uncheck custom javaw.exe so Wyden auto-downloads Eclipse Temurin.", "Verify Auto-Download Java is enabled in global Settings → Game & Java."]
                : ["Откройте «Настройки сборки → Память и Java» и отключите ручной путь к javaw.exe, чтобы лаунчер сам выбрал нужную Eclipse Temurin Java.", "Убедитесь, что в глобальных настройках включено автоскачивание Java."];
            return;
        }

        // 3. OptiFine + Sodium / Iris conflict
        if (ContainsAny(text, "optifine", "net.optifine") && ContainsAny(text, "sodium", "iris", "embeddium", "rubidium"))
        {
            report.RuleId = "optifine_sodium_conflict";
            report.Severity = CrashSeverity.Error;
            report.SuspectedMods.AddRange(["OptiFine", "Sodium / Iris"]);
            report.Title = isEn ? "OptiFine Conflicts with Sodium / Iris" : "Конфликт OptiFine с Sodium / Iris";
            report.Explanation = isEn
                ? "OptiFine modifies the same rendering pipeline as Sodium, Iris, and Embeddium, causing an immediate startup crash."
                : "OptiFine несовместим с Sodium, Iris и Embeddium — они одновременно перезаписывают рендер Minecraft.";
            report.SuggestedActions = isEn
                ? ["Disable or delete OptiFine in the Mods tab.", "Use Iris Shaders (for shaders) + Sodium/Embeddium (for FPS) instead."]
                : ["Отключите или удалите OptiFine на вкладке «Моды».", "Для шейдеров и высокого FPS используйте связку Sodium + Iris (или Embeddium + Oculus)."];
            return;
        }

        // 4. Fabric Incompatible Mods / Missing Dependencies
        if (ContainsAny(text, "Incompatible mods found!", "ModResolutionException", "Uncaught exception in thread \"main\" net.fabricmc.loader"))
        {
            var mods = ExtractUniqueMatches(FabricModDepRegex, text, 1, 6);
            report.RuleId = "fabric_incompatible";
            report.Severity = CrashSeverity.Error;
            report.SuspectedMods.AddRange(mods);
            report.Title = isEn ? "Incompatible or Missing Fabric Mods" : "Несовместимые моды или нехватка зависимостей (Fabric)";
            report.Explanation = mods.Count > 0
                ? (isEn
                    ? $"Fabric Loader detected a dependency conflict involving: {string.Join(", ", mods)}."
                    : $"Fabric Loader обнаружил конфликт или недостающие зависимости. Затронутые моды: {string.Join(", ", mods)}.")
                : (isEn
                    ? "Fabric Loader could not resolve mod dependencies or detected a mod built for a different Minecraft version."
                    : "Fabric Loader не смог разрешить зависимости модов — не хватает библиотеки (например, Fabric API) либо один из модов под другую версию Minecraft.");
            report.SuggestedActions = isEn
                ? ["Install any missing required library mods (such as Fabric API, Cloth Config, or GeckoLib) from Browse.", "Update or disable mods built for a different Minecraft version.", "Check the excerpt below for exact required version ranges."]
                : ["Установите недостающие библиотеки (часто это Fabric API, Cloth Config, Architectury и т.д.) через Каталог.", "Обновите или временно отключите моды, собранные под другую версию Minecraft.", "Посмотрите точные названия и версии зависимостей в фрагменте лога ниже."];
            return;
        }

        // 5. Forge / NeoForge Mod Loading & Dependency Errors
        if (ContainsAny(text, "ModLoadingException", "MissingOrUnsupportedMandatoryDependencies", "Failed to load mod", "Mod Loading has failed"))
        {
            var mods = ExtractForgeMods(text);
            report.RuleId = "forge_mod_loading";
            report.Severity = CrashSeverity.Error;
            report.SuspectedMods.AddRange(mods);
            report.Title = isEn ? "Mod Loading Error (Forge / NeoForge)" : "Ошибка загрузки модов (Forge / NeoForge)";
            report.Explanation = mods.Count > 0
                ? (isEn
                    ? $"One or more mods failed during Forge/NeoForge initialization: {string.Join(", ", mods)}."
                    : $"Один или несколько модов не смогли загрузиться в Forge/NeoForge: {string.Join(", ", mods)}.")
                : (isEn
                    ? "Forge/NeoForge encountered a missing dependency or incompatible mod build during startup."
                    : "Forge/NeoForge не смог загрузить один из модов из-за отсутствующей библиотеки или несовместимой версии загрузчика.");
            report.SuggestedActions = isEn
                ? ["Check if any listed mod requires a companion library or a newer Forge/NeoForge build.", "Temporarily toggle off recently added mods on the Mods tab to isolate the culprit."]
                : ["Проверьте, не требует ли указанный мод вспомогательную библиотеку или более свежую версию Forge/NeoForge.", "Отключите недавно добавленные моды тумблером на вкладке «Моды» и перезапустите сборку."];
            return;
        }

        // 6. Duplicate Mods
        if (ContainsAny(text, "DuplicateModsFoundException", "Found duplicate mods", "duplicate mod id"))
        {
            report.RuleId = "duplicate_mods";
            report.Severity = CrashSeverity.Error;
            report.Title = isEn ? "Duplicate Mod Files Detected" : "Обнаружены дубликаты одного мода";
            report.Explanation = isEn
                ? "Two .jar files providing the same mod ID exist in the mods folder simultaneously."
                : "В папке mods оказались две версии одного и того же мода (два .jar с одинаковым mod ID).";
            report.SuggestedActions = isEn
                ? ["Open the Mods tab and remove the older duplicate .jar file."]
                : ["Откройте вкладку «Моды» и удалите старую копию дублирующегося .jar-файла."];
            return;
        }

        // 7. Mixin Apply Error
        if (ContainsAny(text, "MixinApplyError", "InvalidMixinException", "MixinTransformerError", "Critical injection failure"))
        {
            var mixins = ExtractMixinHints(text);
            report.RuleId = "mixin_crash";
            report.Severity = CrashSeverity.Error;
            report.SuspectedMods.AddRange(mixins);
            report.Title = isEn ? "Mod Mixin Conflict" : "Конфликт Mixin между модами";
            report.Explanation = mixins.Count > 0
                ? (isEn
                    ? $"A bytecode patch (Mixin) failed to apply, likely caused by: {string.Join(", ", mixins)}."
                    : $"Один из модов не смог применить Mixin-патч к игре. Вероятный источник: {string.Join(", ", mixins)}.")
                : (isEn
                    ? "Two mods attempted to modify the same Minecraft code in incompatible ways, or a mod does not match this Minecraft patch version."
                    : "Два мода конфликтуют при изменении одного и того же кода Minecraft, либо мод не подходит для точной версии игры.");
            report.SuggestedActions = isEn
                ? ["Click 'Check Updates' in the Mods tab — updating conflicting mods often resolves Mixin errors.", "Disable the suspected mod temporarily to verify the fix."]
                : ["Нажмите «Обновления» на вкладке «Моды» — свежие версии часто исправляют конфликты Mixin.", "Временно отключите подозреваемый мод тумблером и проверьте запуск."];
            return;
        }

        // 8. GPU / OpenGL / GLFW Driver Issue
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

        // 9. Native JVM / GPU Access Violation (hs_err_pid)
        if (ContainsAny(text, "EXCEPTION_ACCESS_VIOLATION", "atio6axx.dll", "nvoglv64.dll", "ig75icd64.dll", "A fatal error has been detected by the Java Runtime Environment"))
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

        // 10. Corrupted config (TOML / JSON)
        if (ContainsAny(text, "TomlParsingException", "JsonSyntaxException", "MalformedJsonException", "ConfigLoadingException", "Not enough data available"))
        {
            var cfg = ConfigFileRegex.Match(text);
            var cfgName = cfg.Success ? cfg.Groups[1].Value : null;
            if (!string.IsNullOrWhiteSpace(cfgName))
                report.SuspectedMods.Add(cfgName);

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

        // 11. Ticking Entity / Block Entity / World Corruption
        if (ContainsAny(text, "Ticking entity", "Ticking block entity", "Ticking world", "Exception in server tick loop"))
        {
            report.RuleId = "ticking_world";
            report.Severity = CrashSeverity.Error;
            report.Title = isEn ? "World Entity / Block Tick Crash" : "Ошибка сущности или блока в мире (Ticking Entity)";
            report.Explanation = isEn
                ? "A specific entity or modded block inside your saved world threw an unhandled error while updating."
                : "Конкретный моб или блок из мода в вашем сохранении вызвал необработанную ошибку при обновлении тика мира.";
            report.SuggestedActions = isEn
                ? ["Restore a recent world ZIP backup from the Worlds tab if you created one.", "Check the crash excerpt for the offending mod or entity coordinates.", "Updating the responsible mod often fixes ticking crashes without losing the world."]
                : ["Восстановите недавний ZIP-бэкап мира на вкладке «Миры» (если делали резервную копию).", "Проверьте в фрагменте краш-репорта название мода/сущности и попробуйте обновить этот мод."];
            return;
        }

        // 12. API mismatch (NoSuchMethodError / NoClassDefFoundError)
        if (ContainsAny(text, "NoClassDefFoundError", "NoSuchMethodError", "IncompatibleClassChangeError", "ClassNotFoundException"))
        {
            report.RuleId = "api_mismatch";
            report.Severity = CrashSeverity.Error;
            report.Title = isEn ? "Mod Version / Library API Mismatch" : "Несовместимость версий модов или библиотек";
            report.Explanation = isEn
                ? "A mod tried to call a class or method that does not exist in the currently installed library or Minecraft version."
                : "Мод обратился к классу или методу, которого нет в установленной библиотеке или в этой версии Minecraft/загрузчика.";
            report.SuggestedActions = isEn
                ? ["Click 'Check Updates' on the Mods tab and update all mods to matching builds.", "Ensure every mod matches your exact Minecraft version and mod loader."]
                : ["Нажмите «Обновления» на вкладке «Моды» и обновите все моды и библиотеки до совместимых версий.", "Проверьте, что все установленные .jar подходят под вашу версию Minecraft и загрузчик."];
            return;
        }

        // 13. LWJGL / UnsatisfiedLinkError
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

        // 14. Generic fallback with extracted Caused by / Description
        var descMatch = CrashDescRegex.Match(text);
        var causedMatch = CausedByRegex.Matches(text).Cast<Match>().LastOrDefault();
        var rootLine = causedMatch?.Groups[1].Value.Trim() ?? descMatch.Groups[1].Value.Trim();

        report.RuleId = "generic_crash";
        report.Severity = CrashSeverity.Error;
        report.Title = isEn
            ? $"Unexpected Minecraft Crash (Exit Code {report.ExitCode})"
            : $"Аварийное завершение Minecraft (код {report.ExitCode})";
        report.Explanation = !string.IsNullOrWhiteSpace(rootLine)
            ? (isEn ? $"Detected error: {rootLine}" : $"Обнаруженная ошибка: {rootLine}")
            : (isEn
                ? "Minecraft exited unexpectedly without matching a known offline rule. Inspect the log excerpt below or use the AI Assistant for deeper analysis."
                : "Игра завершилась аварийно, но причина не совпала с типовыми оффлайн-правилами. Изучите фрагмент лога ниже или используйте ИИ-анализ.");
        report.SuggestedActions = isEn
            ? ["Review the log excerpt below or open the full crash report file.", "If you recently added or updated mods, try disabling the newest ones.", "Enable the optional AI Assistant in Settings → Integrations & AI for automated stack-trace analysis."]
            : ["Изучите фрагмент лога ниже или откройте полный файл краш-репорта.", "Если вы недавно добавляли моды — временно отключите последние установленные.", "При желании включите ИИ-помощника в «Настройки → Интеграции и ИИ» для глубокого разбора стектрейса."];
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

    private static List<string> ExtractForgeMods(string text)
    {
        var list = new List<string>();
        foreach (Match m in ForgeModErrRegex.Matches(text))
        {
            for (var g = 1; g <= 3; g++)
            {
                var val = m.Groups[g].Value.Trim();
                if (!string.IsNullOrWhiteSpace(val) && !val.Equals("minecraft", StringComparison.OrdinalIgnoreCase))
                {
                    if (!list.Contains(val, StringComparer.OrdinalIgnoreCase))
                        list.Add(val);
                }
            }
            if (list.Count >= 6) break;
        }
        return list;
    }

    private static List<string> ExtractMixinHints(string text)
    {
        var list = new List<string>();
        foreach (Match m in MixinSourceRegex.Matches(text))
        {
            for (var g = 1; g <= 3; g++)
            {
                var val = m.Groups[g].Value.Trim();
                if (!string.IsNullOrWhiteSpace(val) && !list.Contains(val, StringComparer.OrdinalIgnoreCase))
                    list.Add(val);
            }
            if (list.Count >= 5) break;
        }
        return list;
    }
}
