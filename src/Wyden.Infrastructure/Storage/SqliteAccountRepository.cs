using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Microsoft.Data.Sqlite;

namespace Wyden.Infrastructure.Storage;

public sealed class SqliteAccountRepository : IAccountRepository
{
    private readonly ILauncherDatabase _database;

    public SqliteAccountRepository(ILauncherDatabase database)
    {
        _database = database;
    }

    public async Task<IReadOnlyList<Account>> GetAllAsync(CancellationToken ct = default)
    {
        var accounts = new List<Account>();
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, username, uuid, account_type, auth_server_url, skin_variant,
                   active_skin_id, active_cape_id, encrypted_tokens_base64, token_expires_at,
                   is_active, created_at, last_used_at
            FROM accounts
            ORDER BY is_active DESC, COALESCE(last_used_at, created_at) DESC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            accounts.Add(MapAccount(reader));
        }

        return accounts;
    }

    public async Task<Account?> GetActiveAsync(CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, username, uuid, account_type, auth_server_url, skin_variant,
                   active_skin_id, active_cape_id, encrypted_tokens_base64, token_expires_at,
                   is_active, created_at, last_used_at
            FROM accounts
            ORDER BY is_active DESC, COALESCE(last_used_at, created_at) DESC
            LIMIT 1;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MapAccount(reader) : null;
    }

    public async Task UpsertAsync(Account account, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);

        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO accounts(
                id, username, uuid, account_type, auth_server_url, skin_variant,
                active_skin_id, active_cape_id, encrypted_tokens_base64, token_expires_at,
                is_active, created_at, last_used_at)
            VALUES (
                $id, $username, $uuid, $accountType, $authUrl, $skinVariant,
                $skinId, $capeId, $tokens, $expiresAt,
                $isActive, $createdAt, $lastUsedAt)
            ON CONFLICT(id) DO UPDATE SET
                username = excluded.username,
                uuid = excluded.uuid,
                account_type = excluded.account_type,
                auth_server_url = excluded.auth_server_url,
                skin_variant = excluded.skin_variant,
                active_skin_id = excluded.active_skin_id,
                active_cape_id = excluded.active_cape_id,
                encrypted_tokens_base64 = excluded.encrypted_tokens_base64,
                token_expires_at = excluded.token_expires_at,
                is_active = excluded.is_active,
                last_used_at = excluded.last_used_at;
            """;

        cmd.Parameters.AddWithValue("$id", account.Id);
        cmd.Parameters.AddWithValue("$username", account.Username);
        cmd.Parameters.AddWithValue("$uuid", account.Uuid);
        cmd.Parameters.AddWithValue("$accountType", (int)account.AccountType);
        cmd.Parameters.AddWithValue("$authUrl", (object?)account.AuthServerUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$skinVariant", (int)account.SkinVariant);
        cmd.Parameters.AddWithValue("$skinId", (object?)account.ActiveSkinId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$capeId", (object?)account.ActiveCapeId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tokens", (object?)account.EncryptedTokensBase64 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$expiresAt", account.TokenExpiresAt.HasValue ? account.TokenExpiresAt.Value.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$isActive", account.IsActive ? 1 : 0);
        cmd.Parameters.AddWithValue("$createdAt", account.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$lastUsedAt", account.LastUsedAt.HasValue ? account.LastUsedAt.Value.ToString("O") : DBNull.Value);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task SetActiveAsync(string accountId, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using (var clearCmd = connection.CreateCommand())
        {
            clearCmd.Transaction = tx;
            clearCmd.CommandText = "UPDATE accounts SET is_active = 0;";
            await clearCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var setCmd = connection.CreateCommand())
        {
            setCmd.Transaction = tx;
            setCmd.CommandText = "UPDATE accounts SET is_active = 1, last_used_at = $now WHERE id = $id;";
            setCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            setCmd.Parameters.AddWithValue("$id", accountId);
            await setCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string accountId, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM accounts WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", accountId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static Account MapAccount(SqliteDataReader reader) =>
        new()
        {
            Id = reader.GetString(0),
            Username = reader.GetString(1),
            Uuid = reader.GetString(2),
            AccountType = (AccountType)reader.GetInt32(3),
            AuthServerUrl = reader.IsDBNull(4) ? null : reader.GetString(4),
            SkinVariant = (SkinModelVariant)reader.GetInt32(5),
            ActiveSkinId = reader.IsDBNull(6) ? null : reader.GetString(6),
            ActiveCapeId = reader.IsDBNull(7) ? null : reader.GetString(7),
            EncryptedTokensBase64 = reader.IsDBNull(8) ? null : reader.GetString(8),
            TokenExpiresAt = reader.IsDBNull(9) ? null : DateTimeOffset.Parse(reader.GetString(9)),
            IsActive = reader.GetInt32(10) != 0,
            CreatedAt = DateTimeOffset.Parse(reader.GetString(11)),
            LastUsedAt = reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12))
        };
}
