using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public interface IServerRepository
{
    Task<IReadOnlyList<ServerEntry>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(ServerEntry server, CancellationToken ct = default);
    Task UpdateSortOrdersAsync(IReadOnlyList<(string ServerId, int SortOrder)> updates, CancellationToken ct = default);
    Task DeleteAsync(string serverId, CancellationToken ct = default);
}

public interface IServerPinger
{
    Task<ServerPingResult> PingAsync(string address, int port = 25565, CancellationToken ct = default);
}
