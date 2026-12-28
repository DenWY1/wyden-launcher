using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Presence;

public sealed class NoOpPresenceService : IPresenceService
{
    public Task UpdatePresenceAsync(PresenceState state, CancellationToken ct = default) =>
        Task.CompletedTask;

    public PresenceConnectionStatus GetDiagnosticStatus() =>
        new(PresenceDiagnosticState.Disabled);

    public Task<PresenceConnectionStatus> ReconnectAndVerifyAsync(CancellationToken ct = default) =>
        Task.FromResult(GetDiagnosticStatus());
}
