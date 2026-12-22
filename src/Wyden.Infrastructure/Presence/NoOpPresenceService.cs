using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Presence;

/// <summary>
/// No-Op реализация IPresenceService — точка подключения будущих статусов активности без влияния на ядро.
/// </summary>
public sealed class NoOpPresenceService : IPresenceService
{
    public Task UpdatePresenceAsync(PresenceState state, CancellationToken ct = default) =>
        Task.CompletedTask;

    public PresenceConnectionStatus GetDiagnosticStatus() =>
        new(PresenceDiagnosticState.Disabled);

    public Task<PresenceConnectionStatus> ReconnectAndVerifyAsync(CancellationToken ct = default) =>
        Task.FromResult(GetDiagnosticStatus());
}
