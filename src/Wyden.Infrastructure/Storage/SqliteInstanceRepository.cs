using Wyden.Core.Interfaces;
using Wyden.Core.Models;
using Microsoft.Data.Sqlite;

namespace Wyden.Infrastructure.Storage;

public sealed class SqliteInstanceRepository : IInstanceRepository
{
    private readonly ILauncherDatabase _database;

    public SqliteInstanceRepository(ILauncherDatabase database)
    {
        _database = database;
    }

    public async Task<IReadOnlyList<Instance>> GetAllInstancesAsync(CancellationToken ct = default)
    {
        var result = new List<Instance>();
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, group_id, minecraft_version, loader_type, loader_version, icon_path,
                   is_pinned, sync_settings_enabled, override_ram_mb, override_java_path, override_jvm_args,
                   override_width, override_height, pre_launch_command, post_exit_command,
                   total_play_seconds, created_at, last_played_at, sort_order, folder_name
            FROM instances
            ORDER BY sort_order ASC, is_pinned DESC, COALESCE(last_played_at, created_at) DESC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(MapInstance(reader));
        }

        return result;
    }

    public async Task<Instance?> GetInstanceByIdAsync(string id, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, group_id, minecraft_version, loader_type, loader_version, icon_path,
                   is_pinned, sync_settings_enabled, override_ram_mb, override_java_path, override_jvm_args,
                   override_width, override_height, pre_launch_command, post_exit_command,
                   total_play_seconds, created_at, last_played_at, sort_order, folder_name
            FROM instances
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MapInstance(reader) : null;
    }

    public async Task UpsertInstanceAsync(Instance instance, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(instance);

        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO instances(
                id, name, folder_name, group_id, minecraft_version, loader_type, loader_version, icon_path,
                is_pinned, sort_order, sync_settings_enabled, override_ram_mb, override_java_path, override_jvm_args,
                override_width, override_height, pre_launch_command, post_exit_command,
                total_play_seconds, created_at, last_played_at)
            VALUES (
                $id, $name, $folderName, $groupId, $mcVer, $loaderType, $loaderVer, $iconPath,
                $isPinned, $sortOrder, $syncEnabled, $ramMb, $javaPath, $jvmArgs,
                $width, $height, $preCmd, $postCmd,
                $playSecs, $createdAt, $lastPlayedAt)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                folder_name = excluded.folder_name,
                group_id = excluded.group_id,
                minecraft_version = excluded.minecraft_version,
                loader_type = excluded.loader_type,
                loader_version = excluded.loader_version,
                icon_path = excluded.icon_path,
                is_pinned = excluded.is_pinned,
                sort_order = excluded.sort_order,
                sync_settings_enabled = excluded.sync_settings_enabled,
                override_ram_mb = excluded.override_ram_mb,
                override_java_path = excluded.override_java_path,
                override_jvm_args = excluded.override_jvm_args,
                override_width = excluded.override_width,
                override_height = excluded.override_height,
                pre_launch_command = excluded.pre_launch_command,
                post_exit_command = excluded.post_exit_command,
                total_play_seconds = excluded.total_play_seconds,
                last_played_at = excluded.last_played_at;
            """;

        cmd.Parameters.AddWithValue("$id", instance.Id);
        cmd.Parameters.AddWithValue("$name", instance.Name);
        cmd.Parameters.AddWithValue("$folderName", (object?)instance.FolderName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$groupId", (object?)instance.GroupId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mcVer", instance.MinecraftVersion);
        cmd.Parameters.AddWithValue("$loaderType", (int)instance.LoaderType);
        cmd.Parameters.AddWithValue("$loaderVer", (object?)instance.LoaderVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$iconPath", (object?)instance.IconPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$isPinned", instance.IsPinned ? 1 : 0);
        cmd.Parameters.AddWithValue("$sortOrder", instance.SortOrder);
        cmd.Parameters.AddWithValue("$syncEnabled", instance.SyncSettingsEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$ramMb", (object?)instance.Overrides.AllocatedRamMb ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$javaPath", (object?)instance.Overrides.JavaExecutablePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$jvmArgs", (object?)instance.Overrides.AdditionalJvmArgs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$width", (object?)instance.Overrides.WindowWidth ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$height", (object?)instance.Overrides.WindowHeight ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$preCmd", (object?)instance.Overrides.PreLaunchCommand ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$postCmd", (object?)instance.Overrides.PostExitCommand ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$playSecs", instance.TotalPlaySeconds);
        cmd.Parameters.AddWithValue("$createdAt", instance.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$lastPlayedAt", instance.LastPlayedAt.HasValue ? instance.LastPlayedAt.Value.ToString("O") : DBNull.Value);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateSortOrdersAsync(IReadOnlyList<(string Id, int SortOrder)> orders, CancellationToken ct = default)
    {
        if (orders.Count == 0)
            return;

        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE instances SET sort_order = $order WHERE id = $id;";
        var pOrder = cmd.Parameters.Add("$order", SqliteType.Integer);
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);

        foreach (var (id, sortOrder) in orders)
        {
            pOrder.Value = sortOrder;
            pId.Value = id;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteInstanceAsync(string id, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM instances WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<InstanceGroup>> GetAllGroupsAsync(CancellationToken ct = default)
    {
        var groups = new List<InstanceGroup>();
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id, name, sort_order, is_collapsed FROM instance_groups ORDER BY sort_order ASC, name ASC;";

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            groups.Add(new InstanceGroup
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                SortOrder = reader.GetInt32(2),
                IsCollapsed = reader.GetInt32(3) != 0
            });
        }

        return groups;
    }

    public async Task UpsertGroupAsync(InstanceGroup group, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);

        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO instance_groups(id, name, sort_order, is_collapsed)
            VALUES ($id, $name, $sortOrder, $isCollapsed)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                sort_order = excluded.sort_order,
                is_collapsed = excluded.is_collapsed;
            """;
        cmd.Parameters.AddWithValue("$id", group.Id);
        cmd.Parameters.AddWithValue("$name", group.Name);
        cmd.Parameters.AddWithValue("$sortOrder", group.SortOrder);
        cmd.Parameters.AddWithValue("$isCollapsed", group.IsCollapsed ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteGroupAsync(string id, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM instance_groups WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static Instance MapInstance(SqliteDataReader reader) =>
        new()
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            GroupId = reader.IsDBNull(2) ? null : reader.GetString(2),
            MinecraftVersion = reader.GetString(3),
            LoaderType = (ModLoaderType)reader.GetInt32(4),
            LoaderVersion = reader.IsDBNull(5) ? null : reader.GetString(5),
            IconPath = reader.IsDBNull(6) ? null : reader.GetString(6),
            IsPinned = reader.GetInt32(7) != 0,
            SyncSettingsEnabled = reader.GetInt32(8) != 0,
            Overrides = new InstanceSettingsOverride
            {
                AllocatedRamMb = reader.IsDBNull(9) ? null : reader.GetInt32(9),
                JavaExecutablePath = reader.IsDBNull(10) ? null : reader.GetString(10),
                AdditionalJvmArgs = reader.IsDBNull(11) ? null : reader.GetString(11),
                WindowWidth = reader.IsDBNull(12) ? null : reader.GetInt32(12),
                WindowHeight = reader.IsDBNull(13) ? null : reader.GetInt32(13),
                PreLaunchCommand = reader.IsDBNull(14) ? null : reader.GetString(14),
                PostExitCommand = reader.IsDBNull(15) ? null : reader.GetString(15)
            },
            TotalPlaySeconds = reader.GetInt64(16),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(17)),
            LastPlayedAt = reader.IsDBNull(18) ? null : DateTimeOffset.Parse(reader.GetString(18)),
            SortOrder = reader.IsDBNull(19) ? 0 : reader.GetInt32(19),
            FolderName = reader.IsDBNull(20) ? null : reader.GetString(20)
        };
}
