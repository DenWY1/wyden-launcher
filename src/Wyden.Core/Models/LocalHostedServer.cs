namespace Wyden.Core.Models;

public enum LocalServerCoreType
{
    Paper = 0,
    Purpur = 1,
    Fabric = 2,
    NeoForge = 3,
    Forge = 4,
    Vanilla = 5,
    Quilt = 6,
    Spigot = 7,
    Folia = 8,
    Mohist = 9,
    Youer = 10,
    Banner = 11,
    ArclightForge = 12,
    ArclightNeoForge = 13,
    ArclightFabric = 14
}

public sealed record LocalServerCoreCapabilities(
    bool SupportsPlugins,
    bool SupportsMods,
    bool SupportsDatapacks,
    ModLoaderType? ModLoader,
    IReadOnlyList<string>? PluginLoaders = null);

public static class LocalServerCoreCapabilitiesExtensions
{
    private static readonly string[] PaperPluginLoaders = ["paper", "purpur", "spigot", "bukkit"];
    private static readonly string[] SpigotPluginLoaders = ["spigot", "bukkit"];
    private static readonly string[] FoliaPluginLoaders = ["folia"];

    public static LocalServerCoreCapabilities GetCapabilities(this LocalServerCoreType core) => core switch
    {
        LocalServerCoreType.Paper or LocalServerCoreType.Purpur =>
            new LocalServerCoreCapabilities(SupportsPlugins: true, SupportsMods: false, SupportsDatapacks: true, ModLoader: null, PluginLoaders: PaperPluginLoaders),
        LocalServerCoreType.Spigot =>
            new LocalServerCoreCapabilities(SupportsPlugins: true, SupportsMods: false, SupportsDatapacks: true, ModLoader: null, PluginLoaders: SpigotPluginLoaders),
        LocalServerCoreType.Folia =>
            new LocalServerCoreCapabilities(SupportsPlugins: true, SupportsMods: false, SupportsDatapacks: true, ModLoader: null, PluginLoaders: FoliaPluginLoaders),
        LocalServerCoreType.Fabric =>
            new LocalServerCoreCapabilities(SupportsPlugins: false, SupportsMods: true, SupportsDatapacks: true, ModLoader: ModLoaderType.Fabric),
        LocalServerCoreType.Quilt =>
            new LocalServerCoreCapabilities(SupportsPlugins: false, SupportsMods: true, SupportsDatapacks: true, ModLoader: ModLoaderType.Quilt),
        LocalServerCoreType.Forge =>
            new LocalServerCoreCapabilities(SupportsPlugins: false, SupportsMods: true, SupportsDatapacks: true, ModLoader: ModLoaderType.Forge),
        LocalServerCoreType.NeoForge =>
            new LocalServerCoreCapabilities(SupportsPlugins: false, SupportsMods: true, SupportsDatapacks: true, ModLoader: ModLoaderType.NeoForge),
        LocalServerCoreType.Mohist or LocalServerCoreType.ArclightForge =>
            new LocalServerCoreCapabilities(SupportsPlugins: true, SupportsMods: true, SupportsDatapacks: true, ModLoader: ModLoaderType.Forge, PluginLoaders: SpigotPluginLoaders),
        LocalServerCoreType.Youer =>
            new LocalServerCoreCapabilities(SupportsPlugins: true, SupportsMods: true, SupportsDatapacks: true, ModLoader: ModLoaderType.NeoForge, PluginLoaders: PaperPluginLoaders),
        LocalServerCoreType.ArclightNeoForge =>
            new LocalServerCoreCapabilities(SupportsPlugins: true, SupportsMods: true, SupportsDatapacks: true, ModLoader: ModLoaderType.NeoForge, PluginLoaders: SpigotPluginLoaders),
        LocalServerCoreType.Banner or LocalServerCoreType.ArclightFabric =>
            new LocalServerCoreCapabilities(SupportsPlugins: true, SupportsMods: true, SupportsDatapacks: true, ModLoader: ModLoaderType.Fabric, PluginLoaders: SpigotPluginLoaders),
        _ =>
            new LocalServerCoreCapabilities(SupportsPlugins: false, SupportsMods: false, SupportsDatapacks: true, ModLoader: null)
    };
}

public sealed class LocalHostedServerConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string FolderName { get; set; } = string.Empty;
    public LocalServerCoreType Core { get; set; } = LocalServerCoreType.Paper;
    public string MinecraftVersion { get; set; } = "1.21.4";
    public string? CoreBuild { get; set; }
    public int RamMb { get; set; } = 4096;
    public int Port { get; set; } = 25565;
    public string JvmArgs { get; set; } = "-XX:+UseG1GC -XX:+ParallelRefProcEnabled -XX:MaxGCPauseMillis=200";
    public string JavaProfile { get; set; } = "auto";
    public bool AutoRestartOnCrash { get; set; } = true;
    public bool EulaAccepted { get; set; } = true;
    public string ServerJarFileName { get; set; } = "server.jar";
    public bool UseArgFileLaunch { get; set; }
    public string? ArgFilePath { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastStartedAt { get; set; }
}

public sealed record LocalServerFileEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    long SizeBytes,
    DateTimeOffset ModifiedAt,
    bool IsEnabled = true,
    string RelativePath = "");

public sealed record LocalServerBackupInfo(
    string FileName,
    string FullPath,
    long SizeBytes,
    DateTimeOffset CreatedAt);

public sealed record LocalServerPlayerEntry(
    string Name,
    string? Uuid,
    bool IsOp,
    bool IsWhitelisted,
    bool IsBanned);

public sealed record LocalServerMetrics(
    double CpuPercent,
    long MemoryBytes,
    long DiskBytes,
    bool IsRunning,
    bool IsReady);

public sealed class LocalServerLogEventArgs : EventArgs
{
    public LocalServerLogEventArgs(string serverId, DateTimeOffset timestamp, string line, bool isError)
    {
        ServerId = serverId;
        Timestamp = timestamp;
        Line = line;
        IsError = isError;
    }

    public string ServerId { get; }
    public DateTimeOffset Timestamp { get; }
    public string Line { get; }
    public bool IsError { get; }
}

public sealed class LocalServerStateChangedEventArgs : EventArgs
{
    public LocalServerStateChangedEventArgs(string serverId, bool isRunning, int? exitCode = null, string? statusMessage = null)
    {
        ServerId = serverId;
        IsRunning = isRunning;
        ExitCode = exitCode;
        StatusMessage = statusMessage;
    }

    public string ServerId { get; }
    public bool IsRunning { get; }
    public int? ExitCode { get; }
    public string? StatusMessage { get; }
}

public enum ServerCoreConflictSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public enum ServerCoreFixActionKind
{
    BackupAndResetWorld = 0,
    CleanOldCoreRuntime = 1,
    DisableIncompatibleMods = 2,
    DisableIncompatiblePlugins = 3,
    DisableDatapacks = 4,
    ResetJavaToAuto = 5,
    CleanOldCoreConfigs = 6
}

public sealed record ServerCoreSwitchConflict(
    ServerCoreFixActionKind ActionKind,
    ServerCoreConflictSeverity Severity,
    string TitleRu,
    string TitleEn,
    string DescriptionRu,
    string DescriptionEn,
    bool RecommendedByDefault,
    string? AffectedSummary = null);

public sealed record ServerCoreSwitchOptions(
    bool BackupAndResetWorld = false,
    bool CleanOldCoreRuntime = false,
    bool DisableIncompatibleMods = false,
    bool DisableIncompatiblePlugins = false,
    bool DisableDatapacks = false,
    bool ResetJavaToAuto = false,
    bool CleanOldCoreConfigs = false);

public sealed record ServerCoreSwitchPlan(
    LocalServerCoreType SourceCore,
    string SourceMinecraftVersion,
    LocalServerCoreType TargetCore,
    string TargetMinecraftVersion,
    IReadOnlyList<ServerCoreSwitchConflict> Conflicts);
