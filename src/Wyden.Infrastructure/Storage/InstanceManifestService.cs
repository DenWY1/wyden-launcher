using System.Text;
using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Storage;

/// <summary>
/// Атомарное чтение и сохранение версионируемого манифеста instances/&lt;Folder&gt;/instance.json
/// с сохранением опциональных секций (jvm, sync, linkedServer) от будущих обновлений.
/// </summary>
public sealed class InstanceManifestService : IInstanceManifestService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly IPathService _pathService;
    private readonly IModRepository _modRepository;

    public InstanceManifestService(IPathService pathService, IModRepository modRepository)
    {
        _pathService = pathService;
        _modRepository = modRepository;
    }

    public async Task<InstanceManifest?> LoadAsync(Instance instance, CancellationToken ct = default)
    {
        var manifestPath = _pathService.GetInstanceManifestPath(instance.EffectiveFolderKey);
        if (!File.Exists(manifestPath))
            return null;

        try
        {
            var json = await File.ReadAllTextAsync(manifestPath, Encoding.UTF8, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<InstanceManifest>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public async Task SaveAsync(Instance instance, IReadOnlyList<ModItem>? installedContent = null, CancellationToken ct = default)
    {
        var existing = await LoadAsync(instance, ct).ConfigureAwait(false);
        var items = installedContent ?? await _modRepository.GetByInstanceAsync(instance.Id, ct).ConfigureAwait(false);

        var manifest = new InstanceManifest
        {
            SchemaVersion = 1,
            Id = instance.Id,
            Name = instance.Name,
            McVersion = instance.MinecraftVersion,
            Loader = instance.LoaderType.ToString().ToLowerInvariant(),
            LoaderVersion = instance.LoaderVersion,
            CreatedAt = instance.CreatedAt,
            LastPlayed = instance.LastPlayedAt,
            JavaPath = string.IsNullOrWhiteSpace(instance.Overrides.JavaExecutablePath) ? null : instance.Overrides.JavaExecutablePath,
            MaxMemoryMb = instance.Overrides.AllocatedRamMb,
            JvmArgs = string.IsNullOrWhiteSpace(instance.Overrides.AdditionalJvmArgs) ? null : instance.Overrides.AdditionalJvmArgs,
            WindowWidth = instance.Overrides.WindowWidth,
            WindowHeight = instance.Overrides.WindowHeight,
            Mods = BuildContentEntries(items, ModContentType.Mod),
            ResourcePacks = BuildContentEntries(items, ModContentType.ResourcePack),
            ShaderPacks = BuildContentEntries(items, ModContentType.ShaderPack),
            // Preserve optional future-stage sections untouched if already present
            Jvm = existing?.Jvm,
            Sync = existing?.Sync,
            LinkedServer = existing?.LinkedServer
        };

        var manifestPath = _pathService.GetInstanceManifestPath(instance.EffectiveFolderKey);
        var dir = Path.GetDirectoryName(manifestPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tmpPath = manifestPath + ".tmp";
        var json = JsonSerializer.Serialize(manifest, JsonOptions);
        await File.WriteAllTextAsync(tmpPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
        File.Move(tmpPath, manifestPath, overwrite: true);
    }

    private static List<ManifestContentEntry> BuildContentEntries(IReadOnlyList<ModItem> items, ModContentType type) =>
        items
            .Where(i => i.ContentType == type)
            .OrderBy(i => i.FileName, StringComparer.OrdinalIgnoreCase)
            .Select(i => new ManifestContentEntry
            {
                ProjectId = i.ProjectId,
                VersionId = i.VersionId,
                FileName = i.FileName,
                Sha512 = i.Sha512,
                Source = i.Platform switch
                {
                    ModPlatform.Modrinth => "modrinth",
                    ModPlatform.CurseForge => "curseforge",
                    _ => "local"
                },
                Enabled = i.IsEnabled,
                Dependencies = i.Dependencies
                    .Where(d => d.DependencyType == ModDependencyType.Required && !string.IsNullOrWhiteSpace(d.ProjectId))
                    .Select(d => d.ProjectId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
            })
            .ToList();
}
