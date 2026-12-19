using System.Text.Json.Serialization;

namespace Wyden.Core.Models;

/// <summary>
/// Версионируемый манифест сборки (instances/&lt;Folder&gt;/instance.json).
/// Спроектирован с опциональными секциями (jvm, sync, linkedServer) для будущих обновлений без ломки совместимости.
/// </summary>
public sealed class InstanceManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("mcVersion")]
    public string McVersion { get; set; } = string.Empty;

    [JsonPropertyName("loader")]
    public string Loader { get; set; } = "vanilla";

    [JsonPropertyName("loaderVersion")]
    public string? LoaderVersion { get; set; }

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("lastPlayed")]
    public DateTimeOffset? LastPlayed { get; set; }

    // Наследуемые настройки запуска (null = использовать глобальные настройки лаунчера)
    [JsonPropertyName("javaPath")]
    public string? JavaPath { get; set; }

    [JsonPropertyName("maxMemoryMb")]
    public int? MaxMemoryMb { get; set; }

    [JsonPropertyName("jvmArgs")]
    public string? JvmArgs { get; set; }

    [JsonPropertyName("windowWidth")]
    public int? WindowWidth { get; set; }

    [JsonPropertyName("windowHeight")]
    public int? WindowHeight { get; set; }

    // Контент сборки (для детерминированной синхронизации, обновлений и будущего Mod Bisect)
    [JsonPropertyName("mods")]
    public List<ManifestContentEntry> Mods { get; set; } = [];

    [JsonPropertyName("resourcePacks")]
    public List<ManifestContentEntry> ResourcePacks { get; set; } = [];

    [JsonPropertyName("shaderPacks")]
    public List<ManifestContentEntry> ShaderPacks { get; set; } = [];

    // Опциональные секции под будущие обновления (допускают null при десериализации)
    [JsonPropertyName("jvm")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ManifestJvmProfile? Jvm { get; set; }

    [JsonPropertyName("sync")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ManifestSyncSection? Sync { get; set; }

    [JsonPropertyName("linkedServer")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ManifestLinkedServer? LinkedServer { get; set; }
}

public sealed class ManifestContentEntry
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("versionId")]
    public string? VersionId { get; set; }

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("sha512")]
    public string? Sha512 { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = "local"; // modrinth | curseforge | local

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("dependencies")]
    public List<string> Dependencies { get; set; } = [];
}

public sealed class ManifestJvmProfile
{
    [JsonPropertyName("gcPreset")]
    public string? GcPreset { get; set; }

    [JsonPropertyName("optimizationProfile")]
    public string? OptimizationProfile { get; set; }
}

public sealed class ManifestSyncSection
{
    [JsonPropertyName("remotePackId")]
    public string? RemotePackId { get; set; }

    [JsonPropertyName("patchVersion")]
    public string? PatchVersion { get; set; }

    [JsonPropertyName("manifestUrl")]
    public string? ManifestUrl { get; set; }
}

public sealed class ManifestLinkedServer
{
    [JsonPropertyName("host")]
    public string? Host { get; set; }

    [JsonPropertyName("port")]
    public int Port { get; set; } = 25565;

    [JsonPropertyName("serverId")]
    public string? ServerId { get; set; }

    [JsonPropertyName("autoConnect")]
    public bool AutoConnect { get; set; }
}
