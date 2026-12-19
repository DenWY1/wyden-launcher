using System.Text.Json;
using System.Text.Json.Serialization;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Storage;

public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly IPathService _pathService;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public JsonSettingsStore(IPathService pathService)
    {
        _pathService = pathService;
    }

    public LauncherSettings Current { get; private set; } = new();

    public event EventHandler<LauncherSettings>? SettingsChanged;

    public async Task<LauncherSettings> LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = _pathService.SettingsFilePath;
            if (!File.Exists(path))
            {
                Current = new LauncherSettings
                {
                    SyncDefaultEnabledMigrated = true,
                    AiModelDefaultMigrated = true
                };
                await WriteAtomicAsync(path, Current, ct).ConfigureAwait(false);
                return Current;
            }

            var rawJson = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            // Graceful migration if user previously had removed coldGraphite theme saved
            rawJson = rawJson.Replace("\"coldGraphite\"", "\"pureOnyx\"", StringComparison.OrdinalIgnoreCase);
            var loaded = JsonSerializer.Deserialize<LauncherSettings>(rawJson, JsonOptions);
            Current = loaded ?? new LauncherSettings
            {
                SyncDefaultEnabledMigrated = true,
                AiModelDefaultMigrated = true
            };

            var dirty = false;
            if (!Current.SyncDefaultEnabledMigrated)
            {
                Current.SyncNewInstancesByDefault = true;
                Current.SyncDefaultEnabledMigrated = true;
                dirty = true;
            }

            if (!Current.AiModelDefaultMigrated)
            {
                if (Current.AiAssistant is not null &&
                    (string.IsNullOrWhiteSpace(Current.AiAssistant.ModelName) ||
                     Current.AiAssistant.ModelName.StartsWith("qwen2.5", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(Current.AiAssistant.ModelName, "gemini-2.5-flash", StringComparison.OrdinalIgnoreCase)))
                {
                    Current.AiAssistant.ModelName = "qwen3:8b";
                }
                Current.AiModelDefaultMigrated = true;
                dirty = true;
            }

            if (dirty)
                await WriteAtomicAsync(path, Current, ct).ConfigureAwait(false);

            return Current;
        }
        catch
        {
            Current = new LauncherSettings();
            return Current;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(LauncherSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _pathService.EnsureDirectoriesExist();
            await WriteAtomicAsync(_pathService.SettingsFilePath, settings, ct).ConfigureAwait(false);
            Current = settings;
        }
        finally
        {
            _ioLock.Release();
        }

        SettingsChanged?.Invoke(this, settings);
    }

    public async Task<SyncProfile> LoadSyncProfileAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = _pathService.SyncProfileFilePath;
            if (!File.Exists(path))
            {
                var defaultProfile = new SyncProfile();
                await WriteAtomicAsync(path, defaultProfile, ct).ConfigureAwait(false);
                return defaultProfile;
            }

            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<SyncProfile>(stream, JsonOptions, ct).ConfigureAwait(false)
                   ?? new SyncProfile();
        }
        catch
        {
            return new SyncProfile();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveSyncProfileAsync(SyncProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            profile.UpdatedAt = DateTimeOffset.UtcNow;
            _pathService.EnsureDirectoriesExist();
            await WriteAtomicAsync(_pathService.SyncProfileFilePath, profile, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static async Task WriteAtomicAsync<T>(string targetPath, T value, CancellationToken ct)
    {
        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(value, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
        File.Move(tempPath, targetPath, overwrite: true);
    }
}
