using System.Text.Json;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Microsoft.Data.Sqlite;

namespace Wyden.Infrastructure.Storage;

public sealed class SqliteModRepository : IModRepository
{
    private readonly ILauncherDatabase _database;

    public SqliteModRepository(ILauncherDatabase database)
    {
        _database = database;
    }

    public async Task<IReadOnlyList<ModItem>> GetByInstanceAsync(string instanceId, CancellationToken ct = default)
    {
        var list = new List<ModItem>();
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, instance_id, file_name, is_enabled, display_name, version_number,
                   content_type, platform, project_id, version_id, icon_url, sha1, sha512, murmur2,
                   required_dependencies_json, installed_at
            FROM installed_mods
            WHERE instance_id = $inst
            ORDER BY display_name COLLATE NOCASE ASC;
            """;
        cmd.Parameters.AddWithValue("$inst", instanceId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var depsJson = reader.IsDBNull(14) ? null : reader.GetString(14);
            var deps = ParseDependencies(depsJson);

            list.Add(new ModItem
            {
                Id = reader.GetString(0),
                InstanceId = reader.GetString(1),
                FileName = reader.GetString(2),
                IsEnabled = reader.GetInt32(3) == 1,
                DisplayName = reader.GetString(4),
                VersionNumber = reader.IsDBNull(5) ? null : reader.GetString(5),
                ContentType = (ModContentType)reader.GetInt32(6),
                Platform = (ModPlatform)reader.GetInt32(7),
                ProjectId = reader.IsDBNull(8) ? null : reader.GetString(8),
                VersionId = reader.IsDBNull(9) ? null : reader.GetString(9),
                IconUrl = reader.IsDBNull(10) ? null : reader.GetString(10),
                Sha1 = reader.IsDBNull(11) ? null : reader.GetString(11),
                Sha512 = reader.IsDBNull(12) ? null : reader.GetString(12),
                Murmur2 = reader.IsDBNull(13) ? null : (uint)reader.GetInt64(13),
                Dependencies = deps,
                InstalledAt = DateTimeOffset.TryParse(reader.GetString(15), out var dt) ? dt : DateTimeOffset.UtcNow
            });
        }

        return list;
    }

    public async Task UpsertAsync(ModItem mod, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO installed_mods(
                id, instance_id, file_name, is_enabled, display_name, version_number,
                content_type, platform, project_id, version_id, icon_url, sha1, sha512, murmur2,
                required_dependencies_json, installed_at)
            VALUES (
                $id, $inst, $file, $en, $name, $ver,
                $ctype, $plat, $proj, $verId, $icon, $sha1, $sha512, $murmur2,
                $deps, $at)
            ON CONFLICT(id) DO UPDATE SET
                file_name = excluded.file_name,
                is_enabled = excluded.is_enabled,
                display_name = excluded.display_name,
                version_number = excluded.version_number,
                content_type = excluded.content_type,
                platform = excluded.platform,
                project_id = excluded.project_id,
                version_id = excluded.version_id,
                icon_url = COALESCE(excluded.icon_url, installed_mods.icon_url),
                sha1 = COALESCE(excluded.sha1, installed_mods.sha1),
                sha512 = COALESCE(excluded.sha512, installed_mods.sha512),
                murmur2 = COALESCE(excluded.murmur2, installed_mods.murmur2),
                required_dependencies_json = excluded.required_dependencies_json;
            """;

        cmd.Parameters.AddWithValue("$id", mod.Id);
        cmd.Parameters.AddWithValue("$inst", mod.InstanceId);
        cmd.Parameters.AddWithValue("$file", mod.FileName);
        cmd.Parameters.AddWithValue("$en", mod.IsEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$name", mod.DisplayName);
        cmd.Parameters.AddWithValue("$ver", (object?)mod.VersionNumber ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ctype", (int)mod.ContentType);
        cmd.Parameters.AddWithValue("$plat", (int)mod.Platform);
        cmd.Parameters.AddWithValue("$proj", (object?)mod.ProjectId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$verId", (object?)mod.VersionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$icon", (object?)mod.IconUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sha1", (object?)mod.Sha1 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sha512", (object?)mod.Sha512 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$murmur2", mod.Murmur2.HasValue ? (long)mod.Murmur2.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$deps", mod.Dependencies.Count > 0 ? JsonSerializer.Serialize(mod.Dependencies) : DBNull.Value);
        cmd.Parameters.AddWithValue("$at", mod.InstalledAt.ToString("O"));

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateFileAndEnabledAsync(string instanceId, string oldFileName, string newFileName, bool isEnabled, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE installed_mods
            SET file_name = $newFile, is_enabled = $en
            WHERE instance_id = $inst AND LOWER(file_name) = LOWER($oldFile);
            """;
        cmd.Parameters.AddWithValue("$newFile", newFileName);
        cmd.Parameters.AddWithValue("$en", isEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$inst", instanceId);
        cmd.Parameters.AddWithValue("$oldFile", oldFileName);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteByFileNameAsync(string instanceId, string fileName, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM installed_mods
            WHERE instance_id = $inst AND LOWER(file_name) = LOWER($file);
            """;
        cmd.Parameters.AddWithValue("$inst", instanceId);
        cmd.Parameters.AddWithValue("$file", fileName);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static List<ModDependencyRef> ParseDependencies(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<ModDependencyRef>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }
}
