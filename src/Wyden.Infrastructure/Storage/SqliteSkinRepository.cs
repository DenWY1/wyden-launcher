using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Microsoft.Data.Sqlite;

namespace Wyden.Infrastructure.Storage;

public sealed class SqliteSkinRepository : ISkinRepository
{
    private readonly ILauncherDatabase _database;

    public SqliteSkinRepository(ILauncherDatabase database)
    {
        _database = database;
    }

    public async Task<IReadOnlyList<SkinItem>> GetAllAsync(CancellationToken ct = default)
    {
        var skins = new List<SkinItem>();
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, file_path, variant, source_url, created_at
            FROM skins
            ORDER BY created_at DESC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            skins.Add(new SkinItem
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                FilePath = reader.GetString(2),
                Variant = (SkinModelVariant)reader.GetInt32(3),
                SourceUrl = reader.IsDBNull(4) ? null : reader.GetString(4),
                CreatedAt = DateTimeOffset.Parse(reader.GetString(5))
            });
        }

        return skins;
    }

    public async Task UpsertAsync(SkinItem skin, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(skin);

        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO skins(id, name, file_path, variant, source_url, created_at)
            VALUES ($id, $name, $filePath, $variant, $sourceUrl, $createdAt)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                file_path = excluded.file_path,
                variant = excluded.variant,
                source_url = excluded.source_url;
            """;
        cmd.Parameters.AddWithValue("$id", skin.Id);
        cmd.Parameters.AddWithValue("$name", skin.Name);
        cmd.Parameters.AddWithValue("$filePath", skin.FilePath);
        cmd.Parameters.AddWithValue("$variant", (int)skin.Variant);
        cmd.Parameters.AddWithValue("$sourceUrl", (object?)skin.SourceUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$createdAt", skin.CreatedAt.ToString("O"));

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string skinId, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM skins WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", skinId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
