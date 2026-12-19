using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public interface ISettingsSyncService
{
    Task ApplyToInstanceAsync(Instance instance, SyncProfile profile, CancellationToken ct = default);
    Task PullFromInstanceAsync(Instance instance, SyncProfile profile, CancellationToken ct = default);
}
