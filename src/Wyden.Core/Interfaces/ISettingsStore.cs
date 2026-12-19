using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public interface ISettingsStore
{
    LauncherSettings Current { get; }
    event EventHandler<LauncherSettings>? SettingsChanged;

    Task<LauncherSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(LauncherSettings settings, CancellationToken ct = default);
    Task<SyncProfile> LoadSyncProfileAsync(CancellationToken ct = default);
    Task SaveSyncProfileAsync(SyncProfile profile, CancellationToken ct = default);
}
