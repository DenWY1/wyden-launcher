using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wyden.Core.Helpers;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Wyden.UI.Controls;
using Wyden.UI.Services;

namespace Wyden.UI.ViewModels;

public sealed class LocalHostLogEntry
{
    public LocalHostLogEntry(string timestamp, string level, string message)
    {
        Timestamp = timestamp;
        Level = level;
        Message = message;
    }

    public string Timestamp { get; }
    public string Level { get; }
    public string Message { get; }
    public string FormattedLine => string.IsNullOrWhiteSpace(Level) ? Message : $"[{Timestamp} {Level}] {Message}";
    public bool IsWarn => string.Equals(Level, "WARN", StringComparison.OrdinalIgnoreCase);
    public bool IsError => string.Equals(Level, "ERROR", StringComparison.OrdinalIgnoreCase);
}

public sealed record ServerBreadcrumbSegment(string Label, string RelativePath, bool IsRoot);

public sealed record CodeEditorLineViewModel(int LineNumber, string Text, FileSyntaxKind SyntaxKind)
{
    public string LineNumberText => LineNumber.ToString();
}

public sealed partial class PropertyEditorRowViewModel : ViewModelBase
{
    private readonly Action<PropertyEditorRowViewModel> _onChanged;
    private bool _suppress;

    public PropertyEditorRowViewModel(string key, string value, int lineIndex, Action<PropertyEditorRowViewModel> onChanged)
    {
        Key = key;
        LineIndex = lineIndex;
        _onChanged = onChanged;
        _value = value;
        IsBoolean = value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("false", StringComparison.OrdinalIgnoreCase);
        _boolValue = value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    public string Key { get; }
    public int LineIndex { get; }
    public bool IsBoolean { get; }
    public bool IsText => !IsBoolean;

    [ObservableProperty] private string _value;
    [ObservableProperty] private bool _boolValue;

    partial void OnValueChanged(string value)
    {
        if (_suppress) return;
        _onChanged(this);
    }

    partial void OnBoolValueChanged(bool value)
    {
        if (_suppress) return;
        _suppress = true;
        try { Value = value ? "true" : "false"; }
        finally { _suppress = false; }
        _onChanged(this);
    }
}

public sealed partial class LocalServerFileRowViewModel : ViewModelBase
{
    private static readonly HashSet<string> EditableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".properties", ".json", ".json5", ".yml", ".yaml", ".toml",
        ".cfg", ".conf", ".ini", ".log", ".mcmeta", ".md", ".csv", ".xml",
        ".bat", ".sh", ".cmd", ".lang", ".snbt", ".env", ".gitignore"
    };

    private readonly ServerHostViewModel? _owner;
    private readonly Action? _onSelectionChanged;

    public LocalServerFileRowViewModel(
        LocalServerFileEntry entry,
        ServerHostViewModel? owner = null,
        Action? onSelectionChanged = null)
    {
        Entry = entry;
        _owner = owner;
        _onSelectionChanged = onSelectionChanged;
    }

    public LocalServerFileEntry Entry { get; }
    public string Name => Entry.Name;
    public string FullPath => Entry.FullPath;
    public string RelativePath => string.IsNullOrWhiteSpace(Entry.RelativePath) ? Entry.Name : Entry.RelativePath;
    public bool IsDirectory => Entry.IsDirectory;
    public bool IsFile => !Entry.IsDirectory;
    public bool IsEnabled => Entry.IsEnabled;
    public bool IsZipArchive => !Entry.IsDirectory && Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    public bool IsPlainFile => !Entry.IsDirectory && !IsZipArchive;
    public bool IsEditableText =>
        !Entry.IsDirectory &&
        Entry.SizeBytes <= 2 * 1024 * 1024 &&
        EditableExtensions.Contains(Path.GetExtension(Name));
    public bool CanClickOpen => IsDirectory || IsEditableText;
    public string ModifiedLabel => Entry.ModifiedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    public string SizeLabel => Entry.IsDirectory
        ? "—"
        : Entry.SizeBytes >= 1024 * 1024
            ? L($"{Entry.SizeBytes / (1024.0 * 1024.0):0.0} МБ", $"{Entry.SizeBytes / (1024.0 * 1024.0):0.0} MB")
            : L($"{Math.Max(1, Entry.SizeBytes / 1024)} КБ", $"{Math.Max(1, Entry.SizeBytes / 1024)} KB");

    [ObservableProperty] private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => _onSelectionChanged?.Invoke();

    [RelayCommand] private Task OpenAsync() => _owner?.OpenFileEntryCommand.ExecuteAsync(this) ?? Task.CompletedTask;
    [RelayCommand] private Task EditAsync() => _owner?.OpenFileEditorCommand.ExecuteAsync(this) ?? Task.CompletedTask;
    [RelayCommand] private Task ExtractAsync() => _owner?.ExtractZipEntryCommand.ExecuteAsync(this) ?? Task.CompletedTask;
    [RelayCommand] private Task ArchiveAsync() => _owner?.ArchiveSingleEntryCommand.ExecuteAsync(this) ?? Task.CompletedTask;
    [RelayCommand] private Task DuplicateAsync() => _owner?.DuplicateFileEntryCommand.ExecuteAsync(this) ?? Task.CompletedTask;
    [RelayCommand] private void Rename() => _owner?.OpenRenameFileModalCommand.Execute(this);
    [RelayCommand] private void Move() => _owner?.OpenMoveFileModalCommand.Execute(this);
    [RelayCommand] private void Reveal() => _owner?.RevealFileInExplorerCommand.Execute(this);
    [RelayCommand] private void Delete() => _owner?.RequestDeleteSingleFileCommand.Execute(this);
}

public sealed class LocalServerBackupRowViewModel : ViewModelBase
{
    public LocalServerBackupRowViewModel(LocalServerBackupInfo info)
    {
        Info = info;
    }

    public LocalServerBackupInfo Info { get; }
    public string FileName => Info.FileName;
    public string FullPath => Info.FullPath;
    public string CreatedLabel => Info.CreatedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    public string SizeLabel => Info.SizeBytes >= 1024 * 1024
        ? L($"{Info.SizeBytes / (1024.0 * 1024.0):0.0} МБ", $"{Info.SizeBytes / (1024.0 * 1024.0):0.0} MB")
        : L($"{Math.Max(1, Info.SizeBytes / 1024)} КБ", $"{Math.Max(1, Info.SizeBytes / 1024)} KB");
}

public sealed class LocalServerPlayerRowViewModel : ViewModelBase
{
    public LocalServerPlayerRowViewModel(LocalServerPlayerEntry entry)
    {
        Entry = entry;
    }

    public LocalServerPlayerEntry Entry { get; }
    public string Name => Entry.Name;
    public string? Uuid => Entry.Uuid;
    public bool IsOp => Entry.IsOp;
    public bool IsWhitelisted => Entry.IsWhitelisted;
    public bool IsBanned => Entry.IsBanned;
}

public sealed partial class ServerCatalogHitRowViewModel : ViewModelBase
{
    private readonly ServerHostViewModel _owner;

    public ServerCatalogHitRowViewModel(ModSearchHit hit, ServerHostViewModel owner)
    {
        Hit = hit;
        _owner = owner;
    }

    public ModSearchHit Hit { get; }
    public string Title => Hit.Title;
    public string Summary => Hit.Summary;
    public string AuthorLabel => string.IsNullOrWhiteSpace(Hit.Author) ? string.Empty : L($"от {Hit.Author}", $"by {Hit.Author}");
    public string PlatformLabel => Hit.Platform == ModPlatform.CurseForge ? "CurseForge" : "Modrinth";
    public bool IsModrinth => Hit.Platform == ModPlatform.Modrinth;
    public bool IsCurseForge => Hit.Platform == ModPlatform.CurseForge;
    public bool HasProjectUrl => !string.IsNullOrWhiteSpace(Hit.ProjectUrl);
    public string DownloadsLabel => FormatDownloads(Hit.Downloads);

    [ObservableProperty] private Bitmap? _iconBitmap;
    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private bool _isInstalled;

    public bool CanInstall => !IsInstalling && !IsInstalled;

    partial void OnIsInstallingChanged(bool value) => OnPropertyChanged(nameof(CanInstall));
    partial void OnIsInstalledChanged(bool value) => OnPropertyChanged(nameof(CanInstall));

    [RelayCommand] private Task InstallAsync() => _owner.InstallServerCatalogHitCommand.ExecuteAsync(this);
    [RelayCommand] private void OpenOnSite() => _owner.OpenServerCatalogHitOnSiteCommand.Execute(this);

    private static string FormatDownloads(long n)
    {
        if (n >= 1_000_000) return $"{n / 1_000_000.0:0.#}M";
        if (n >= 1_000) return $"{n / 1_000.0:0.#}K";
        return n.ToString();
    }
}

public sealed record ServerContentTypeOption(int TypeIndex, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class ServerCoreConflictItemViewModel : ViewModelBase
{
    public ServerCoreConflictItemViewModel(ServerCoreSwitchConflict conflict)
    {
        Conflict = conflict;
        _isSelected = conflict.RecommendedByDefault;
    }

    public ServerCoreSwitchConflict Conflict { get; }
    public ServerCoreFixActionKind ActionKind => Conflict.ActionKind;
    public string Title => L(Conflict.TitleRu, Conflict.TitleEn);
    public string Description => L(Conflict.DescriptionRu, Conflict.DescriptionEn);
    public string? AffectedSummary => Conflict.AffectedSummary;
    public bool HasAffectedSummary => !string.IsNullOrWhiteSpace(Conflict.AffectedSummary);
    public bool IsCritical => Conflict.Severity == ServerCoreConflictSeverity.Critical;
    public bool IsWarning => Conflict.Severity == ServerCoreConflictSeverity.Warning;
    public bool IsInfo => Conflict.Severity == ServerCoreConflictSeverity.Info;
    public string SeverityLabel => Conflict.Severity switch
    {
        ServerCoreConflictSeverity.Critical => L("Критично", "Critical"),
        ServerCoreConflictSeverity.Warning => L("Рекомендуется", "Recommended"),
        _ => L("Опционально", "Optional")
    };

    [ObservableProperty] private bool _isSelected;
}

public sealed partial class LocalHostedServerViewModel : ViewModelBase
{
    public LocalHostedServerViewModel(LocalHostedServerConfig config)
    {
        Config = config;
        _name = config.Name;
        _core = CoreToDisplay(config.Core);
        _minecraftVersion = config.MinecraftVersion;
        _ramMb = config.RamMb;
        _port = config.Port;
        _jvmArgs = config.JvmArgs;
        _javaProfile = ProfileKeyToDisplay(config.JavaProfile);
        _autoRestartOnCrash = config.AutoRestartOnCrash;
        _motd = $"Wyden Local Server — {config.Name}";
    }

    public LocalHostedServerConfig Config { get; }
    public string Id => Config.Id;
    public ObservableCollection<LocalHostLogEntry> ConsoleLogs { get; } = [];

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _core;
    [ObservableProperty] private string _minecraftVersion;
    [ObservableProperty] private int _ramMb;
    [ObservableProperty] private int _port;
    [ObservableProperty] private bool _isOnline;
    [ObservableProperty] private bool _isReady;
    [ObservableProperty] private string _cpuUsageText = "0.0%";
    [ObservableProperty] private string _ramUsedText = "0 МБ";
    [ObservableProperty] private string _diskUsedText = "0 МБ";
    [ObservableProperty] private string _jvmArgs;
    [ObservableProperty] private string _javaProfile;

    // server.properties visual model (version-aware)
    [ObservableProperty] private string _motd;
    [ObservableProperty] private int _maxPlayers = 20;
    [ObservableProperty] private int _gamemodeIndex; // 0=Survival, 1=Creative, 2=Adventure, 3=Spectator
    [ObservableProperty] private int _difficultyIndex = 2; // 0=Peaceful, 1=Easy, 2=Normal, 3=Hard
    [ObservableProperty] private bool _hardcore;
    [ObservableProperty] private bool _forceGamemode;

    // World & generation
    [ObservableProperty] private string _levelName = "world";
    [ObservableProperty] private string _levelSeed = string.Empty;
    [ObservableProperty] private int _levelTypeIndex; // 0=default/normal, 1=flat, 2=large_biomes, 3=amplified
    [ObservableProperty] private bool _generateStructures = true;
    [ObservableProperty] private bool _allowNether = true;
    [ObservableProperty] private int _maxWorldSize = 29999984;
    [ObservableProperty] private int _spawnProtection = 16;
    [ObservableProperty] private bool _spawnMonsters = true;
    [ObservableProperty] private bool _spawnAnimals = true;
    [ObservableProperty] private bool _spawnNpcs = true;

    // Performance & network
    [ObservableProperty] private int _viewDistance = 10;
    [ObservableProperty] private int _simulationDistance = 10; // MC 1.18+
    [ObservableProperty] private int _maxTickTime = 60000;
    [ObservableProperty] private int _networkCompressionThreshold = 256; // MC 1.8+
    [ObservableProperty] private bool _syncChunkWrites = true; // MC 1.16+
    [ObservableProperty] private int _pauseWhenEmptySeconds = 60; // MC 1.21.2+
    [ObservableProperty] private bool _acceptsTransfers; // MC 1.20.5+
    [ObservableProperty] private int _playerIdleTimeout;

    // Security & players
    [ObservableProperty] private bool _onlineMode = true;
    [ObservableProperty] private bool _pvpEnabled = true;
    [ObservableProperty] private bool _whitelistEnabled;
    [ObservableProperty] private bool _enforceWhitelist; // MC 1.13+
    [ObservableProperty] private bool _allowFlight;
    [ObservableProperty] private bool _commandBlocksEnabled;
    [ObservableProperty] private bool _enforceSecureProfile = true; // MC 1.19+
    [ObservableProperty] private bool _enableStatus = true; // MC 1.16+
    [ObservableProperty] private bool _hideOnlinePlayers; // MC 1.18+
    [ObservableProperty] private int _opPermissionLevel = 4;
    [ObservableProperty] private int _functionPermissionLevel = 2; // MC 1.14.4+

    // Resource pack
    [ObservableProperty] private string _resourcePackUrl = string.Empty;
    [ObservableProperty] private string _resourcePackSha1 = string.Empty; // MC 1.9+
    [ObservableProperty] private bool _requireResourcePack; // MC 1.17+
    [ObservableProperty] private string _resourcePackPrompt = string.Empty; // MC 1.17+

    // RCON & Query
    [ObservableProperty] private bool _enableRcon;
    [ObservableProperty] private int _rconPort = 25575;
    [ObservableProperty] private string _rconPassword = string.Empty;
    [ObservableProperty] private bool _enableQuery;
    [ObservableProperty] private int _queryPort = 25565;

    [ObservableProperty] private bool _autoRestartOnCrash = true;

    // Minecraft version feature gates for server.properties
    private bool IsMcAtLeast(string minVer) =>
        !string.IsNullOrWhiteSpace(MinecraftVersion) &&
        SemanticVersionComparer.Compare(MinecraftVersion, minVer) >= 0;

    public bool SupportsMaxWorldSize => IsMcAtLeast("1.8");
    public bool SupportsNetworkCompression => IsMcAtLeast("1.8");
    public bool SupportsResourcePackSha1 => IsMcAtLeast("1.9");
    public bool SupportsEnforceWhitelist => IsMcAtLeast("1.13");
    public bool SupportsFunctionPermissionLevel => IsMcAtLeast("1.14.4");
    public bool SupportsSyncChunkWrites => IsMcAtLeast("1.16");
    public bool SupportsEnableStatus => IsMcAtLeast("1.16");
    public bool SupportsRequireResourcePack => IsMcAtLeast("1.17");
    public bool SupportsSimulationDistance => IsMcAtLeast("1.18");
    public bool SupportsHideOnlinePlayers => IsMcAtLeast("1.18");
    public bool SupportsEnforceSecureProfile => IsMcAtLeast("1.19");
    public bool SupportsAcceptsTransfers => IsMcAtLeast("1.20.5");
    public bool SupportsPauseWhenEmpty => IsMcAtLeast("1.21.2");

    public string PropertiesVersionBadge => L(
        $"Параметры адаптированы под Minecraft {MinecraftVersion}",
        $"Properties tailored for Minecraft {MinecraftVersion}");

    public LocalServerCoreCapabilities Capabilities => DisplayToCore(Core).GetCapabilities();
    public bool SupportsPlugins => Capabilities.SupportsPlugins;
    public bool SupportsMods => Capabilities.SupportsMods;
    public bool SupportsDatapacks => Capabilities.SupportsDatapacks;
    public ModLoaderType? CoreModLoader => Capabilities.ModLoader;

    public string AddressDisplay => $"localhost:{Port}";
    public string CoreVersionLabel => string.IsNullOrWhiteSpace(Config.CoreBuild)
        ? $"{Core} · {MinecraftVersion}"
        : $"{Core} · {MinecraftVersion} ({Config.CoreBuild})";
    public string RamLimitDisplay => L($"{RamMb / 1024.0:0.#} ГБ", $"{RamMb / 1024.0:0.#} GB");
    public string RamMetricsDisplay => $"{RamUsedText} / {RamLimitDisplay}";

    partial void OnPortChanged(int value) => OnPropertyChanged(nameof(AddressDisplay));
    partial void OnCoreChanged(string value)
    {
        OnPropertyChanged(nameof(CoreVersionLabel));
        OnPropertyChanged(nameof(Capabilities));
        OnPropertyChanged(nameof(SupportsPlugins));
        OnPropertyChanged(nameof(SupportsMods));
        OnPropertyChanged(nameof(SupportsDatapacks));
        OnPropertyChanged(nameof(CoreModLoader));
    }
    partial void OnMinecraftVersionChanged(string value)
    {
        OnPropertyChanged(nameof(CoreVersionLabel));
        OnPropertyChanged(nameof(PropertiesVersionBadge));
        OnPropertyChanged(nameof(SupportsMaxWorldSize));
        OnPropertyChanged(nameof(SupportsNetworkCompression));
        OnPropertyChanged(nameof(SupportsResourcePackSha1));
        OnPropertyChanged(nameof(SupportsEnforceWhitelist));
        OnPropertyChanged(nameof(SupportsFunctionPermissionLevel));
        OnPropertyChanged(nameof(SupportsSyncChunkWrites));
        OnPropertyChanged(nameof(SupportsEnableStatus));
        OnPropertyChanged(nameof(SupportsRequireResourcePack));
        OnPropertyChanged(nameof(SupportsSimulationDistance));
        OnPropertyChanged(nameof(SupportsHideOnlinePlayers));
        OnPropertyChanged(nameof(SupportsEnforceSecureProfile));
        OnPropertyChanged(nameof(SupportsAcceptsTransfers));
        OnPropertyChanged(nameof(SupportsPauseWhenEmpty));
    }
    partial void OnRamMbChanged(int value)
    {
        OnPropertyChanged(nameof(RamLimitDisplay));
        OnPropertyChanged(nameof(RamMetricsDisplay));
    }
    partial void OnRamUsedTextChanged(string value) => OnPropertyChanged(nameof(RamMetricsDisplay));

    public void SyncBackToConfig()
    {
        Config.Name = string.IsNullOrWhiteSpace(Name) ? Config.Name : Name.Trim();
        Config.Core = DisplayToCore(Core);
        Config.MinecraftVersion = string.IsNullOrWhiteSpace(MinecraftVersion) ? Config.MinecraftVersion : MinecraftVersion.Trim();
        Config.RamMb = SystemMemoryHelper.ClampRamMb(RamMb);
        Config.Port = Math.Clamp(Port, 1024, 65535);
        Config.JvmArgs = JvmArgs;
        Config.JavaProfile = DisplayToProfileKey(JavaProfile);
        Config.AutoRestartOnCrash = AutoRestartOnCrash;
    }

    public void ApplyServerProperties(IReadOnlyDictionary<string, string> props)
    {
        static bool ReadBool(IReadOnlyDictionary<string, string> d, string key, bool def) =>
            d.TryGetValue(key, out var raw) && bool.TryParse(raw, out var b) ? b : def;

        static int ReadInt(IReadOnlyDictionary<string, string> d, string key, int def) =>
            d.TryGetValue(key, out var raw) && int.TryParse(raw, out var n) ? n : def;

        if (props.TryGetValue("motd", out var m)) Motd = m;
        Port = ReadInt(props, "server-port", Port);
        MaxPlayers = ReadInt(props, "max-players", 20);
        Hardcore = ReadBool(props, "hardcore", false);
        ForceGamemode = ReadBool(props, "force-gamemode", false);

        LevelName = props.TryGetValue("level-name", out var ln) && !string.IsNullOrWhiteSpace(ln) ? ln : "world";
        LevelSeed = props.TryGetValue("level-seed", out var ls) ? ls : string.Empty;
        if (props.TryGetValue("level-type", out var lt))
        {
            var lower = lt.ToLowerInvariant().Replace("minecraft:", string.Empty);
            LevelTypeIndex = lower switch
            {
                "flat" => 1,
                "largebiomes" or "large_biomes" => 2,
                "amplified" => 3,
                _ => 0
            };
        }
        else
        {
            LevelTypeIndex = 0;
        }

        GenerateStructures = ReadBool(props, "generate-structures", true);
        AllowNether = ReadBool(props, "allow-nether", true);
        MaxWorldSize = ReadInt(props, "max-world-size", 29999984);
        SpawnProtection = ReadInt(props, "spawn-protection", 16);
        SpawnMonsters = ReadBool(props, "spawn-monsters", true);
        SpawnAnimals = ReadBool(props, "spawn-animals", true);
        SpawnNpcs = ReadBool(props, "spawn-npcs", true);

        ViewDistance = ReadInt(props, "view-distance", 10);
        SimulationDistance = ReadInt(props, "simulation-distance", 10);
        MaxTickTime = ReadInt(props, "max-tick-time", 60000);
        NetworkCompressionThreshold = ReadInt(props, "network-compression-threshold", 256);
        SyncChunkWrites = ReadBool(props, "sync-chunk-writes", true);
        PauseWhenEmptySeconds = ReadInt(props, "pause-when-empty-seconds", 60);
        AcceptsTransfers = ReadBool(props, "accepts-transfers", false);
        PlayerIdleTimeout = ReadInt(props, "player-idle-timeout", 0);

        OnlineMode = ReadBool(props, "online-mode", true);
        PvpEnabled = ReadBool(props, "pvp", true);
        WhitelistEnabled = ReadBool(props, "white-list", false);
        EnforceWhitelist = ReadBool(props, "enforce-whitelist", false);
        AllowFlight = ReadBool(props, "allow-flight", false);
        CommandBlocksEnabled = ReadBool(props, "enable-command-block", false);
        EnforceSecureProfile = ReadBool(props, "enforce-secure-profile", true);
        EnableStatus = ReadBool(props, "enable-status", true);
        HideOnlinePlayers = ReadBool(props, "hide-online-players", false);
        OpPermissionLevel = Math.Clamp(ReadInt(props, "op-permission-level", 4), 1, 4);
        FunctionPermissionLevel = Math.Clamp(ReadInt(props, "function-permission-level", 2), 1, 4);

        ResourcePackUrl = props.TryGetValue("resource-pack", out var rp) ? rp : string.Empty;
        ResourcePackSha1 = props.TryGetValue("resource-pack-sha1", out var rps) ? rps : string.Empty;
        RequireResourcePack = ReadBool(props, "require-resource-pack", false);
        ResourcePackPrompt = props.TryGetValue("resource-pack-prompt", out var rpp) ? rpp : string.Empty;

        EnableRcon = ReadBool(props, "enable-rcon", false);
        RconPort = ReadInt(props, "rcon.port", 25575);
        RconPassword = props.TryGetValue("rcon.password", out var rpw) ? rpw : string.Empty;
        EnableQuery = ReadBool(props, "enable-query", false);
        QueryPort = ReadInt(props, "query.port", 25565);

        if (props.TryGetValue("gamemode", out var gm))
        {
            GamemodeIndex = gm.ToLowerInvariant() switch
            {
                "creative" or "1" => 1,
                "adventure" or "2" => 2,
                "spectator" or "3" => 3,
                _ => 0
            };
        }

        if (props.TryGetValue("difficulty", out var diff))
        {
            DifficultyIndex = diff.ToLowerInvariant() switch
            {
                "peaceful" or "0" => 0,
                "easy" or "1" => 1,
                "hard" or "3" => 3,
                _ => 2
            };
        }
    }

    public Dictionary<string, string> BuildServerPropertiesUpdates()
    {
        var modernLevelType = IsMcAtLeast("1.19");
        var levelTypeValue = LevelTypeIndex switch
        {
            1 => modernLevelType ? "minecraft:flat" : "FLAT",
            2 => modernLevelType ? "minecraft:large_biomes" : "LARGEBIOMES",
            3 => modernLevelType ? "minecraft:amplified" : "AMPLIFIED",
            _ => modernLevelType ? "minecraft:normal" : "DEFAULT"
        };

        var modernTextEnum = IsMcAtLeast("1.14");
        var gamemodeVal = modernTextEnum
            ? GamemodeIndex switch { 1 => "creative", 2 => "adventure", 3 => "spectator", _ => "survival" }
            : GamemodeIndex switch { 1 => "1", 2 => "2", 3 => "3", _ => "0" };
        var difficultyVal = modernTextEnum
            ? DifficultyIndex switch { 0 => "peaceful", 1 => "easy", 3 => "hard", _ => "normal" }
            : DifficultyIndex switch { 0 => "0", 1 => "1", 3 => "3", _ => "2" };

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["motd"] = Motd,
            ["server-port"] = Math.Clamp(Port, 1024, 65535).ToString(),
            ["max-players"] = Math.Clamp(MaxPlayers, 1, 1000).ToString(),
            ["gamemode"] = gamemodeVal,
            ["difficulty"] = difficultyVal,
            ["hardcore"] = Hardcore ? "true" : "false",
            ["force-gamemode"] = ForceGamemode ? "true" : "false",

            ["level-name"] = string.IsNullOrWhiteSpace(LevelName) ? "world" : LevelName.Trim(),
            ["level-seed"] = LevelSeed.Trim(),
            ["level-type"] = levelTypeValue,
            ["generate-structures"] = GenerateStructures ? "true" : "false",
            ["allow-nether"] = AllowNether ? "true" : "false",
            ["spawn-protection"] = Math.Clamp(SpawnProtection, 0, 256).ToString(),
            ["spawn-monsters"] = SpawnMonsters ? "true" : "false",
            ["spawn-animals"] = SpawnAnimals ? "true" : "false",
            ["spawn-npcs"] = SpawnNpcs ? "true" : "false",

            ["view-distance"] = Math.Clamp(ViewDistance, 2, 32).ToString(),
            ["max-tick-time"] = Math.Clamp(MaxTickTime, -1, 600000).ToString(),
            ["player-idle-timeout"] = Math.Clamp(PlayerIdleTimeout, 0, 1440).ToString(),

            ["online-mode"] = OnlineMode ? "true" : "false",
            ["pvp"] = PvpEnabled ? "true" : "false",
            ["white-list"] = WhitelistEnabled ? "true" : "false",
            ["allow-flight"] = AllowFlight ? "true" : "false",
            ["enable-command-block"] = CommandBlocksEnabled ? "true" : "false",
            ["op-permission-level"] = Math.Clamp(OpPermissionLevel, 1, 4).ToString(),

            ["resource-pack"] = ResourcePackUrl.Trim(),

            ["enable-rcon"] = EnableRcon ? "true" : "false",
            ["rcon.port"] = Math.Clamp(RconPort, 1024, 65535).ToString(),
            ["rcon.password"] = RconPassword,
            ["enable-query"] = EnableQuery ? "true" : "false",
            ["query.port"] = Math.Clamp(QueryPort, 1024, 65535).ToString()
        };

        // Write modern version-gated keys ONLY on Minecraft versions that support them
        if (SupportsMaxWorldSize)
            map["max-world-size"] = Math.Clamp(MaxWorldSize, 1, 29999984).ToString();
        if (SupportsNetworkCompression)
            map["network-compression-threshold"] = Math.Clamp(NetworkCompressionThreshold, -1, 65536).ToString();
        if (SupportsResourcePackSha1)
            map["resource-pack-sha1"] = ResourcePackSha1.Trim();
        if (SupportsEnforceWhitelist)
            map["enforce-whitelist"] = (WhitelistEnabled && EnforceWhitelist) ? "true" : "false";
        if (SupportsFunctionPermissionLevel)
            map["function-permission-level"] = Math.Clamp(FunctionPermissionLevel, 1, 4).ToString();
        if (SupportsSyncChunkWrites)
            map["sync-chunk-writes"] = SyncChunkWrites ? "true" : "false";
        if (SupportsEnableStatus)
            map["enable-status"] = EnableStatus ? "true" : "false";
        if (SupportsRequireResourcePack)
        {
            map["require-resource-pack"] = RequireResourcePack ? "true" : "false";
            map["resource-pack-prompt"] = ResourcePackPrompt;
        }
        if (SupportsSimulationDistance)
            map["simulation-distance"] = Math.Clamp(SimulationDistance, 3, 32).ToString();
        if (SupportsHideOnlinePlayers)
            map["hide-online-players"] = HideOnlinePlayers ? "true" : "false";
        if (SupportsEnforceSecureProfile)
            map["enforce-secure-profile"] = EnforceSecureProfile ? "true" : "false";
        if (SupportsAcceptsTransfers)
            map["accepts-transfers"] = AcceptsTransfers ? "true" : "false";
        if (SupportsPauseWhenEmpty)
            map["pause-when-empty-seconds"] = Math.Clamp(PauseWhenEmptySeconds, 0, 86400).ToString();

        return map;
    }

    public static string CoreToDisplay(LocalServerCoreType core) => core switch
    {
        LocalServerCoreType.Paper => "Paper",
        LocalServerCoreType.Purpur => "Purpur",
        LocalServerCoreType.Spigot => "Spigot",
        LocalServerCoreType.Folia => "Folia",
        LocalServerCoreType.Fabric => "Fabric Server",
        LocalServerCoreType.Quilt => "Quilt Server",
        LocalServerCoreType.NeoForge => "NeoForge Server",
        LocalServerCoreType.Forge => "Forge Server",
        LocalServerCoreType.Mohist => "Mohist (Forge + Plugins)",
        LocalServerCoreType.Youer => "Youer (NeoForge + Plugins)",
        LocalServerCoreType.Banner => "Banner (Fabric + Plugins)",
        LocalServerCoreType.ArclightForge => "Arclight (Forge + Plugins)",
        LocalServerCoreType.ArclightNeoForge => "Arclight (NeoForge + Plugins)",
        LocalServerCoreType.ArclightFabric => "Arclight (Fabric + Plugins)",
        _ => "Vanilla Server"
    };

    public static LocalServerCoreType DisplayToCore(string label) => label switch
    {
        "Paper" => LocalServerCoreType.Paper,
        "Purpur" => LocalServerCoreType.Purpur,
        "Spigot" => LocalServerCoreType.Spigot,
        "Folia" => LocalServerCoreType.Folia,
        "Fabric Server" => LocalServerCoreType.Fabric,
        "Quilt Server" => LocalServerCoreType.Quilt,
        "NeoForge Server" => LocalServerCoreType.NeoForge,
        "Forge Server" => LocalServerCoreType.Forge,
        "Mohist (Forge + Plugins)" => LocalServerCoreType.Mohist,
        "Youer (NeoForge + Plugins)" => LocalServerCoreType.Youer,
        "Banner (Fabric + Plugins)" => LocalServerCoreType.Banner,
        "Arclight (Forge + Plugins)" => LocalServerCoreType.ArclightForge,
        "Arclight (NeoForge + Plugins)" => LocalServerCoreType.ArclightNeoForge,
        "Arclight (Fabric + Plugins)" => LocalServerCoreType.ArclightFabric,
        _ => LocalServerCoreType.Vanilla
    };

    public static string ProfileKeyToDisplay(string key) => key switch
    {
        "25" => "Java 25 (OpenJDK)",
        "21" => "Java 21 (OpenJDK)",
        "17" => "Java 17 (OpenJDK)",
        "16" => "Java 16 (OpenJDK)",
        "11" => "Java 11 (OpenJDK)",
        "8" => "Java 8 (OpenJDK)",
        _ => "Авто (OpenJDK)"
    };

    public static string DisplayToProfileKey(string display)
    {
        if (display.Contains("25", StringComparison.Ordinal)) return "25";
        if (display.Contains("21", StringComparison.Ordinal)) return "21";
        if (display.Contains("17", StringComparison.Ordinal)) return "17";
        if (display.Contains("16", StringComparison.Ordinal)) return "16";
        if (display.Contains("11", StringComparison.Ordinal)) return "11";
        if (display.Contains("Java 8", StringComparison.OrdinalIgnoreCase) || display == "8") return "8";
        return "auto";
    }

    public override string ToString() => Name;
}

public sealed partial class ServerHostViewModel : ViewModelBase
{
    private const int MaxConsoleLinesPerServer = 800;

    private readonly ILocalServerHostService _hostService;
    private readonly IMinecraftVersionCatalog _versionCatalog;
    private readonly IContentCatalogService _catalogService;
    private readonly IPlatformDialogService _dialogService;
    private readonly IServerRepository? _serverRepository;
    private readonly Func<Task>? _onSavedServersChanged;
    private readonly DispatcherTimer _metricsTimer;
    private readonly DispatcherTimer _consoleFlushTimer;
    private readonly ConcurrentQueue<LocalServerLogEventArgs> _pendingConsoleLogs = new();
    private CancellationTokenSource? _createVersionsCts;
    private CancellationTokenSource? _editVersionsCts;
    private CancellationTokenSource? _serverCatalogCts;
    private LocalHostedServerViewModel? _subscribedServer;
    private bool _suppressEditCoreSync;
    private bool _serverCatalogTrimmed;

    public ServerHostViewModel(
        ILocalServerHostService hostService,
        IMinecraftVersionCatalog versionCatalog,
        IContentCatalogService catalogService,
        IPlatformDialogService dialogService,
        IServerRepository? serverRepository = null,
        Func<Task>? onSavedServersChanged = null)
    {
        _hostService = hostService;
        _versionCatalog = versionCatalog;
        _catalogService = catalogService;
        _dialogService = dialogService;
        _serverRepository = serverRepository;
        _onSavedServersChanged = onSavedServersChanged;

        _hostService.LogReceived += OnServerLogReceived;
        _hostService.StateChanged += OnServerStateChanged;

        _metricsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _metricsTimer.Tick += (_, _) => RefreshLiveMetrics();

        _consoleFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _consoleFlushTimer.Tick += (_, _) => FlushPendingConsoleLogs();
    }

    public IReadOnlyList<string> AvailableServerCores { get; } =
    [
        "Vanilla Server",
        "Paper",
        "Purpur",
        "Spigot",
        "Folia",
        "Fabric Server",
        "Quilt Server",
        "NeoForge Server",
        "Forge Server",
        "Mohist (Forge + Plugins)",
        "Youer (NeoForge + Plugins)",
        "Banner (Fabric + Plugins)",
        "Arclight (Forge + Plugins)",
        "Arclight (NeoForge + Plugins)",
        "Arclight (Fabric + Plugins)"
    ];

    public ObservableCollection<string> AvailableVersions { get; } = [];
    public ObservableCollection<string> EditCoreAvailableVersions { get; } = [];

    public IReadOnlyList<string> AvailableJavaProfiles { get; } =
    [
        "Авто (OpenJDK)",
        "Java 25 (OpenJDK)",
        "Java 21 (OpenJDK)",
        "Java 17 (OpenJDK)",
        "Java 16 (OpenJDK)",
        "Java 11 (OpenJDK)",
        "Java 8 (OpenJDK)"
    ];

    public ObservableCollection<LocalHostedServerViewModel> LocalServers { get; } = [];
    public ObservableCollection<LocalHostLogEntry> FilteredConsoleLogs { get; } = [];
    public ObservableCollection<LocalServerFileRowViewModel> ServerFiles { get; } = [];
    public ObservableCollection<LocalServerFileRowViewModel> FilteredServerFiles { get; } = [];
    public ObservableCollection<ServerBreadcrumbSegment> FileBreadcrumbs { get; } = [];
    public ObservableCollection<string> PendingDeleteFileNames { get; } = [];
    public ObservableCollection<LocalServerFileRowViewModel> PluginsOrMods { get; } = [];
    public ObservableCollection<ServerCatalogHitRowViewModel> ServerCatalogHits { get; } = [];
    public ObservableCollection<ServerContentTypeOption> AvailableServerContentTypes { get; } = [];
    public ObservableCollection<ServerCoreConflictItemViewModel> CoreSwitchConflicts { get; } = [];
    public ObservableCollection<LocalServerBackupRowViewModel> ServerBackups { get; } = [];
    public ObservableCollection<LocalServerPlayerRowViewModel> ServerPlayers { get; } = [];

    // Core-aware Server Content Manager & Catalog (Tab 4: Plugins / Mods / Datapacks)
    [ObservableProperty] private int _serverContentSubTabIndex; // 0=Installed, 1=Catalog
    [ObservableProperty] private int _serverContentTypeIndex;   // 0=Plugins, 1=Mods, 2=Datapacks
    [ObservableProperty] private ServerContentTypeOption? _selectedServerContentType;
    [ObservableProperty] private int _serverCatalogPlatformIndex; // 0=All, 1=Modrinth, 2=CurseForge
    [ObservableProperty] private string _serverCatalogSearchQuery = string.Empty;
    [ObservableProperty] private bool _isSearchingServerCatalog;
    [ObservableProperty] private string? _serverCatalogWarning;
    [ObservableProperty] private int _serverCatalogPageIndex;
    [ObservableProperty] private int _serverCatalogTotalHits;
    private bool _suppressContentTypeSync;

    // Staged core/version selection on Tab 5 (only applied on Apply click)
    [ObservableProperty] private string _editTargetCore = "Paper";
    [ObservableProperty] private string _editTargetMinecraftVersion = string.Empty;

    partial void OnEditTargetCoreChanged(string value)
    {
        if (_suppressEditCoreSync || string.IsNullOrWhiteSpace(value))
            return;
        _ = LoadEditVersionsForCoreAsync(value, EditTargetMinecraftVersion);
    }

    // Core-switch & startup conflict resolution modal
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveCoreSwitchModal))] private bool _isCoreSwitchModalOpen;
    public ServerHostViewModel? ActiveCoreSwitchModal => IsCoreSwitchModalOpen ? this : null;
    [ObservableProperty] private bool _isCoreSwitchFixOnlyMode;
    [ObservableProperty] private string _coreSwitchModalHeader = string.Empty;
    [ObservableProperty] private string _coreSwitchTransitionSummary = string.Empty;
    [ObservableProperty] private bool _hasDetectedStartupConflict;
    [ObservableProperty] private string _detectedStartupConflictHint = string.Empty;

    public string CoreSwitchConfirmButtonLabel => IsCoreSwitchFixOnlyMode
        ? L("Исправить выбранное", "Apply selected fixes")
        : L("Применить и установить ядро", "Apply & install core");

    partial void OnIsCoreSwitchFixOnlyModeChanged(bool value) => OnPropertyChanged(nameof(CoreSwitchConfirmButtonLabel));

    public bool IsServerContentInstalled => ServerContentSubTabIndex == 0;
    public bool IsServerContentCatalog => ServerContentSubTabIndex == 1;
    public bool IsServerContentTypePlugins => ServerContentTypeIndex == 0;
    public bool IsServerContentTypeMods => ServerContentTypeIndex == 1;
    public bool IsServerContentTypeDatapacks => ServerContentTypeIndex == 2;
    public bool IsServerCatalogPlatformAll => ServerCatalogPlatformIndex == 0;
    public bool IsServerCatalogPlatformModrinth => ServerCatalogPlatformIndex == 1;
    public bool IsServerCatalogPlatformCurseForge => ServerCatalogPlatformIndex == 2;
    public bool ShowServerCatalogEmpty => !IsSearchingServerCatalog && ServerCatalogHits.Count == 0 && HasSelectedServer;
    public bool CanServerCatalogPrevPage => ServerCatalogPageIndex > 0 && !IsSearchingServerCatalog;
    public bool CanServerCatalogNextPage => (ServerCatalogPageIndex + 1) * 20 < ServerCatalogTotalHits && !IsSearchingServerCatalog;
    public string ServerCatalogPageSummary
    {
        get
        {
            if (ServerCatalogTotalHits <= 0 || ServerCatalogHits.Count == 0) return string.Empty;
            var from = ServerCatalogPageIndex * 20 + 1;
            var to = Math.Min(ServerCatalogTotalHits, from + ServerCatalogHits.Count - 1);
            return L($"{from}–{to} из {ServerCatalogTotalHits:N0}", $"{from}–{to} of {ServerCatalogTotalHits:N0}");
        }
    }

    public string ServerContentCoreHint
    {
        get
        {
            var srv = SelectedServer;
            if (srv is null) return string.Empty;
            return $"{srv.Core} · {srv.MinecraftVersion}";
        }
    }

    partial void OnSelectedServerContentTypeChanged(ServerContentTypeOption? value)
    {
        if (_suppressContentTypeSync || value is null) return;
        if (ServerContentTypeIndex != value.TypeIndex)
            ServerContentTypeIndex = value.TypeIndex;
    }

    partial void OnServerContentSubTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsServerContentInstalled));
        OnPropertyChanged(nameof(IsServerContentCatalog));
        if (value == 1 && SelectedServer is not null)
            _ = SearchServerCatalogAsync(resetPage: true);
        else if (value == 0 && SelectedServer is not null)
            _ = RefreshServerInstalledContentAsync();
    }

    partial void OnServerContentTypeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsServerContentTypePlugins));
        OnPropertyChanged(nameof(IsServerContentTypeMods));
        OnPropertyChanged(nameof(IsServerContentTypeDatapacks));
        if (SelectedServer is null) return;
        if (IsServerContentCatalog)
            _ = SearchServerCatalogAsync(resetPage: true);
        else
            _ = RefreshServerInstalledContentAsync();
    }

    partial void OnServerCatalogPlatformIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsServerCatalogPlatformAll));
        OnPropertyChanged(nameof(IsServerCatalogPlatformModrinth));
        OnPropertyChanged(nameof(IsServerCatalogPlatformCurseForge));
        if (IsServerContentCatalog && SelectedServer is not null)
            _ = SearchServerCatalogAsync(resetPage: true);
    }

    partial void OnIsSearchingServerCatalogChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowServerCatalogEmpty));
        OnPropertyChanged(nameof(CanServerCatalogPrevPage));
        OnPropertyChanged(nameof(CanServerCatalogNextPage));
    }

    private enum FileInputModalMode { CreateFolder, CreateFile, Rename, Move }
    private FileInputModalMode _fileInputMode;
    private string? _fileInputTargetRelativePath;
    private List<string> _pendingDeleteRelativePaths = [];
    private bool _suppressSelectAllSync;

    // File Manager state
    [ObservableProperty] private string _currentFilesRelativePath = string.Empty;
    [ObservableProperty] private string _fileSearchQuery = string.Empty;
    [ObservableProperty] private bool _allFilesSelected;

    public bool CanNavigateFilesUp => !string.IsNullOrWhiteSpace(CurrentFilesRelativePath);
    public int SelectedFilesCount => ServerFiles.Count(f => f.IsSelected);
    public bool HasSelectedFiles => SelectedFilesCount > 0;
    public string SelectedFilesCountLabel => L($"Выбрано: {SelectedFilesCount}", $"Selected: {SelectedFilesCount}");

    // Full inline multi-format file editor (inside Tab 2, no popup modal)
    public ObservableCollection<CodeEditorLineViewModel> ParsedEditorLines { get; } = [];
    public ObservableCollection<PropertyEditorRowViewModel> FilteredPropertyRows { get; } = [];
    private List<PropertyEditorRowViewModel> _allPropertyRows = [];
    private bool _suppressEditorRebuild;

    [ObservableProperty] private bool _isFileEditorOpen;
    [ObservableProperty] private string _editingFileRelativePath = string.Empty;
    [ObservableProperty] private string _editingFileContent = string.Empty;
    [ObservableProperty] private FileSyntaxKind _editingFileSyntaxKind = FileSyntaxKind.Plain;
    [ObservableProperty] private string _editingFileFormatBadge = "TXT";
    [ObservableProperty] private bool _isEditorModeTable;
    [ObservableProperty] private bool _editorWordWrap;
    [ObservableProperty] private string _editorFilterQuery = string.Empty;
    [ObservableProperty] private bool _editorLogWarnErrOnly;
    [ObservableProperty] private string _newPropertyKey = string.Empty;
    [ObservableProperty] private string _newPropertyValue = string.Empty;
    [ObservableProperty] private string? _fileEditorError;
    [ObservableProperty] private bool _isSavingFile;

    public bool IsEditorModeCode => !IsEditorModeTable;
    public bool IsEditorFilteredSyntaxView => IsEditorModeCode && (!string.IsNullOrWhiteSpace(EditorFilterQuery) || (IsLogEditorFile && EditorLogWarnErrOnly));
    public bool IsEditorLiveCodeView => IsEditorModeCode && !IsEditorFilteredSyntaxView;
    public bool CanShowPropertyTableMode => EditingFileSyntaxKind == FileSyntaxKind.Properties;
    public bool IsJsonEditorFile => EditingFileSyntaxKind == FileSyntaxKind.Json;
    public bool IsLogEditorFile => EditingFileSyntaxKind == FileSyntaxKind.Log;
    public TextWrapping EditorTextWrapping => EditorWordWrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
    public string EditorToggleViewLabel => IsEditorModeTable ? L("Подсветка", "Code") : L("Таблица", "Table");
    public string EditorLineNumbersText
    {
        get
        {
            var count = string.IsNullOrEmpty(EditingFileContent) ? 1 : EditingFileContent.Count(c => c == '\n') + 1;
            var capped = Math.Min(count, 4000);
            var sb = new StringBuilder(capped * 4);
            for (var i = 1; i <= capped; i++)
            {
                if (i > 1) sb.Append('\n');
                sb.Append(i);
            }
            return sb.ToString();
        }
    }
    public string EditingFileLineSummary
    {
        get
        {
            var lines = string.IsNullOrEmpty(EditingFileContent) ? 0 : EditingFileContent.Count(c => c == '\n') + 1;
            return L($"UTF-8 · {lines} строк", $"UTF-8 · {lines} lines");
        }
    }

    partial void OnEditingFileContentChanged(string value)
    {
        OnPropertyChanged(nameof(EditingFileLineSummary));
        OnPropertyChanged(nameof(EditorLineNumbersText));
        if (!_suppressEditorRebuild && IsFileEditorOpen)
        {
            if (IsEditorFilteredSyntaxView) RebuildParsedEditorLines();
            else if (IsEditorModeTable) RebuildPropertyRowsFromContent();
        }
    }

    partial void OnIsEditorModeTableChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEditorModeCode));
        OnPropertyChanged(nameof(IsEditorFilteredSyntaxView));
        OnPropertyChanged(nameof(IsEditorLiveCodeView));
        OnPropertyChanged(nameof(EditorToggleViewLabel));
        if (IsFileEditorOpen)
        {
            if (value) RebuildPropertyRowsFromContent();
            else if (IsEditorFilteredSyntaxView) RebuildParsedEditorLines();
        }
    }

    partial void OnEditingFileSyntaxKindChanged(FileSyntaxKind value)
    {
        OnPropertyChanged(nameof(CanShowPropertyTableMode));
        OnPropertyChanged(nameof(IsJsonEditorFile));
        OnPropertyChanged(nameof(IsLogEditorFile));
    }

    partial void OnEditorWordWrapChanged(bool value) => OnPropertyChanged(nameof(EditorTextWrapping));
    partial void OnEditorFilterQueryChanged(string value)
    {
        OnPropertyChanged(nameof(IsEditorFilteredSyntaxView));
        OnPropertyChanged(nameof(IsEditorLiveCodeView));
        if (IsEditorModeTable) ApplyPropertyRowsFilter();
        else if (IsEditorFilteredSyntaxView) RebuildParsedEditorLines();
    }
    partial void OnEditorLogWarnErrOnlyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEditorFilteredSyntaxView));
        OnPropertyChanged(nameof(IsEditorLiveCodeView));
        if (IsEditorFilteredSyntaxView) RebuildParsedEditorLines();
    }

    // File Input modal (Create Folder / Create File / Rename / Move)
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveFileInputModal))] private bool _isFileInputModalOpen;
    public ServerHostViewModel? ActiveFileInputModal => IsFileInputModalOpen ? this : null;
    [ObservableProperty] private string _fileInputModalTitle = string.Empty;
    [ObservableProperty] private string _fileInputModalLabel = string.Empty;
    [ObservableProperty] private string _fileInputModalPlaceholder = string.Empty;
    [ObservableProperty] private string _fileInputModalConfirmLabel = string.Empty;
    [ObservableProperty] private string _fileInputModalText = string.Empty;
    [ObservableProperty] private string? _fileInputModalError;

    // Delete Files confirmation modal
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveDeleteFilesConfirmModal))] private bool _isDeleteFilesConfirmOpen;
    public ServerHostViewModel? ActiveDeleteFilesConfirmModal => IsDeleteFilesConfirmOpen ? this : null;
    [ObservableProperty] private string _deleteFilesSummary = string.Empty;

    // Delete Server confirmation modal
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveDeleteServerConfirmModal))] private bool _isDeleteServerConfirmOpen;
    public ServerHostViewModel? ActiveDeleteServerConfirmModal => IsDeleteServerConfirmOpen ? this : null;
    [ObservableProperty] private bool _deleteServerFilesFromDisk = true;

    public string DeleteServerConfirmName => SelectedServer?.Name ?? string.Empty;
    public string DeleteServerConfirmMeta => SelectedServer?.CoreVersionLabel ?? string.Empty;
    public bool DeleteServerIsCurrentlyRunning => SelectedServer?.IsOnline == true;

    partial void OnCurrentFilesRelativePathChanged(string value)
    {
        OnPropertyChanged(nameof(CanNavigateFilesUp));
        RebuildFileBreadcrumbs();
    }

    partial void OnFileSearchQueryChanged(string value)
    {
        RebuildFilteredFiles();
        NotifyFileSelectionChanged();
    }

    partial void OnAllFilesSelectedChanged(bool value)
    {
        if (_suppressSelectAllSync) return;
        _suppressSelectAllSync = true;
        try
        {
            foreach (var row in FilteredServerFiles)
                row.IsSelected = value;
        }
        finally
        {
            _suppressSelectAllSync = false;
        }
        NotifyFileSelectionChanged();
    }

    // Navigation: 0=Console, 1=Settings, 2=Files, 3=Backups, 4=Plugins, 5=Versions, 6=Players, 7=Startup, 8=Properties
    [ObservableProperty] private int _activeNavIndex;
    [ObservableProperty] private LocalHostedServerViewModel? _selectedServer;
    [ObservableProperty] private int _consoleFilterIndex; // 0=All, 1=Info, 2=Warn/Err
    [ObservableProperty] private string _consoleCommandInput = string.Empty;
    [ObservableProperty] private string _playerActionNameInput = string.Empty;
    [ObservableProperty] private string? _panelNotice;
    [ObservableProperty] private bool _panelNoticeIsError;
    [ObservableProperty] private bool _isBusy;

    partial void OnPanelNoticeChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !PanelNoticeIsError && !IsBusy)
            ScheduleAutoClear("host-notice", () => PanelNotice = null, 4500);
        else
            CancelAutoClear("host-notice");
    }

    // Create Local Server Modal
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ActiveCreateStubModal))] private bool _isCreateStubModalOpen;
    public ServerHostViewModel? ActiveCreateStubModal => IsCreateStubModalOpen ? this : null;
    [ObservableProperty] private string _draftServerName = string.Empty;
    [ObservableProperty] private string _selectedServerCore = "Vanilla Server";
    [ObservableProperty] private string _selectedVersion = string.Empty;
    [ObservableProperty] private bool _isLoadingCreateVersions;
    [ObservableProperty] private bool _isLoadingEditVersions;
    public int MaxAllocatableRamMb => SystemMemoryHelper.MaxAllocatableRamMb;

    [ObservableProperty] private int _draftRamMb = SystemMemoryHelper.RecommendedDefaultRamMb;
    [ObservableProperty] private string _draftPortText = "25565";
    [ObservableProperty] private bool _draftAcceptEula = true;
    [ObservableProperty] private string? _createModalStatus;
    [ObservableProperty] private bool _createModalIsError;

    public bool CanDeployServer => !IsBusy && !IsLoadingCreateVersions && !string.IsNullOrWhiteSpace(SelectedVersion);

    partial void OnSelectedServerCoreChanged(string value)
    {
        if (IsCreateStubModalOpen)
            _ = LoadCreateVersionsForCoreAsync(value, preserveCurrentIfSupported: true);
    }

    partial void OnSelectedVersionChanged(string value) => OnPropertyChanged(nameof(CanDeployServer));
    partial void OnIsLoadingCreateVersionsChanged(bool value) => OnPropertyChanged(nameof(CanDeployServer));

    public event EventHandler? ConsoleOutputAppended;

    public bool HasLocalServers => LocalServers.Count > 0;
    public bool HasSelectedServer => SelectedServer is not null;
    public bool IsSelectedOnline => SelectedServer?.IsOnline == true;
    public bool IsSelectedReady => SelectedServer is { IsOnline: true, IsReady: true };
    public bool IsSelectedStarting => SelectedServer is { IsOnline: true, IsReady: false };
    public bool IsSelectedOffline => SelectedServer is null || !SelectedServer.IsOnline;
    public bool CanStartSelected => SelectedServer is { IsOnline: false } && !IsBusy;
    public bool CanRestartOrStopSelected => SelectedServer is { IsOnline: true } && !IsBusy;

    public string HeaderServerName => SelectedServer?.Name ?? L("Локальный сервер не выбран", "No local server selected");
    public string HeaderAddress => SelectedServer?.AddressDisplay ?? "localhost:25565";
    public string HeaderCoreVersion => SelectedServer?.CoreVersionLabel ?? "—";
    public string HeaderCpu => SelectedServer?.CpuUsageText ?? "0.0%";
    public string HeaderRam => SelectedServer?.RamMetricsDisplay ?? "—";
    public string HeaderDisk => SelectedServer?.DiskUsedText ?? L("0 МБ", "0 MB");

    public bool IsNavConsole => ActiveNavIndex == 0;
    public bool IsNavSettings => ActiveNavIndex == 1;
    public bool IsNavFiles => ActiveNavIndex == 2;
    public bool IsNavBackups => ActiveNavIndex == 3;
    public bool IsNavPlugins => ActiveNavIndex == 4;
    public bool IsNavVersions => ActiveNavIndex == 5;
    public bool IsNavPlayers => ActiveNavIndex == 6;
    public bool IsNavStartup => ActiveNavIndex == 7;
    public bool IsNavProperties => ActiveNavIndex == 8;

    public bool IsConsoleFilterAll => ConsoleFilterIndex == 0;
    public bool IsConsoleFilterInfo => ConsoleFilterIndex == 1;
    public bool IsConsoleFilterWarn => ConsoleFilterIndex == 2;
    public bool HasConsoleLogs => FilteredConsoleLogs.Count > 0;

    public string DraftRamDisplay => L($"{DraftRamMb} МБ ({DraftRamMb / 1024.0:0.#} ГБ)", $"{DraftRamMb} MB ({DraftRamMb / 1024.0:0.#} GB)");

    partial void OnDraftRamMbChanged(int value) => OnPropertyChanged(nameof(DraftRamDisplay));
    partial void OnIsBusyChanged(bool value)
    {
        NotifyServerStateProperties();
        OnPropertyChanged(nameof(CanDeployServer));
        if (!value && !string.IsNullOrWhiteSpace(PanelNotice) && !PanelNoticeIsError)
            ScheduleAutoClear("host-notice", () => PanelNotice = null, 4500);
    }

    partial void OnActiveNavIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsNavConsole));
        OnPropertyChanged(nameof(IsNavSettings));
        OnPropertyChanged(nameof(IsNavFiles));
        OnPropertyChanged(nameof(IsNavBackups));
        OnPropertyChanged(nameof(IsNavPlugins));
        OnPropertyChanged(nameof(IsNavVersions));
        OnPropertyChanged(nameof(IsNavPlayers));
        OnPropertyChanged(nameof(IsNavStartup));
        OnPropertyChanged(nameof(IsNavProperties));

        if (SelectedServer is not null && value is 2 or 3 or 4 or 6 or 8)
            _ = RefreshSelectedServerDataAsync();
        if (value == 4 && SelectedServer is not null)
        {
            EnsureValidServerContentTypeForSelectedCore();
            if (IsServerContentCatalog)
                _ = SearchServerCatalogAsync(resetPage: true);
        }
    }

    partial void OnConsoleFilterIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsConsoleFilterAll));
        OnPropertyChanged(nameof(IsConsoleFilterInfo));
        OnPropertyChanged(nameof(IsConsoleFilterWarn));
        RebuildFilteredConsole();
    }

    partial void OnSelectedServerChanged(LocalHostedServerViewModel? value)
    {
        if (_subscribedServer is not null)
            _subscribedServer.PropertyChanged -= OnSelectedServerPropertyChanged;

        _subscribedServer = value;
        if (_subscribedServer is not null)
            _subscribedServer.PropertyChanged += OnSelectedServerPropertyChanged;

        NotifyServerStateProperties();
        RebuildFilteredConsole();
        IsFileEditorOpen = false;
        HasDetectedStartupConflict = false;
        CurrentFilesRelativePath = string.Empty;
        FileSearchQuery = string.Empty;
        RebuildFileBreadcrumbs();
        EnsureValidServerContentTypeForSelectedCore();
        OnPropertyChanged(nameof(ServerContentCoreHint));
        if (value is not null)
        {
            _suppressEditCoreSync = true;
            try
            {
                EditTargetCore = value.Core;
                EditTargetMinecraftVersion = value.MinecraftVersion;
            }
            finally
            {
                _suppressEditCoreSync = false;
            }

            _ = RefreshSelectedServerDataAsync();
            _ = LoadEditVersionsForCoreAsync(value.Core, value.MinecraftVersion);
            if (IsNavPlugins && IsServerContentCatalog)
                _ = SearchServerCatalogAsync(resetPage: true);
        }
        else
        {
            _serverCatalogCts?.Cancel();
            DisposeServerCatalogIcons();
            EditCoreAvailableVersions.Clear();
            ServerFiles.Clear();
            FilteredServerFiles.Clear();
            ServerCatalogHits.Clear();
            NotifyFileSelectionChanged();
        }
    }

    private void OnSelectedServerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is LocalHostedServerViewModel srv)
        {
            if (e.PropertyName == nameof(LocalHostedServerViewModel.Core))
            {
                EnsureValidServerContentTypeForSelectedCore();
                OnPropertyChanged(nameof(ServerContentCoreHint));
                if (IsNavPlugins && IsServerContentCatalog)
                    _ = SearchServerCatalogAsync(resetPage: true);
            }
            else if (e.PropertyName == nameof(LocalHostedServerViewModel.MinecraftVersion))
            {
                OnPropertyChanged(nameof(ServerContentCoreHint));
            }
        }
    }

    public async Task LoadServersAsync()
    {
        var existingById = LocalServers.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var configs = await _hostService.ListServersAsync();
        var prevSelectedId = SelectedServer?.Id;

        LocalServers.Clear();
        foreach (var cfg in configs)
        {
            if (existingById.TryGetValue(cfg.Id, out var existing))
            {
                existing.IsOnline = _hostService.IsRunning(cfg.Id);
                LocalServers.Add(existing);
            }
            else
            {
                var vm = new LocalHostedServerViewModel(cfg)
                {
                    IsOnline = _hostService.IsRunning(cfg.Id)
                };
                LocalServers.Add(vm);
            }
        }

        SelectedServer = !string.IsNullOrWhiteSpace(prevSelectedId)
            ? LocalServers.FirstOrDefault(s => s.Id == prevSelectedId) ?? LocalServers.FirstOrDefault()
            : LocalServers.FirstOrDefault();

        OnPropertyChanged(nameof(HasLocalServers));
        NotifyServerStateProperties();
        RefreshLiveMetrics();
        if (_serverCatalogTrimmed && IsNavPlugins && IsServerContentCatalog && SelectedServer is not null)
        {
            _serverCatalogTrimmed = false;
            _ = SearchServerCatalogAsync(resetPage: true);
        }
    }

    public Task StopAllServersAsync() => _hostService.StopAllServersAsync();

    private async Task LoadCreateVersionsForCoreAsync(string coreLabel, bool preserveCurrentIfSupported)
    {
        _createVersionsCts?.Cancel();
        _createVersionsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _createVersionsCts = cts;

        IsLoadingCreateVersions = true;
        try
        {
            var core = LocalHostedServerViewModel.DisplayToCore(coreLabel);
            var versions = await _hostService.GetSupportedVersionsForCoreAsync(core, cts.Token);
            if (cts.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested) return;
                var prev = SelectedVersion;
                AvailableVersions.Clear();
                foreach (var v in versions)
                    AvailableVersions.Add(v);

                if (preserveCurrentIfSupported && !string.IsNullOrWhiteSpace(prev) && AvailableVersions.Contains(prev))
                    SelectedVersion = prev;
                else
                    SelectedVersion = AvailableVersions.FirstOrDefault() ?? string.Empty;
            });
        }
        catch
        {
            // Keep existing list on transient error
        }
        finally
        {
            if (_createVersionsCts == cts)
                IsLoadingCreateVersions = false;
        }
    }

    private async Task LoadEditVersionsForCoreAsync(string coreLabel, string? currentVersion)
    {
        _editVersionsCts?.Cancel();
        _editVersionsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _editVersionsCts = cts;

        IsLoadingEditVersions = true;
        try
        {
            var core = LocalHostedServerViewModel.DisplayToCore(coreLabel);
            var versions = await _hostService.GetSupportedVersionsForCoreAsync(core, cts.Token);
            if (cts.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested) return;
                var preferred = string.Equals(EditTargetCore, coreLabel, StringComparison.Ordinal)
                    ? (!string.IsNullOrWhiteSpace(EditTargetMinecraftVersion) ? EditTargetMinecraftVersion : currentVersion)
                    : currentVersion;

                EditCoreAvailableVersions.Clear();
                foreach (var v in versions)
                    EditCoreAvailableVersions.Add(v);

                if (string.Equals(EditTargetCore, coreLabel, StringComparison.Ordinal))
                {
                    if (!string.IsNullOrWhiteSpace(preferred) && EditCoreAvailableVersions.Contains(preferred))
                        EditTargetMinecraftVersion = preferred;
                    else if (SelectedServer is not null &&
                             !string.IsNullOrWhiteSpace(SelectedServer.Config.MinecraftVersion) &&
                             EditCoreAvailableVersions.Contains(SelectedServer.Config.MinecraftVersion))
                        EditTargetMinecraftVersion = SelectedServer.Config.MinecraftVersion;
                    else if (EditCoreAvailableVersions.Count > 0)
                        EditTargetMinecraftVersion = EditCoreAvailableVersions[0];
                }
            });
        }
        catch { /* ignore */ }
        finally
        {
            if (_editVersionsCts == cts)
                IsLoadingEditVersions = false;
        }
    }

    private async Task RefreshSelectedServerDataAsync()
    {
        var srv = SelectedServer;
        if (srv is null) return;

        try
        {
            var props = await _hostService.ReadServerPropertiesAsync(srv.Config);
            if (!ReferenceEquals(SelectedServer, srv)) return;
            srv.ApplyServerProperties(props);

            await RefreshFilesDirectoryAsync();
            if (!ReferenceEquals(SelectedServer, srv)) return;
            await RefreshServerInstalledContentAsync();
            if (!ReferenceEquals(SelectedServer, srv)) return;

            var backups = await _hostService.ListBackupsAsync(srv.Config);
            if (!ReferenceEquals(SelectedServer, srv)) return;
            ServerBackups.Clear();
            foreach (var b in backups) ServerBackups.Add(new LocalServerBackupRowViewModel(b));

            var players = await _hostService.ReadPlayersAsync(srv.Config);
            if (!ReferenceEquals(SelectedServer, srv)) return;
            ServerPlayers.Clear();
            foreach (var pl in players) ServerPlayers.Add(new LocalServerPlayerRowViewModel(pl));
        }
        catch { /* ignore refresh errors */ }
    }

    [RelayCommand]
    private void SelectNav(string idxStr)
    {
        if (int.TryParse(idxStr, out var idx))
            ActiveNavIndex = Math.Clamp(idx, 0, 8);
    }

    [RelayCommand]
    private void SelectConsoleFilter(string idxStr)
    {
        if (int.TryParse(idxStr, out var idx))
            ConsoleFilterIndex = Math.Clamp(idx, 0, 2);
    }

    [RelayCommand]
    private void OpenCreateServerStub()
    {
        CreateModalStatus = null;
        CreateModalIsError = false;
        DraftServerName = L("Новый сервер", "New server");
        DraftRamMb = SystemMemoryHelper.ClampRamMb(DraftRamMb);
        SelectedServerCore = "Vanilla Server";
        IsCreateStubModalOpen = true;
        _ = LoadCreateVersionsForCoreAsync(SelectedServerCore, preserveCurrentIfSupported: false);
    }

    [RelayCommand]
    private void CloseCreateServerStub()
    {
        if (IsBusy) return;
        IsCreateStubModalOpen = false;
    }

    [RelayCommand]
    private async Task CreateLocalServerAsync()
    {
        if (IsBusy) return;
        if (string.IsNullOrWhiteSpace(DraftServerName))
        {
            CreateModalIsError = true;
            CreateModalStatus = L("Введите название сервера.", "Please enter a server name.");
            return;
        }

        var port = int.TryParse(DraftPortText, out var parsedPort) ? Math.Clamp(parsedPort, 1024, 65535) : 25565;
        var core = LocalHostedServerViewModel.DisplayToCore(SelectedServerCore);

        IsBusy = true;
        CreateModalIsError = false;
        CreateModalStatus = L("Подготовка и загрузка ядра сервера...", "Downloading and preparing server core...");
        try
        {
            var progress = new Progress<string>(msg => CreateModalStatus = msg);
            var created = await _hostService.CreateServerAsync(
                DraftServerName.Trim(),
                core,
                SelectedVersion,
                DraftRamMb,
                port,
                DraftAcceptEula,
                progress);

            var vm = new LocalHostedServerViewModel(created);
            LocalServers.Insert(0, vm);
            SelectedServer = vm;
            OnPropertyChanged(nameof(HasLocalServers));
            IsCreateStubModalOpen = false;
            CreateModalStatus = null;

            PanelNoticeIsError = false;
            PanelNotice = L($"Сервер «{created.Name}» создан и готов к запуску.", $"Server \"{created.Name}\" created and ready to start.");
            await RefreshSelectedServerDataAsync();
        }
        catch (Exception ex)
        {
            CreateModalIsError = true;
            CreateModalStatus = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task StartSelectedServerAsync()
    {
        if (SelectedServer is null || IsBusy || SelectedServer.IsOnline) return;
        var target = SelectedServer;
        IsBusy = true;
        PanelNoticeIsError = false;
        PanelNotice = L($"Запуск «{target.Name}»...", $"Starting \"{target.Name}\"...");
        try
        {
            target.SyncBackToConfig();
            await _hostService.SaveServerConfigAsync(target.Config);
            var progress = new Progress<string>(msg => PanelNotice = msg);
            await _hostService.StartServerAsync(target.Id, progress);
            target.IsOnline = true;
            target.IsReady = false;
            NotifyServerStateProperties();
            PanelNotice = L($"Сервер «{target.Name}» запускается (localhost:{target.Port}).", $"Server \"{target.Name}\" starting on localhost:{target.Port}.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = L($"Ошибка запуска: {ex.Message}", $"Start failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task StopSelectedServerAsync()
    {
        if (SelectedServer is null || !SelectedServer.IsOnline) return;
        var target = SelectedServer;
        IsBusy = true;
        PanelNoticeIsError = false;
        PanelNotice = L($"Остановка «{target.Name}» (сохранение мира)...", $"Stopping \"{target.Name}\" (saving world)...");
        try
        {
            await _hostService.StopServerAsync(target.Id, forceKill: false);
            target.IsOnline = false;
            target.IsReady = false;
            NotifyServerStateProperties();
            PanelNotice = L($"Сервер «{target.Name}» остановлен.", $"Server \"{target.Name}\" stopped.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = L($"Ошибка остановки: {ex.Message}", $"Stop failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RestartSelectedServerAsync()
    {
        if (SelectedServer is null || IsBusy) return;
        var target = SelectedServer;
        IsBusy = true;
        PanelNoticeIsError = false;
        PanelNotice = L($"Перезапуск «{target.Name}»...", $"Restarting \"{target.Name}\"...");
        try
        {
            await _hostService.RestartServerAsync(target.Id);
            target.IsOnline = _hostService.IsRunning(target.Id);
            target.IsReady = false;
            NotifyServerStateProperties();
            PanelNotice = L($"Сервер «{target.Name}» перезапущен.", $"Server \"{target.Name}\" restarted.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = L($"Ошибка перезапуска: {ex.Message}", $"Restart failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SendConsoleCommandAsync()
    {
        if (SelectedServer is null || string.IsNullOrWhiteSpace(ConsoleCommandInput))
            return;

        var cmd = ConsoleCommandInput.Trim();
        ConsoleCommandInput = string.Empty;

        AppendConsoleLine(SelectedServer, DateTimeOffset.Now, $"> {cmd}", isError: false);

        if (!SelectedServer.IsOnline)
        {
            AppendConsoleLine(SelectedServer, DateTimeOffset.Now, L("[Wyden] Сервер остановлен — запустите его для отправки команд.", "[Wyden] Server is offline — start it to send commands."), isError: true);
            return;
        }

        try
        {
            await _hostService.SendCommandAsync(SelectedServer.Id, cmd);
        }
        catch (Exception ex)
        {
            AppendConsoleLine(SelectedServer, DateTimeOffset.Now, $"[Wyden] {ex.Message}", isError: true);
        }
    }

    [RelayCommand]
    private void ClearHostConsole()
    {
        if (SelectedServer is null) return;
        SelectedServer.ConsoleLogs.Clear();
        RebuildFilteredConsole();
    }

    [RelayCommand]
    private void ApplyHostJvmPreset(string preset)
    {
        if (SelectedServer is null) return;
        SelectedServer.JvmArgs = preset switch
        {
            "Aikar" => "-XX:+UseG1GC -XX:+ParallelRefProcEnabled -XX:MaxGCPauseMillis=200 -XX:+UnlockExperimentalVMOptions -XX:+DisableExplicitGC -XX:G1NewSizePercent=30 -XX:G1MaxNewSizePercent=40",
            "ZGC" => "-XX:+UseZGC -XX:+ZGenerational",
            _ => "-XX:+UseG1GC -XX:+UnlockExperimentalVMOptions"
        };
    }

    [RelayCommand]
    private async Task SaveSelectedServerSettingsAsync()
    {
        if (SelectedServer is null) return;
        try
        {
            SelectedServer.SyncBackToConfig();
            await _hostService.SaveServerConfigAsync(SelectedServer.Config);
            await _hostService.WriteServerPropertiesAsync(SelectedServer.Config, new Dictionary<string, string>
            {
                ["server-port"] = SelectedServer.Port.ToString()
            });
            NotifyServerStateProperties();
            PanelNoticeIsError = false;
            PanelNotice = L("Настройки сервера сохранены.", "Server settings saved.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    [RelayCommand]
    private async Task SaveServerPropertiesAsync()
    {
        if (SelectedServer is null) return;
        try
        {
            SelectedServer.SyncBackToConfig();
            await _hostService.SaveServerConfigAsync(SelectedServer.Config);
            await _hostService.WriteServerPropertiesAsync(SelectedServer.Config, SelectedServer.BuildServerPropertiesUpdates());
            if (SelectedServer.IsOnline)
            {
                try
                {
                    await _hostService.SendCommandAsync(SelectedServer.Id, SelectedServer.WhitelistEnabled ? "whitelist on" : "whitelist off");
                }
                catch { /* ignore live console sync error */ }
            }
            NotifyServerStateProperties();
            PanelNoticeIsError = false;
            PanelNotice = SelectedServer.IsOnline
                ? L("Файл server.properties сохранён (whitelist применён сразу, для остальных параметров перезапустите сервер).", "server.properties saved (whitelist applied live; restart server for other changes).")
                : L("Файл server.properties сохранён.", "server.properties saved.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    [RelayCommand]
    private void RequestDeleteSelectedServer()
    {
        if (SelectedServer is null || IsBusy) return;
        DeleteServerFilesFromDisk = true;
        OnPropertyChanged(nameof(DeleteServerConfirmName));
        OnPropertyChanged(nameof(DeleteServerConfirmMeta));
        OnPropertyChanged(nameof(DeleteServerIsCurrentlyRunning));
        IsDeleteServerConfirmOpen = true;
    }

    [RelayCommand]
    private void CancelDeleteSelectedServer()
    {
        if (IsBusy) return;
        IsDeleteServerConfirmOpen = false;
    }

    [RelayCommand]
    private async Task ConfirmDeleteSelectedServerAsync()
    {
        if (SelectedServer is null || IsBusy) return;
        var target = SelectedServer;
        var deleteFiles = DeleteServerFilesFromDisk;
        IsBusy = true;
        try
        {
            await _hostService.DeleteServerAsync(target.Id, deleteFiles: deleteFiles);
            IsDeleteServerConfirmOpen = false;
            LocalServers.Remove(target);
            SelectedServer = LocalServers.FirstOrDefault();
            OnPropertyChanged(nameof(HasLocalServers));
            NotifyServerStateProperties();
            PanelNoticeIsError = false;
            PanelNotice = L($"Сервер «{target.Name}» удалён.", $"Server \"{target.Name}\" deleted.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public bool TryDismissActiveModal()
    {
        if (IsCoreSwitchModalOpen) { CancelCoreSwitchModal(); return true; }
        if (IsFileEditorOpen) { CloseFileEditor(); return true; }
        if (IsFileInputModalOpen) { CloseFileInputModal(); return true; }
        if (IsDeleteFilesConfirmOpen) { CancelDeleteFiles(); return true; }
        if (IsDeleteServerConfirmOpen) { CancelDeleteSelectedServer(); return true; }
        if (IsCreateStubModalOpen) { CloseCreateServerStub(); return true; }
        return false;
    }

    // Server file manager

    private async Task RefreshFilesDirectoryAsync()
    {
        var srv = SelectedServer;
        if (srv is null) return;

        IReadOnlyList<LocalServerFileEntry> files;
        try
        {
            files = await _hostService.ListFilesAsync(srv.Config, CurrentFilesRelativePath);
        }
        catch
        {
            if (!ReferenceEquals(SelectedServer, srv)) return;
            CurrentFilesRelativePath = string.Empty;
            files = await _hostService.ListFilesAsync(srv.Config, null);
        }

        if (!ReferenceEquals(SelectedServer, srv)) return;

        ServerFiles.Clear();
        foreach (var f in files)
            ServerFiles.Add(new LocalServerFileRowViewModel(f, this, NotifyFileSelectionChanged));

        RebuildFileBreadcrumbs();
        RebuildFilteredFiles();
        NotifyFileSelectionChanged();
    }

    private void RebuildFileBreadcrumbs()
    {
        FileBreadcrumbs.Clear();
        FileBreadcrumbs.Add(new ServerBreadcrumbSegment("/", string.Empty, IsRoot: true));
        if (string.IsNullOrWhiteSpace(CurrentFilesRelativePath))
            return;

        var parts = CurrentFilesRelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var acc = string.Empty;
        foreach (var part in parts)
        {
            acc = string.IsNullOrEmpty(acc) ? part : $"{acc}/{part}";
            FileBreadcrumbs.Add(new ServerBreadcrumbSegment(part, acc, IsRoot: false));
        }
    }

    private void RebuildFilteredFiles()
    {
        FilteredServerFiles.Clear();
        var q = FileSearchQuery.Trim();
        foreach (var row in ServerFiles)
        {
            if (string.IsNullOrEmpty(q) || row.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                FilteredServerFiles.Add(row);
        }
    }

    private void NotifyFileSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedFilesCount));
        OnPropertyChanged(nameof(HasSelectedFiles));
        OnPropertyChanged(nameof(SelectedFilesCountLabel));

        if (!_suppressSelectAllSync)
        {
            _suppressSelectAllSync = true;
            try
            {
                AllFilesSelected = FilteredServerFiles.Count > 0 && FilteredServerFiles.All(f => f.IsSelected);
            }
            finally
            {
                _suppressSelectAllSync = false;
            }
        }
    }

    [RelayCommand]
    private async Task OpenFileEntryAsync(LocalServerFileRowViewModel row)
    {
        if (SelectedServer is null) return;
        if (row.IsDirectory)
        {
            CurrentFilesRelativePath = row.RelativePath;
            FileSearchQuery = string.Empty;
            await RefreshFilesDirectoryAsync();
        }
        else if (row.IsEditableText)
        {
            await OpenFileEditorAsync(row);
        }
    }

    [RelayCommand]
    private async Task NavigateToBreadcrumbAsync(ServerBreadcrumbSegment segment)
    {
        if (SelectedServer is null) return;
        CurrentFilesRelativePath = segment.RelativePath;
        FileSearchQuery = string.Empty;
        await RefreshFilesDirectoryAsync();
    }

    [RelayCommand]
    private async Task NavigateFilesUpAsync()
    {
        if (SelectedServer is null || string.IsNullOrWhiteSpace(CurrentFilesRelativePath)) return;
        var idx = CurrentFilesRelativePath.LastIndexOf('/');
        CurrentFilesRelativePath = idx > 0 ? CurrentFilesRelativePath[..idx] : string.Empty;
        FileSearchQuery = string.Empty;
        await RefreshFilesDirectoryAsync();
    }

    [RelayCommand]
    private void ClearFileSelection()
    {
        _suppressSelectAllSync = true;
        try
        {
            foreach (var row in ServerFiles)
                row.IsSelected = false;
            AllFilesSelected = false;
        }
        finally
        {
            _suppressSelectAllSync = false;
        }
        NotifyFileSelectionChanged();
    }

    [RelayCommand]
    private async Task OpenFileEditorAsync(LocalServerFileRowViewModel row)
    {
        if (SelectedServer is null || row.IsDirectory) return;
        FileEditorError = null;
        try
        {
            var text = await _hostService.ReadTextFileAsync(SelectedServer.Config, row.RelativePath);
            var (syntaxKind, badge) = DetectSyntaxKind(row.Name);
            EditingFileRelativePath = row.RelativePath;
            EditingFileSyntaxKind = syntaxKind;
            EditingFileFormatBadge = badge;
            EditorFilterQuery = string.Empty;
            EditorLogWarnErrOnly = false;
            NewPropertyKey = string.Empty;
            NewPropertyValue = string.Empty;
            EditorWordWrap = syntaxKind is FileSyntaxKind.Plain or FileSyntaxKind.Log;

            _suppressEditorRebuild = true;
            try
            {
                EditingFileContent = text;
            }
            finally
            {
                _suppressEditorRebuild = false;
            }

            // Default view per format:
            // - .properties/.ini/.cfg/.env -> interactive Table by default (live syntax code available via toggle)
            // - all other files (.yml/.json/.toml/.log/.txt/.sh) -> live syntax-highlighted editable code directly
            IsEditorModeTable = syntaxKind == FileSyntaxKind.Properties;
            IsFileEditorOpen = true;
            OnPropertyChanged(nameof(EditorLineNumbersText));
            OnPropertyChanged(nameof(IsEditorFilteredSyntaxView));
            OnPropertyChanged(nameof(IsEditorLiveCodeView));
            if (IsEditorModeTable) RebuildPropertyRowsFromContent();
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    [RelayCommand]
    private void ToggleEditorTableMode()
    {
        if (!CanShowPropertyTableMode) return;
        IsEditorModeTable = !IsEditorModeTable;
    }

    [RelayCommand]
    private void ToggleEditorWordWrap() => EditorWordWrap = !EditorWordWrap;

    [RelayCommand]
    private void FormatJsonEditorContent()
    {
        FileEditorError = null;
        try
        {
            using var doc = JsonDocument.Parse(EditingFileContent);
            var pretty = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            EditingFileContent = pretty;
            if (IsEditorFilteredSyntaxView) RebuildParsedEditorLines();
        }
        catch (Exception ex)
        {
            FileEditorError = L($"Ошибка синтаксиса JSON: {ex.Message}", $"JSON syntax error: {ex.Message}");
        }
    }

    [RelayCommand]
    private void AddCustomPropertyRow()
    {
        var key = NewPropertyKey.Trim();
        if (string.IsNullOrWhiteSpace(key) || key.Contains('=') || key.Contains('\n') || key.Contains('\r'))
        {
            FileEditorError = L("Введите корректное имя параметра (без '=').", "Enter a valid property key (without '=').");
            return;
        }

        FileEditorError = null;
        var val = NewPropertyValue.Trim();
        var nl = EditingFileContent.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var prefix = string.IsNullOrEmpty(EditingFileContent) || EditingFileContent.EndsWith('\n') ? string.Empty : nl;
        _suppressEditorRebuild = true;
        try
        {
            EditingFileContent = $"{EditingFileContent}{prefix}{key}={val}{nl}";
        }
        finally
        {
            _suppressEditorRebuild = false;
        }

        NewPropertyKey = string.Empty;
        NewPropertyValue = string.Empty;
        RebuildPropertyRowsFromContent();
    }

    private static (FileSyntaxKind Kind, string Badge) DetectSyntaxKind(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".properties" => (FileSyntaxKind.Properties, "PROPERTIES"),
            ".ini" or ".cfg" or ".conf" or ".env" => (FileSyntaxKind.Properties, ext.TrimStart('.').ToUpperInvariant()),
            ".yml" or ".yaml" => (FileSyntaxKind.Yaml, "YAML"),
            ".json" or ".json5" or ".mcmeta" => (FileSyntaxKind.Json, ext == ".mcmeta" ? "MCMETA" : "JSON"),
            ".toml" => (FileSyntaxKind.Toml, "TOML"),
            ".log" => (FileSyntaxKind.Log, "LOG"),
            ".sh" or ".bat" or ".cmd" => (FileSyntaxKind.Script, ext.TrimStart('.').ToUpperInvariant()),
            ".md" => (FileSyntaxKind.Plain, "MARKDOWN"),
            _ => (FileSyntaxKind.Plain, string.IsNullOrWhiteSpace(ext) ? "TEXT" : ext.TrimStart('.').ToUpperInvariant())
        };
    }

    private void RebuildParsedEditorLines()
    {
        ParsedEditorLines.Clear();
        if (string.IsNullOrEmpty(EditingFileContent))
            return;

        var filter = EditorFilterQuery.Trim();
        var lines = EditingFileContent.Replace("\r\n", "\n").Split('\n');
        var maxLines = Math.Min(lines.Length, 4000);
        for (var i = 0; i < maxLines; i++)
        {
            var text = lines[i];
            if (IsLogEditorFile && EditorLogWarnErrOnly)
            {
                var isImportant = text.Contains("/WARN]", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("/ERROR]", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("/FATAL]", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("Exception", StringComparison.Ordinal) ||
                                  text.Contains("Caused by:", StringComparison.Ordinal);
                if (!isImportant)
                    continue;
            }

            if (!string.IsNullOrEmpty(filter) && !text.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            ParsedEditorLines.Add(new CodeEditorLineViewModel(i + 1, text, EditingFileSyntaxKind));
        }
    }

    private void RebuildPropertyRowsFromContent()
    {
        _allPropertyRows = [];
        if (!string.IsNullOrEmpty(EditingFileContent))
        {
            var lines = EditingFileContent.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var raw = lines[i];
                var trimmed = raw.TrimStart();
                if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#') || trimmed.StartsWith('!'))
                    continue;

                var eq = raw.IndexOf('=');
                if (eq <= 0)
                    continue;

                var key = raw[..eq].Trim();
                var val = raw[(eq + 1)..];
                _allPropertyRows.Add(new PropertyEditorRowViewModel(key, val, i, OnPropertyTableRowChanged));
            }
        }

        ApplyPropertyRowsFilter();
    }

    private void ApplyPropertyRowsFilter()
    {
        FilteredPropertyRows.Clear();
        var q = EditorFilterQuery.Trim();
        foreach (var row in _allPropertyRows)
        {
            if (string.IsNullOrEmpty(q) ||
                row.Key.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                row.Value.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredPropertyRows.Add(row);
            }
        }
    }

    private void OnPropertyTableRowChanged(PropertyEditorRowViewModel changedRow)
    {
        var usesCrLf = EditingFileContent.Contains("\r\n", StringComparison.Ordinal);
        var lines = EditingFileContent.Replace("\r\n", "\n").Split('\n');
        if (changedRow.LineIndex >= 0 && changedRow.LineIndex < lines.Length)
        {
            var singleLineVal = (changedRow.Value ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
            lines[changedRow.LineIndex] = $"{changedRow.Key}={singleLineVal}";
            _suppressEditorRebuild = true;
            try
            {
                EditingFileContent = string.Join(usesCrLf ? "\r\n" : "\n", lines);
            }
            finally
            {
                _suppressEditorRebuild = false;
            }
        }
    }

    [RelayCommand]
    private void CloseFileEditor()
    {
        if (IsSavingFile) return;
        IsFileEditorOpen = false;
        FileEditorError = null;
    }

    [RelayCommand]
    private async Task SaveFileEditorAsync()
    {
        if (SelectedServer is null || IsSavingFile || string.IsNullOrWhiteSpace(EditingFileRelativePath)) return;
        IsSavingFile = true;
        FileEditorError = null;
        try
        {
            await _hostService.WriteTextFileAsync(SelectedServer.Config, EditingFileRelativePath, EditingFileContent);
            await RefreshSelectedServerDataAsync();
            PanelNoticeIsError = false;
            PanelNotice = L($"Файл «{EditingFileRelativePath}» сохранён.", $"File \"{EditingFileRelativePath}\" saved.");
        }
        catch (Exception ex)
        {
            FileEditorError = ex.Message;
        }
        finally
        {
            IsSavingFile = false;
        }
    }

    [RelayCommand]
    private void OpenCreateFolderModal()
    {
        if (SelectedServer is null) return;
        _fileInputMode = FileInputModalMode.CreateFolder;
        _fileInputTargetRelativePath = null;
        FileInputModalTitle = L("Создать папку", "New Folder");
        FileInputModalLabel = L("Имя новой папки", "Folder name");
        FileInputModalPlaceholder = "datapacks";
        FileInputModalConfirmLabel = L("Создать", "Create");
        FileInputModalText = string.Empty;
        FileInputModalError = null;
        IsFileInputModalOpen = true;
    }

    [RelayCommand]
    private void OpenCreateFileModal()
    {
        if (SelectedServer is null) return;
        _fileInputMode = FileInputModalMode.CreateFile;
        _fileInputTargetRelativePath = null;
        FileInputModalTitle = L("Создать файл", "New File");
        FileInputModalLabel = L("Имя нового файла", "File name");
        FileInputModalPlaceholder = "notes.txt";
        FileInputModalConfirmLabel = L("Создать", "Create");
        FileInputModalText = string.Empty;
        FileInputModalError = null;
        IsFileInputModalOpen = true;
    }

    [RelayCommand]
    private void OpenRenameFileModal(LocalServerFileRowViewModel row)
    {
        if (SelectedServer is null) return;
        _fileInputMode = FileInputModalMode.Rename;
        _fileInputTargetRelativePath = row.RelativePath;
        FileInputModalTitle = L("Переименовать", "Rename");
        FileInputModalLabel = L("Новое имя", "New name");
        FileInputModalPlaceholder = row.Name;
        FileInputModalConfirmLabel = L("Сохранить", "Save");
        FileInputModalText = row.Name;
        FileInputModalError = null;
        IsFileInputModalOpen = true;
    }

    [RelayCommand]
    private void OpenMoveFileModal(LocalServerFileRowViewModel row)
    {
        if (SelectedServer is null) return;
        _fileInputMode = FileInputModalMode.Move;
        _fileInputTargetRelativePath = row.RelativePath;
        FileInputModalTitle = L($"Переместить «{row.Name}»", $"Move \"{row.Name}\"");
        FileInputModalLabel = L("Папка назначения (относительно корня сервера, пусто = корень /)", "Target folder (relative to server root, empty = root /)");
        FileInputModalPlaceholder = "world/datapacks";
        FileInputModalConfirmLabel = L("Переместить", "Move");
        FileInputModalText = CurrentFilesRelativePath;
        FileInputModalError = null;
        IsFileInputModalOpen = true;
    }

    [RelayCommand]
    private void CloseFileInputModal()
    {
        IsFileInputModalOpen = false;
        FileInputModalError = null;
    }

    [RelayCommand]
    private async Task ConfirmFileInputModalAsync()
    {
        if (SelectedServer is null) return;
        FileInputModalError = null;
        try
        {
            switch (_fileInputMode)
            {
                case FileInputModalMode.CreateFolder:
                    await _hostService.CreateDirectoryAsync(SelectedServer.Config, CurrentFilesRelativePath, FileInputModalText);
                    PanelNotice = L($"Папка «{FileInputModalText.Trim()}» создана.", $"Folder \"{FileInputModalText.Trim()}\" created.");
                    break;
                case FileInputModalMode.CreateFile:
                    await _hostService.CreateEmptyFileAsync(SelectedServer.Config, CurrentFilesRelativePath, FileInputModalText);
                    PanelNotice = L($"Файл «{FileInputModalText.Trim()}» создан.", $"File \"{FileInputModalText.Trim()}\" created.");
                    break;
                case FileInputModalMode.Rename:
                    if (!string.IsNullOrWhiteSpace(_fileInputTargetRelativePath))
                        await _hostService.RenameEntryAsync(SelectedServer.Config, _fileInputTargetRelativePath, FileInputModalText);
                    PanelNotice = L($"Переименовано в «{FileInputModalText.Trim()}».", $"Renamed to \"{FileInputModalText.Trim()}\".");
                    break;
                case FileInputModalMode.Move:
                    if (!string.IsNullOrWhiteSpace(_fileInputTargetRelativePath))
                        await _hostService.MoveEntryAsync(SelectedServer.Config, _fileInputTargetRelativePath, FileInputModalText);
                    PanelNotice = L("Элемент перемещён.", "Item moved.");
                    break;
            }

            PanelNoticeIsError = false;
            IsFileInputModalOpen = false;
            await RefreshFilesDirectoryAsync();
        }
        catch (Exception ex)
        {
            FileInputModalError = ex.Message;
        }
    }

    [RelayCommand]
    private async Task UploadFilesToCurrentDirAsync()
    {
        if (SelectedServer is null) return;
        var picked = await _dialogService.PickAnyFilesAsync(L("Выберите файлы для загрузки на сервер", "Select files to upload to server"));
        if (picked.Count == 0) return;

        try
        {
            var count = await _hostService.UploadFilesAsync(SelectedServer.Config, CurrentFilesRelativePath, picked);
            await RefreshFilesDirectoryAsync();
            PanelNoticeIsError = false;
            PanelNotice = L($"Загружено файлов: {count}.", $"Uploaded files: {count}.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DuplicateFileEntryAsync(LocalServerFileRowViewModel row)
    {
        if (SelectedServer is null) return;
        try
        {
            await _hostService.DuplicateEntryAsync(SelectedServer.Config, row.RelativePath);
            await RefreshFilesDirectoryAsync();
            PanelNoticeIsError = false;
            PanelNotice = L($"Создана копия «{row.Name}».", $"Duplicated \"{row.Name}\".");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ArchiveSingleEntryAsync(LocalServerFileRowViewModel row)
    {
        if (SelectedServer is null || IsBusy) return;
        await ArchivePathsInternalAsync([row.RelativePath]);
    }

    [RelayCommand]
    private async Task ArchiveSelectedFilesAsync()
    {
        if (SelectedServer is null || IsBusy) return;
        var paths = ServerFiles.Where(f => f.IsSelected).Select(f => f.RelativePath).ToList();
        if (paths.Count == 0) return;
        await ArchivePathsInternalAsync(paths);
    }

    private async Task ArchivePathsInternalAsync(IReadOnlyList<string> relativePaths)
    {
        if (SelectedServer is null) return;
        IsBusy = true;
        PanelNoticeIsError = false;
        PanelNotice = L("Создание ZIP-архива...", "Creating ZIP archive...");
        try
        {
            var zipName = await _hostService.ArchiveEntriesToZipAsync(SelectedServer.Config, CurrentFilesRelativePath, relativePaths);
            await RefreshFilesDirectoryAsync();
            PanelNotice = L($"Архив создан: {zipName}", $"Archive created: {zipName}");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExtractZipEntryAsync(LocalServerFileRowViewModel row)
    {
        if (SelectedServer is null || IsBusy || !row.IsZipArchive) return;
        IsBusy = true;
        PanelNoticeIsError = false;
        PanelNotice = L($"Распаковка «{row.Name}»...", $"Extracting \"{row.Name}\"...");
        try
        {
            await _hostService.ExtractZipAsync(SelectedServer.Config, row.RelativePath, CurrentFilesRelativePath);
            await RefreshFilesDirectoryAsync();
            PanelNotice = L($"Архив «{row.Name}» распакован.", $"Extracted \"{row.Name}\".");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void RevealFileInExplorer(LocalServerFileRowViewModel row) =>
        _dialogService.RevealFileInExplorer(row.FullPath);

    [RelayCommand]
    private void RequestDeleteSingleFile(LocalServerFileRowViewModel row)
    {
        if (SelectedServer is null) return;
        OpenDeleteFilesConfirm([row]);
    }

    [RelayCommand]
    private void RequestDeleteSelectedFiles()
    {
        if (SelectedServer is null) return;
        var selected = ServerFiles.Where(f => f.IsSelected).ToList();
        if (selected.Count == 0) return;
        OpenDeleteFilesConfirm(selected);
    }

    private void OpenDeleteFilesConfirm(IReadOnlyList<LocalServerFileRowViewModel> rows)
    {
        _pendingDeleteRelativePaths = rows.Select(r => r.RelativePath).ToList();
        PendingDeleteFileNames.Clear();
        foreach (var r in rows.Take(6))
            PendingDeleteFileNames.Add(r.IsDirectory ? $"{r.Name}/" : r.Name);
        if (rows.Count > 6)
            PendingDeleteFileNames.Add(L($"… и ещё {rows.Count - 6}", $"… and {rows.Count - 6} more"));

        DeleteFilesSummary = rows.Count == 1
            ? L($"Вы действительно хотите удалить «{rows[0].Name}»?", $"Are you sure you want to delete \"{rows[0].Name}\"?")
            : L($"Вы действительно хотите удалить выбранные элементы ({rows.Count})?", $"Are you sure you want to delete {rows.Count} selected items?");
        IsDeleteFilesConfirmOpen = true;
    }

    [RelayCommand]
    private void CancelDeleteFiles()
    {
        IsDeleteFilesConfirmOpen = false;
        _pendingDeleteRelativePaths.Clear();
    }

    [RelayCommand]
    private async Task ConfirmDeleteFilesAsync()
    {
        if (SelectedServer is null || _pendingDeleteRelativePaths.Count == 0) return;
        var toDelete = _pendingDeleteRelativePaths.ToList();
        IsDeleteFilesConfirmOpen = false;
        _pendingDeleteRelativePaths.Clear();
        try
        {
            await _hostService.DeleteEntriesAsync(SelectedServer.Config, toDelete);
            await RefreshFilesDirectoryAsync();
            PanelNoticeIsError = false;
            PanelNotice = L($"Удалено элементов: {toDelete.Count}.", $"Deleted items: {toDelete.Count}.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    [RelayCommand]
    private void OpenSelectedServerFolder()
    {
        if (SelectedServer is null) return;
        var dir = _hostService.GetServerDirectory(SelectedServer.Config);
        Directory.CreateDirectory(dir);
        _dialogService.OpenFolderInExplorer(dir);
    }

    [RelayCommand]
    private async Task CopySelectedServerAddressAsync()
    {
        if (SelectedServer is null) return;
        var addr = SelectedServer.AddressDisplay;
        await _dialogService.CopyTextToClipboardAsync(addr);
        PanelNoticeIsError = false;
        PanelNotice = L($"Адрес скопирован: {addr}", $"Address copied: {addr}");
    }

    [RelayCommand]
    private async Task AddSelectedServerToSavedAsync()
    {
        if (SelectedServer is null || _serverRepository is null) return;
        var srv = SelectedServer;
        try
        {
            var existing = await _serverRepository.GetAllAsync();
            var already = existing.Any(s =>
                (string.Equals(s.Address, "localhost", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(s.Address, "127.0.0.1", StringComparison.OrdinalIgnoreCase)) &&
                s.Port == srv.Port);

            if (already)
            {
                PanelNoticeIsError = false;
                PanelNotice = L(
                    $"Сервер {srv.AddressDisplay} уже есть во вкладке «Серверы».",
                    $"Server {srv.AddressDisplay} is already in your Servers list.");
                return;
            }

            var nextOrder = existing.Count > 0 ? existing.Max(s => s.SortOrder) + 1 : 0;
            await _serverRepository.UpsertAsync(new ServerEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = string.IsNullOrWhiteSpace(srv.Name) ? $"Local Server ({srv.Port})" : srv.Name.Trim(),
                Address = "localhost",
                Port = srv.Port,
                SortOrder = nextOrder
            });

            if (_onSavedServersChanged is not null)
                await _onSavedServersChanged();

            PanelNoticeIsError = false;
            PanelNotice = L(
                $"Сервер «{srv.Name}» ({srv.AddressDisplay}) добавлен во вкладку «Серверы».",
                $"Server \"{srv.Name}\" ({srv.AddressDisplay}) added to the Servers tab.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    private void EnsureValidServerContentTypeForSelectedCore()
    {
        var srv = SelectedServer;
        if (srv is null) return;

        var caps = srv.Capabilities;
        var nextOptions = new List<ServerContentTypeOption>();
        if (caps.SupportsPlugins) nextOptions.Add(new ServerContentTypeOption(0, L("Плагины", "Plugins")));
        if (caps.SupportsMods) nextOptions.Add(new ServerContentTypeOption(1, L("Моды", "Mods")));
        if (caps.SupportsDatapacks) nextOptions.Add(new ServerContentTypeOption(2, L("Датапаки", "Datapacks")));

        var currentValid = nextOptions.Any(o => o.TypeIndex == ServerContentTypeIndex);
        var desiredIndex = currentValid
            ? ServerContentTypeIndex
            : (nextOptions.FirstOrDefault()?.TypeIndex ?? 2);

        _suppressContentTypeSync = true;
        try
        {
            AvailableServerContentTypes.Clear();
            foreach (var opt in nextOptions)
                AvailableServerContentTypes.Add(opt);

            SelectedServerContentType = AvailableServerContentTypes.FirstOrDefault(o => o.TypeIndex == desiredIndex)
                ?? AvailableServerContentTypes.FirstOrDefault();
        }
        finally
        {
            _suppressContentTypeSync = false;
        }

        if (ServerContentTypeIndex != desiredIndex)
            ServerContentTypeIndex = desiredIndex;
    }

    private ModContentType GetActiveServerContentType() => ServerContentTypeIndex switch
    {
        0 => ModContentType.Plugin,
        1 => ModContentType.Mod,
        _ => ModContentType.DataPack
    };

    private string GetActiveServerContentDirectory(LocalHostedServerViewModel srv)
    {
        var root = _hostService.GetServerDirectory(srv.Config);
        return ServerContentTypeIndex switch
        {
            0 => Path.Combine(root, "plugins"),
            1 => Path.Combine(root, "mods"),
            _ => Path.Combine(root, string.IsNullOrWhiteSpace(srv.LevelName) ? "world" : srv.LevelName.Trim(), "datapacks")
        };
    }

    private async Task RefreshServerInstalledContentAsync()
    {
        var srv = SelectedServer;
        if (srv is null) return;

        var requestedTypeIndex = ServerContentTypeIndex;
        var dir = GetActiveServerContentDirectory(srv);
        var isDatapacks = requestedTypeIndex == 2;

        var rows = await Task.Run(() =>
        {
            if (!Directory.Exists(dir))
                return new List<LocalServerFileEntry>();

            var list = new List<LocalServerFileEntry>();
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(f);
                var matches = isDatapacks
                    ? name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".zip.disabled", StringComparison.OrdinalIgnoreCase)
                    : name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase);
                if (!matches) continue;

                var fi = new FileInfo(f);
                var enabled = !fi.Name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                list.Add(new LocalServerFileEntry(fi.Name, fi.FullName, IsDirectory: false, fi.Length, fi.LastWriteTimeUtc, enabled));
            }
            return list.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        });

        if (!ReferenceEquals(SelectedServer, srv) || ServerContentTypeIndex != requestedTypeIndex)
            return;

        PluginsOrMods.Clear();
        foreach (var p in rows)
            PluginsOrMods.Add(new LocalServerFileRowViewModel(p));
    }

    [RelayCommand]
    private void SelectServerContentSubTab(string idxStr)
    {
        if (int.TryParse(idxStr, out var idx))
            ServerContentSubTabIndex = Math.Clamp(idx, 0, 1);
    }

    [RelayCommand]
    private void SelectServerContentType(string idxStr)
    {
        if (!int.TryParse(idxStr, out var idx) || SelectedServer is null) return;
        var caps = SelectedServer.Capabilities;
        if (idx == 0 && !caps.SupportsPlugins) return;
        if (idx == 1 && !caps.SupportsMods) return;
        if (idx == 2 && !caps.SupportsDatapacks) return;
        ServerContentTypeIndex = idx;
    }

    [RelayCommand]
    private void SelectServerCatalogPlatform(string idxStr)
    {
        if (int.TryParse(idxStr, out var idx))
            ServerCatalogPlatformIndex = Math.Clamp(idx, 0, 2);
    }

    [RelayCommand]
    private Task RunServerCatalogSearchAsync() => SearchServerCatalogAsync(resetPage: true);

    [RelayCommand]
    private Task ServerCatalogPrevPageAsync()
    {
        if (!CanServerCatalogPrevPage) return Task.CompletedTask;
        ServerCatalogPageIndex--;
        return SearchServerCatalogAsync(resetPage: false);
    }

    [RelayCommand]
    private Task ServerCatalogNextPageAsync()
    {
        if (!CanServerCatalogNextPage) return Task.CompletedTask;
        ServerCatalogPageIndex++;
        return SearchServerCatalogAsync(resetPage: false);
    }

    private async Task SearchServerCatalogAsync(bool resetPage)
    {
        var srv = SelectedServer;
        if (srv is null) return;

        EnsureValidServerContentTypeForSelectedCore();

        _serverCatalogTrimmed = false;
        _serverCatalogCts?.Cancel();
        _serverCatalogCts?.Dispose();
        var cts = new CancellationTokenSource();
        _serverCatalogCts = cts;

        if (resetPage)
            ServerCatalogPageIndex = 0;

        IsSearchingServerCatalog = true;
        ServerCatalogWarning = null;
        try
        {
            var contentType = GetActiveServerContentType();
            ModPlatform? platform = ServerCatalogPlatformIndex switch
            {
                1 => ModPlatform.Modrinth,
                2 => ModPlatform.CurseForge,
                _ => null
            };

            var loaderFilter = contentType == ModContentType.Mod ? srv.CoreModLoader : null;
            var pluginLoaders = contentType == ModContentType.Plugin ? srv.Capabilities.PluginLoaders : null;
            var query = new ModSearchQuery(
                Query: ServerCatalogSearchQuery.Trim(),
                ContentType: contentType,
                MinecraftVersion: string.IsNullOrWhiteSpace(srv.MinecraftVersion) ? null : srv.MinecraftVersion,
                LoaderType: loaderFilter,
                SortBy: string.IsNullOrWhiteSpace(ServerCatalogSearchQuery) ? "downloads" : "relevance",
                Offset: ServerCatalogPageIndex * 20,
                Limit: 20,
                Environment: contentType == ModContentType.Mod ? ModEnvironmentFilter.Server : ModEnvironmentFilter.Any,
                PluginLoaders: pluginLoaders);

            var result = await _catalogService.SearchAsync(platform, query, cts.Token);
            if (cts.IsCancellationRequested) return;

            ServerCatalogTotalHits = result.TotalHits;
            ServerCatalogWarning = result.WarningMessage;

            var targetDir = GetActiveServerContentDirectory(srv);
            var existingFiles = Directory.Exists(targetDir)
                ? Directory.EnumerateFiles(targetDir).Select(Path.GetFileName).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList()
                : [];

            DisposeServerCatalogIcons();
            ServerCatalogHits.Clear();
            var rows = new List<ServerCatalogHitRowViewModel>(result.Hits.Count);
            foreach (var hit in result.Hits)
            {
                var alreadyInstalled = existingFiles.Any(f =>
                    !string.IsNullOrWhiteSpace(hit.Slug) &&
                    f.Contains(hit.Slug, StringComparison.OrdinalIgnoreCase));
                var row = new ServerCatalogHitRowViewModel(hit, this) { IsInstalled = alreadyInstalled };
                ServerCatalogHits.Add(row);
                rows.Add(row);
            }

            OnPropertyChanged(nameof(ShowServerCatalogEmpty));
            OnPropertyChanged(nameof(CanServerCatalogPrevPage));
            OnPropertyChanged(nameof(CanServerCatalogNextPage));
            OnPropertyChanged(nameof(ServerCatalogPageSummary));

            _ = LoadServerCatalogIconsAsync(rows, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer search
        }
        catch (Exception ex)
        {
            ServerCatalogWarning = ex.Message;
        }
        finally
        {
            if (_serverCatalogCts == cts)
            {
                IsSearchingServerCatalog = false;
                OnPropertyChanged(nameof(ShowServerCatalogEmpty));
                OnPropertyChanged(nameof(CanServerCatalogPrevPage));
                OnPropertyChanged(nameof(CanServerCatalogNextPage));
                OnPropertyChanged(nameof(ServerCatalogPageSummary));
            }
        }
    }

    private async Task LoadServerCatalogIconsAsync(List<ServerCatalogHitRowViewModel> rows, CancellationToken ct)
    {
        try
        {
            await Parallel.ForEachAsync(
                rows.Where(r => !string.IsNullOrWhiteSpace(r.Hit.IconUrl)),
                new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
                async (row, token) =>
                {
                    try
                    {
                        var path = await _catalogService.GetCachedContentIconPathAsync(
                            row.Hit.IconUrl!,
                            $"srv:{row.Hit.Platform}:{row.Hit.ProjectId}",
                            token);
                        if (token.IsCancellationRequested || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                            return;

                        await using var fs = File.OpenRead(path);
                        var bmp = Bitmap.DecodeToWidth(fs, 64);
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (token.IsCancellationRequested || !ServerCatalogHits.Contains(row))
                            {
                                bmp.Dispose();
                                return;
                            }
                            var prev = row.IconBitmap;
                            row.IconBitmap = bmp;
                            if (prev is not null && !ReferenceEquals(prev, bmp))
                            {
                                try { prev.Dispose(); } catch { /* ignore */ }
                            }
                        });
                    }
                    catch
                    {
                        // Non-fatal icon load failure
                    }
                });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer search or tab trim
        }
        catch (ObjectDisposedException)
        {
            // Superseded CTS already disposed
        }
    }

    private void DisposeServerCatalogIcons()
    {
        foreach (var row in ServerCatalogHits)
        {
            var bmp = row.IconBitmap;
            row.IconBitmap = null;
            if (bmp is not null)
            {
                try { bmp.Dispose(); } catch { /* ignore */ }
            }
        }
    }

    public void TrimTransientMemory()
    {
        _serverCatalogTrimmed = true;
        _serverCatalogCts?.Cancel();
        DisposeServerCatalogIcons();
        ServerCatalogHits.Clear();
    }

    [RelayCommand]
    private async Task InstallServerCatalogHitAsync(ServerCatalogHitRowViewModel row)
    {
        var srv = SelectedServer;
        if (srv is null || row.IsInstalling) return;

        row.IsInstalling = true;
        PanelNoticeIsError = false;
        try
        {
            var targetDir = GetActiveServerContentDirectory(srv);
            var loader = row.Hit.ContentType == ModContentType.Mod ? srv.CoreModLoader : null;
            var pluginLoaders = row.Hit.ContentType == ModContentType.Plugin ? srv.Capabilities.PluginLoaders : null;
            var progress = new Progress<string>(msg => Dispatcher.UIThread.Post(() => PanelNotice = msg));
            var result = await _catalogService.InstallServerContentAsync(
                row.Hit,
                targetDir,
                srv.MinecraftVersion,
                loader,
                progress,
                pluginLoaders: pluginLoaders);

            if (!result.Succeeded)
            {
                PanelNoticeIsError = true;
                PanelNotice = result.Message ?? L("Не удалось установить файл.", "Failed to install content.");
                if (!string.IsNullOrWhiteSpace(result.ManualDownloadUrl))
                    _dialogService.OpenUrlInBrowser(result.ManualDownloadUrl);
                return;
            }

            row.IsInstalled = true;
            await RefreshServerInstalledContentAsync();
            PanelNoticeIsError = false;
            var depsSuffix = result.InstalledDependencyNames.Count > 0
                ? L($" (+ зависимостей: {result.InstalledDependencyNames.Count})", $" (+ {result.InstalledDependencyNames.Count} deps)")
                : string.Empty;
            PanelNotice = L(
                $"Установлено на сервер «{srv.Name}»: {result.InstalledFileName}{depsSuffix}.",
                $"Installed to \"{srv.Name}\": {result.InstalledFileName}{depsSuffix}.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
        finally
        {
            row.IsInstalling = false;
        }
    }

    [RelayCommand]
    private void OpenServerCatalogHitOnSite(ServerCatalogHitRowViewModel row)
    {
        if (!string.IsNullOrWhiteSpace(row.Hit.ProjectUrl))
            _dialogService.OpenUrlInBrowser(row.Hit.ProjectUrl);
    }

    [RelayCommand]
    private void OpenServerExtensionsFolder()
    {
        if (SelectedServer is null) return;
        var dir = GetActiveServerContentDirectory(SelectedServer);
        Directory.CreateDirectory(dir);
        _dialogService.OpenFolderInExplorer(dir);
    }

    [RelayCommand]
    private async Task ImportServerPluginsAsync()
    {
        if (SelectedServer is null) return;
        var isDatapacks = ServerContentTypeIndex == 2;
        var files = isDatapacks
            ? await _dialogService.PickZipFilesAsync(L("Выберите .zip архивы датапаков", "Select datapack .zip archives"))
            : await _dialogService.PickModJarFilesAsync(L("Выберите .jar файлы плагинов или модов", "Select plugin or mod .jar files"));
        if (files.Count == 0) return;

        try
        {
            var destDir = GetActiveServerContentDirectory(SelectedServer);
            Directory.CreateDirectory(destDir);
            var added = 0;
            await Task.Run(() =>
            {
                foreach (var src in files)
                {
                    if (string.IsNullOrWhiteSpace(src) || !File.Exists(src)) continue;
                    var name = Path.GetFileName(src);
                    File.Copy(src, Path.Combine(destDir, name), overwrite: true);
                    added++;
                }
            });
            await RefreshServerInstalledContentAsync();
            PanelNoticeIsError = false;
            PanelNotice = L($"Добавлено файлов: {added}.", $"Imported files: {added}.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    [RelayCommand]
    private async Task TogglePluginEnabledAsync(LocalServerFileRowViewModel row)
    {
        if (!File.Exists(row.FullPath)) return;
        try
        {
            var isDisabled = row.FullPath.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            var target = isDisabled ? row.FullPath[..^9] : row.FullPath + ".disabled";
            File.Move(row.FullPath, target, overwrite: true);
            await RefreshSelectedServerDataAsync();
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DeletePluginFileAsync(LocalServerFileRowViewModel row)
    {
        if (!File.Exists(row.FullPath)) return;
        try
        {
            File.Delete(row.FullPath);
            await RefreshSelectedServerDataAsync();
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    [RelayCommand]
    private async Task CreateServerBackupAsync()
    {
        if (SelectedServer is null || IsBusy) return;
        IsBusy = true;
        PanelNoticeIsError = false;
        PanelNotice = L("Создание ZIP-бэкапа мира...", "Creating world ZIP backup...");
        try
        {
            var created = await _hostService.CreateWorldBackupAsync(SelectedServer.Config);
            await RefreshSelectedServerDataAsync();
            PanelNotice = L($"Бэкап создан: {created.FileName}", $"Backup created: {created.FileName}");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RestoreServerBackupAsync(LocalServerBackupRowViewModel row)
    {
        if (SelectedServer is null || IsBusy) return;
        IsBusy = true;
        PanelNoticeIsError = false;
        PanelNotice = L($"Восстановление из {row.FileName}...", $"Restoring from {row.FileName}...");
        try
        {
            await _hostService.RestoreWorldBackupAsync(SelectedServer.Config, row.FullPath);
            PanelNotice = L($"Мир восстановлен из {row.FileName}.", $"World restored from {row.FileName}.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteServerBackupAsync(LocalServerBackupRowViewModel row)
    {
        if (!File.Exists(row.FullPath)) return;
        try
        {
            File.Delete(row.FullPath);
            await RefreshSelectedServerDataAsync();
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ApplyCoreVersionChangeAsync()
    {
        if (SelectedServer is null || IsBusy) return;
        var target = SelectedServer;
        if (target.IsOnline)
        {
            PanelNoticeIsError = true;
            PanelNotice = L("Остановите сервер перед сменой ядра или версии.", "Stop the server before switching core or version.");
            return;
        }

        var newCore = LocalHostedServerViewModel.DisplayToCore(EditTargetCore);
        var newVer = EditTargetMinecraftVersion?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(newVer))
            return;

        IsBusy = true;
        try
        {
            var plan = await _hostService.AnalyzeCoreSwitchAsync(target.Config, newCore, newVer);
            if (plan.Conflicts.Count > 0)
            {
                CoreSwitchConflicts.Clear();
                foreach (var c in plan.Conflicts)
                    CoreSwitchConflicts.Add(new ServerCoreConflictItemViewModel(c));

                IsCoreSwitchFixOnlyMode = false;
                CoreSwitchModalHeader = L("Подготовка к смене ядра", "Prepare core migration");
                CoreSwitchTransitionSummary = $"{LocalHostedServerViewModel.CoreToDisplay(plan.SourceCore)} {plan.SourceMinecraftVersion}  →  {LocalHostedServerViewModel.CoreToDisplay(plan.TargetCore)} {plan.TargetMinecraftVersion}";
                IsCoreSwitchModalOpen = true;
                return;
            }
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
            return;
        }
        finally
        {
            IsBusy = false;
        }

        await ExecuteCoreSwitchInternalAsync(target, newCore, newVer, options: null);
    }

    [RelayCommand]
    private async Task OpenServerConflictDiagnosticsAsync()
    {
        if (SelectedServer is null || IsBusy) return;
        var target = SelectedServer;
        if (target.IsOnline)
        {
            PanelNoticeIsError = true;
            PanelNotice = L("Сначала остановите сервер, чтобы исправить конфликты файлов.", "Stop the server first to fix file conflicts.");
            return;
        }

        IsBusy = true;
        try
        {
            var plan = await _hostService.AnalyzeCoreSwitchAsync(target.Config, target.Config.Core, target.Config.MinecraftVersion);
            if (plan.Conflicts.Count == 0)
            {
                HasDetectedStartupConflict = false;
                PanelNoticeIsError = false;
                PanelNotice = L("Конфликтов файлов, мира или Java не обнаружено.", "No world, file, or Java conflicts detected.");
                return;
            }

            CoreSwitchConflicts.Clear();
            foreach (var c in plan.Conflicts)
                CoreSwitchConflicts.Add(new ServerCoreConflictItemViewModel(c));

            IsCoreSwitchFixOnlyMode = true;
            CoreSwitchModalHeader = L("Исправление конфликтов сервера", "Fix server conflicts");
            CoreSwitchTransitionSummary = $"{LocalHostedServerViewModel.CoreToDisplay(target.Config.Core)} · Minecraft {target.Config.MinecraftVersion}";
            IsCoreSwitchModalOpen = true;
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CancelCoreSwitchModal()
    {
        if (IsBusy) return;
        IsCoreSwitchModalOpen = false;
    }

    [RelayCommand]
    private async Task ConfirmCoreSwitchModalAsync()
    {
        if (SelectedServer is null || IsBusy) return;
        var target = SelectedServer;
        var opts = new ServerCoreSwitchOptions(
            BackupAndResetWorld: CoreSwitchConflicts.Any(c => c.ActionKind == ServerCoreFixActionKind.BackupAndResetWorld && c.IsSelected),
            CleanOldCoreRuntime: CoreSwitchConflicts.Any(c => c.ActionKind == ServerCoreFixActionKind.CleanOldCoreRuntime && c.IsSelected),
            DisableIncompatibleMods: CoreSwitchConflicts.Any(c => c.ActionKind == ServerCoreFixActionKind.DisableIncompatibleMods && c.IsSelected),
            DisableIncompatiblePlugins: CoreSwitchConflicts.Any(c => c.ActionKind == ServerCoreFixActionKind.DisableIncompatiblePlugins && c.IsSelected),
            DisableDatapacks: CoreSwitchConflicts.Any(c => c.ActionKind == ServerCoreFixActionKind.DisableDatapacks && c.IsSelected),
            ResetJavaToAuto: CoreSwitchConflicts.Any(c => c.ActionKind == ServerCoreFixActionKind.ResetJavaToAuto && c.IsSelected),
            CleanOldCoreConfigs: CoreSwitchConflicts.Any(c => c.ActionKind == ServerCoreFixActionKind.CleanOldCoreConfigs && c.IsSelected));

        IsCoreSwitchModalOpen = false;

        if (IsCoreSwitchFixOnlyMode)
        {
            IsBusy = true;
            PanelNoticeIsError = false;
            PanelNotice = L("Исправление конфликтов сервера...", "Applying conflict fixes...");
            try
            {
                var progress = new Progress<string>(msg => PanelNotice = msg);
                await _hostService.ApplyConflictFixesAsync(target.Config, opts, progress);
                target.JavaProfile = LocalHostedServerViewModel.ProfileKeyToDisplay(target.Config.JavaProfile);
                HasDetectedStartupConflict = false;
                await RefreshSelectedServerDataAsync();
                PanelNotice = L("Выбранные исправления применены — сервер готов к запуску.", "Selected fixes applied — server is ready to start.");
            }
            catch (Exception ex)
            {
                PanelNoticeIsError = true;
                PanelNotice = ex.Message;
            }
            finally
            {
                IsBusy = false;
            }
            return;
        }

        var newCore = LocalHostedServerViewModel.DisplayToCore(EditTargetCore);
        var newVer = EditTargetMinecraftVersion?.Trim() ?? target.Config.MinecraftVersion;
        await ExecuteCoreSwitchInternalAsync(target, newCore, newVer, opts);
    }

    private async Task ExecuteCoreSwitchInternalAsync(
        LocalHostedServerViewModel target,
        LocalServerCoreType newCore,
        string newMcVersion,
        ServerCoreSwitchOptions? options)
    {
        IsBusy = true;
        PanelNoticeIsError = false;
        PanelNotice = L("Загрузка нового ядра сервера...", "Downloading new server core...");
        try
        {
            var progress = new Progress<string>(msg => PanelNotice = msg);
            await _hostService.UpdateCoreVersionAsync(target.Config, newCore, newMcVersion, progress, options);
            target.Core = LocalHostedServerViewModel.CoreToDisplay(target.Config.Core);
            target.MinecraftVersion = target.Config.MinecraftVersion;
            target.JavaProfile = LocalHostedServerViewModel.ProfileKeyToDisplay(target.Config.JavaProfile);
            if (ReferenceEquals(SelectedServer, target))
            {
                _suppressEditCoreSync = true;
                try
                {
                    EditTargetCore = target.Core;
                    EditTargetMinecraftVersion = target.MinecraftVersion;
                }
                finally
                {
                    _suppressEditCoreSync = false;
                }
            }
            HasDetectedStartupConflict = false;
            EnsureValidServerContentTypeForSelectedCore();
            OnPropertyChanged(nameof(ServerContentCoreHint));
            NotifyServerStateProperties();
            await RefreshSelectedServerDataAsync();
            PanelNotice = L($"Ядро обновлено: {target.CoreVersionLabel}.", $"Core updated: {target.CoreVersionLabel}.");
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExecutePlayerCommandAsync(string action)
    {
        if (SelectedServer is null || string.IsNullOrWhiteSpace(PlayerActionNameInput))
            return;

        var nick = PlayerActionNameInput.Trim();
        var cmd = action switch
        {
            "op" => $"op {nick}",
            "deop" => $"deop {nick}",
            "whitelist" => $"whitelist add {nick}",
            "kick" => $"kick {nick}",
            "ban" => $"ban {nick}",
            _ => string.Empty
        };

        if (string.IsNullOrWhiteSpace(cmd)) return;

        if (!SelectedServer.IsOnline)
        {
            PanelNoticeIsError = true;
            PanelNotice = L("Запустите сервер, чтобы выполнить команду игрока.", "Start the server to run player commands.");
            return;
        }

        try
        {
            await _hostService.SendCommandAsync(SelectedServer.Id, cmd);
            PlayerActionNameInput = string.Empty;
            PanelNoticeIsError = false;
            PanelNotice = L($"Команда отправлена: /{cmd}", $"Command sent: /{cmd}");
            await Task.Delay(500);
            await RefreshSelectedServerDataAsync();
        }
        catch (Exception ex)
        {
            PanelNoticeIsError = true;
            PanelNotice = ex.Message;
        }
    }

    [RelayCommand]
    private Task RefreshCurrentTabAsync() => RefreshSelectedServerDataAsync();

    private void OnServerLogReceived(object? sender, LocalServerLogEventArgs e)
    {
        _pendingConsoleLogs.Enqueue(e);
        if (!_consoleFlushTimer.IsEnabled)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_pendingConsoleLogs.IsEmpty && !_consoleFlushTimer.IsEnabled)
                    _consoleFlushTimer.Start();
            });
        }
    }

    private void FlushPendingConsoleLogs()
    {
        if (_pendingConsoleLogs.IsEmpty)
        {
            _consoleFlushTimer.Stop();
            return;
        }

        var appendedToSelected = false;
        var batch = 0;
        while (batch < 200 && _pendingConsoleLogs.TryDequeue(out var e))
        {
            batch++;
            var target = LocalServers.FirstOrDefault(s => s.Id == e.ServerId);
            if (target is null) continue;
            if (AppendConsoleLine(target, e.Timestamp, e.Line, e.IsError, notifyScroll: false))
                appendedToSelected = true;

            if (!target.IsReady && target.IsOnline && e.Line.Contains("Done (", StringComparison.OrdinalIgnoreCase))
            {
                target.IsReady = true;
                if (SelectedServer?.Id == target.Id)
                    NotifyServerStateProperties();
            }

            if (SelectedServer?.Id == target.Id)
            {
                if (e.Line.Contains("No key dimensions", StringComparison.OrdinalIgnoreCase) ||
                    e.Line.Contains("Failed to load datapacks", StringComparison.OrdinalIgnoreCase) ||
                    e.Line.Contains("getLevelDataAndDimensions", StringComparison.OrdinalIgnoreCase))
                {
                    HasDetectedStartupConflict = true;
                    DetectedStartupConflictHint = L(
                        "Сервер не смог загрузить мир или датапаки (частая причина после смены версии/ядра). Можно безопасно сохранить мир в ZIP-бэкап и сбросить конфликтующие файлы.",
                        "Server failed to load the world or datapacks (common after changing core/version). You can back up the world to ZIP and reset conflicting files.");
                }
                else if (e.Line.Contains("UnsupportedClassVersionError", StringComparison.OrdinalIgnoreCase))
                {
                    HasDetectedStartupConflict = true;
                    DetectedStartupConflictHint = L(
                        "Версия Java не подходит для этого ядра Minecraft. Нажмите «Исправить конфликты», чтобы переключить Java на автоподбор.",
                        "The selected Java version does not match this Minecraft core. Click \"Fix conflicts\" to switch Java to Auto.");
                }
                else if (e.Line.Contains("Incompatible mods found", StringComparison.OrdinalIgnoreCase) ||
                         e.Line.Contains("ModResolutionException", StringComparison.OrdinalIgnoreCase))
                {
                    HasDetectedStartupConflict = true;
                    DetectedStartupConflictHint = L(
                        "Обнаружены несовместимые моды в папке mods/. Нажмите «Исправить конфликты», чтобы безопасно отключить их.",
                        "Incompatible mods detected in mods/. Click \"Fix conflicts\" to safely disable them.");
                }
            }
        }

        if (appendedToSelected)
        {
            OnPropertyChanged(nameof(HasConsoleLogs));
            ConsoleOutputAppended?.Invoke(this, EventArgs.Empty);
        }

        if (_pendingConsoleLogs.IsEmpty)
            _consoleFlushTimer.Stop();
    }

    private void OnServerStateChanged(object? sender, LocalServerStateChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            FlushPendingConsoleLogs();
            var target = LocalServers.FirstOrDefault(s => s.Id == e.ServerId);
            if (target is null) return;
            target.IsOnline = e.IsRunning;
            if (!e.IsRunning) target.IsReady = false;
            if (e.IsRunning && !_metricsTimer.IsEnabled)
                _metricsTimer.Start();
            else if (!e.IsRunning && LocalServers.All(s => !s.IsOnline))
                _metricsTimer.Stop();
            if (SelectedServer?.Id == target.Id)
            {
                NotifyServerStateProperties();
                _ = RefreshSelectedServerDataAsync();
            }
        });
    }

    private bool AppendConsoleLine(LocalHostedServerViewModel server, DateTimeOffset ts, string line, bool isError, bool notifyScroll = true)
    {
        var level = isError || line.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
            ? "ERROR"
            : line.Contains("WARN", StringComparison.OrdinalIgnoreCase)
                ? "WARN"
                : string.Empty;

        var entry = new LocalHostLogEntry(ts.ToLocalTime().ToString("HH:mm:ss"), level, line);
        server.ConsoleLogs.Add(entry);
        while (server.ConsoleLogs.Count > MaxConsoleLinesPerServer)
            server.ConsoleLogs.RemoveAt(0);

        if (SelectedServer?.Id == server.Id)
        {
            var passes = ConsoleFilterIndex == 0 ||
                         (ConsoleFilterIndex == 1 && !entry.IsWarn && !entry.IsError) ||
                         (ConsoleFilterIndex == 2 && (entry.IsWarn || entry.IsError));
            if (passes)
            {
                FilteredConsoleLogs.Add(entry);
                while (FilteredConsoleLogs.Count > MaxConsoleLinesPerServer)
                    FilteredConsoleLogs.RemoveAt(0);
                if (notifyScroll)
                {
                    OnPropertyChanged(nameof(HasConsoleLogs));
                    ConsoleOutputAppended?.Invoke(this, EventArgs.Empty);
                }
                return true;
            }
        }

        return false;
    }

    private void RefreshLiveMetrics()
    {
        var srv = SelectedServer;
        if (srv is null)
        {
            if (LocalServers.All(s => !s.IsOnline))
                _metricsTimer.Stop();
            return;
        }

        var m = _hostService.GetMetrics(srv.Id);
        if (!m.IsRunning && LocalServers.All(s => !s.IsOnline))
            _metricsTimer.Stop();
        var nextReady = m.IsRunning && m.IsReady;
        var nextCpu = $"{m.CpuPercent:0.0}%";
        var nextRam = FormatBytes(m.MemoryBytes);
        var nextDisk = FormatBytes(m.DiskBytes);

        var stateChanged = srv.IsOnline != m.IsRunning || srv.IsReady != nextReady;
        var cpuChanged = !string.Equals(srv.CpuUsageText, nextCpu, StringComparison.Ordinal);
        var ramChanged = !string.Equals(srv.RamUsedText, nextRam, StringComparison.Ordinal);
        var diskChanged = !string.Equals(srv.DiskUsedText, nextDisk, StringComparison.Ordinal);

        if (!stateChanged && !cpuChanged && !ramChanged && !diskChanged)
            return;

        if (stateChanged)
        {
            srv.IsOnline = m.IsRunning;
            srv.IsReady = nextReady;
            OnPropertyChanged(nameof(IsSelectedOnline));
            OnPropertyChanged(nameof(IsSelectedReady));
            OnPropertyChanged(nameof(IsSelectedStarting));
            OnPropertyChanged(nameof(IsSelectedOffline));
            OnPropertyChanged(nameof(CanStartSelected));
            OnPropertyChanged(nameof(CanRestartOrStopSelected));
        }

        if (cpuChanged)
        {
            srv.CpuUsageText = nextCpu;
            OnPropertyChanged(nameof(HeaderCpu));
        }

        if (ramChanged)
        {
            srv.RamUsedText = nextRam;
            OnPropertyChanged(nameof(HeaderRam));
        }

        if (diskChanged)
        {
            srv.DiskUsedText = nextDisk;
            OnPropertyChanged(nameof(HeaderDisk));
        }
    }

    private string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
            return L($"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} ГБ", $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB");
        return L($"{bytes / (1024.0 * 1024.0):0} МБ", $"{bytes / (1024.0 * 1024.0):0} MB");
    }

    private void RebuildFilteredConsole()
    {
        FilteredConsoleLogs.Clear();
        if (SelectedServer is not null)
        {
            foreach (var entry in SelectedServer.ConsoleLogs)
            {
                if (ConsoleFilterIndex == 1 && (entry.IsWarn || entry.IsError)) continue;
                if (ConsoleFilterIndex == 2 && !entry.IsWarn && !entry.IsError) continue;
                FilteredConsoleLogs.Add(entry);
            }
        }

        OnPropertyChanged(nameof(HasConsoleLogs));
        ConsoleOutputAppended?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyServerStateProperties()
    {
        OnPropertyChanged(nameof(HasSelectedServer));
        OnPropertyChanged(nameof(IsSelectedOnline));
        OnPropertyChanged(nameof(IsSelectedReady));
        OnPropertyChanged(nameof(IsSelectedStarting));
        OnPropertyChanged(nameof(IsSelectedOffline));
        OnPropertyChanged(nameof(CanStartSelected));
        OnPropertyChanged(nameof(CanRestartOrStopSelected));
        OnPropertyChanged(nameof(HeaderServerName));
        OnPropertyChanged(nameof(HeaderAddress));
        OnPropertyChanged(nameof(HeaderCoreVersion));
        OnPropertyChanged(nameof(HeaderCpu));
        OnPropertyChanged(nameof(HeaderRam));
        OnPropertyChanged(nameof(HeaderDisk));
    }
}
