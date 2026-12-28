namespace Wyden.Core.Models;

public enum ThemePreset
{
    NeutralCharcoal = 0,
    PureOnyx = 1,
    DeepNavy = 2
}

public enum AccentPreset
{
    Blue = 0,
    BrightBlue = 1,
    SteelBlue = 2
}

public enum HomeScreenMode
{
    InstancesGrid = 0,
    CharacterShowcase = 1
}

public enum InstanceViewMode
{
    Grid = 0,
    CompactGrid = 1,
    List = 2
}

public enum InstanceSortMode
{
    LastPlayed = 0,
    Name = 1,
    Playtime = 2,
    MinecraftVersion = 3,
    Manual = 4
}

public enum LauncherWindowBehavior
{
    KeepOpen = 0,
    MinimizeOnLaunch = 1,
    HideUntilGameExit = 2
}

public enum ProxyMode
{
    System = 0,
    Direct = 1,
    Http = 2,
    Socks5 = 3
}

public sealed class ProxySettings
{
    public ProxyMode Mode { get; set; } = ProxyMode.System;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 8080;
    public string? Username { get; set; }
    public string? EncryptedPasswordBase64 { get; set; }
}

public sealed class AiAssistantSettings
{
    public bool IsEnabled { get; set; }
    public string EndpointUrl { get; set; } = "http://localhost:11434/v1";
    public string ModelName { get; set; } = "qwen3:8b";
    public string? EncryptedApiKeyBase64 { get; set; }
}

public sealed class LauncherSettings
{
    // Appearance & UI
    public ThemePreset Theme { get; set; } = ThemePreset.PureOnyx;
    public AccentPreset Accent { get; set; } = AccentPreset.Blue;
    public HomeScreenMode HomeMode { get; set; } = HomeScreenMode.CharacterShowcase;
    public bool CompactPlayInSidebar { get; set; }
    public bool EnableWindowBlur { get; set; } = true;
    public bool EnableAnimations { get; set; } = true;
    public bool LowMemorySoftwareRender { get; set; }
    public CompanionDisplayMode CompanionMode { get; set; } = CompanionDisplayMode.Always;
    public bool SeasonalEffectsEnabled { get; set; } = true;
    public InstanceViewMode InstancesViewMode { get; set; } = InstanceViewMode.CompactGrid;
    public InstanceSortMode InstancesSortMode { get; set; } = InstanceSortMode.LastPlayed;
    public string Language { get; set; } = "ru";

    // Window geometry persistence
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public bool WindowMaximized { get; set; }

    // Launch & Java defaults
    public int DefaultRamMb { get; set; } = 4096;
    public int DefaultWindowWidth { get; set; } = 1280;
    public int DefaultWindowHeight { get; set; } = 720;
    public bool StartFullscreen { get; set; }
    public string DefaultJvmArgs { get; set; } = "-XX:+UseG1GC";
    public string? CustomJavaPath { get; set; }
    public bool AutoDownloadJava { get; set; } = true;
    public LauncherWindowBehavior WindowBehaviorOnLaunch { get; set; } = LauncherWindowBehavior.KeepOpen;
    public bool AutoOpenLogsOnLaunch { get; set; }
    public bool AutoOpenCrashAnalyzer { get; set; } = true;
    public string DefaultPreLaunchCommand { get; set; } = string.Empty;
    public string DefaultPostExitCommand { get; set; } = string.Empty;

    // Downloads & Network
    public int MaxConcurrentDownloads { get; set; } = 6;
    public bool VerifyDownloadHashes { get; set; } = true;
    public ProxySettings Proxy { get; set; } = new();

    // Sync & Integrations
    public bool SyncNewInstancesByDefault { get; set; } = true;
    public bool SyncDefaultEnabledMigrated { get; set; }
    public bool AiModelDefaultMigrated { get; set; }
    public bool HasSeededDefaultServers { get; set; }
    public string? LastSelectedInstanceId { get; set; }
    public string? CustomMicrosoftClientId { get; set; }
    public List<string> SkinModPromptDismissedKeys { get; set; } = [];
    public bool UseCustomCurseForgeApiKey { get; set; }
    public string? EncryptedCurseForgeApiKeyBase64 { get; set; }
    public bool DiscordRpcEnabled { get; set; } = true;
    public bool DiscordRpcShowServerAddress { get; set; }
    public string? DiscordRpcApplicationId { get; set; }
    public AiAssistantSettings AiAssistant { get; set; } = new();

    // Developer Mode & local server panel
    public bool DeveloperModeEnabled { get; set; }
    public bool DevEnableLocalServerHost { get; set; } = true;
    public bool DevEnableSocialPrototype { get; set; } = true;
    public bool DevVerboseLaunchLogging { get; set; }
    public bool DevShowRawDiagnostics { get; set; }
    public bool DevExperimentalLoaderChannels { get; set; }
}
