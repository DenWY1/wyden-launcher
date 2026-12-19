using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Microsoft.Data.Sqlite;

namespace Wyden.Infrastructure.Storage;

public sealed class SqliteServerRepository : IServerRepository
{
    private readonly ILauncherDatabase _database;

    public SqliteServerRepository(ILauncherDatabase database)
    {
        _database = database;
    }

    public async Task<IReadOnlyList<ServerEntry>> GetAllAsync(CancellationToken ct = default)
    {
        var list = new List<ServerEntry>();

        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, address, port, instance_id, sort_order, last_motd, last_icon_base64
            FROM servers
            ORDER BY sort_order ASC, name ASC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new ServerEntry
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                Address = reader.GetString(2),
                Port = reader.GetInt32(3),
                LinkedInstanceId = reader.IsDBNull(4) ? null : reader.GetString(4),
                SortOrder = reader.GetInt32(5),
                LastMotd = reader.IsDBNull(6) ? null : reader.GetString(6),
                LastIconBase64 = reader.IsDBNull(7) ? null : reader.GetString(7)
            });
        }

        return list;
    }

    public async Task UpsertAsync(ServerEntry server, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO servers (id, name, address, port, instance_id, sort_order, last_motd, last_icon_base64)
            VALUES ($id, $name, $address, $port, $instanceId, $sortOrder, $motd, $icon)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                address = excluded.address,
                port = excluded.port,
                instance_id = excluded.instance_id,
                sort_order = excluded.sort_order,
                last_motd = excluded.last_motd,
                last_icon_base64 = excluded.last_icon_base64;
            """;

        cmd.Parameters.AddWithValue("$id", server.Id);
        cmd.Parameters.AddWithValue("$name", server.Name);
        cmd.Parameters.AddWithValue("$address", server.Address);
        cmd.Parameters.AddWithValue("$port", server.Port);
        cmd.Parameters.AddWithValue("$instanceId", (object?)server.LinkedInstanceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sortOrder", server.SortOrder);
        cmd.Parameters.AddWithValue("$motd", (object?)server.LastMotd ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$icon", (object?)server.LastIconBase64 ?? DBNull.Value);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateSortOrdersAsync(IReadOnlyList<(string ServerId, int SortOrder)> updates, CancellationToken ct = default)
    {
        if (updates.Count == 0)
            return;

        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE servers SET sort_order = $sortOrder WHERE id = $id;";

        var pOrder = cmd.Parameters.Add("$sortOrder", SqliteType.Integer);
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);

        foreach (var (serverId, sortOrder) in updates)
        {
            pOrder.Value = sortOrder;
            pId.Value = serverId;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string serverId, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM servers WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", serverId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
