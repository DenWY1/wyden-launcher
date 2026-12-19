using System.Security.Cryptography;
using System.Text;
using Wyden.Core.Interfaces;
using Microsoft.Data.Sqlite;

namespace Wyden.Infrastructure.Storage;

public sealed class SqliteLauncherDatabase : ILauncherDatabase
{
    private readonly IPathService _pathService;

    public SqliteLauncherDatabase(IPathService pathService)
    {
        _pathService = pathService;
    }

    public string ConnectionString =>
        new SqliteConnectionStringBuilder
        {
            DataSource = _pathService.DatabaseFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        _pathService.EnsureDirectoriesExist();

        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        const string schemaSql = """
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;

            CREATE TABLE IF NOT EXISTS schema_migrations (
                version INTEGER PRIMARY KEY,
                applied_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS instance_groups (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                sort_order INTEGER NOT NULL DEFAULT 0,
                is_collapsed INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS instances (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                folder_name TEXT NULL,
                group_id TEXT NULL REFERENCES instance_groups(id) ON DELETE SET NULL,
                minecraft_version TEXT NOT NULL,
                loader_type INTEGER NOT NULL,
                loader_version TEXT NULL,
                icon_path TEXT NULL,
                is_pinned INTEGER NOT NULL DEFAULT 0,
                sort_order INTEGER NOT NULL DEFAULT 0,
                sync_settings_enabled INTEGER NOT NULL DEFAULT 0,
                override_ram_mb INTEGER NULL,
                override_java_path TEXT NULL,
                override_jvm_args TEXT NULL,
                override_width INTEGER NULL,
                override_height INTEGER NULL,
                pre_launch_command TEXT NULL,
                post_exit_command TEXT NULL,
                total_play_seconds INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                last_played_at TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_instances_group_id ON instances(group_id);

            CREATE TABLE IF NOT EXISTS installed_mods (
                id TEXT PRIMARY KEY,
                instance_id TEXT NOT NULL REFERENCES instances(id) ON DELETE CASCADE,
                file_name TEXT NOT NULL,
                is_enabled INTEGER NOT NULL DEFAULT 1,
                display_name TEXT NOT NULL,
                version_number TEXT NULL,
                content_type INTEGER NOT NULL DEFAULT 0,
                platform INTEGER NOT NULL DEFAULT 0,
                project_id TEXT NULL,
                version_id TEXT NULL,
                icon_url TEXT NULL,
                sha1 TEXT NULL,
                sha512 TEXT NULL,
                murmur2 INTEGER NULL,
                required_dependencies_json TEXT NULL,
                installed_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_installed_mods_instance_id ON installed_mods(instance_id);

            CREATE TABLE IF NOT EXISTS accounts (
                id TEXT PRIMARY KEY,
                username TEXT NOT NULL,
                uuid TEXT NOT NULL,
                account_type INTEGER NOT NULL,
                auth_server_url TEXT NULL,
                skin_variant INTEGER NOT NULL DEFAULT 0,
                active_skin_id TEXT NULL,
                active_cape_id TEXT NULL,
                encrypted_tokens_base64 TEXT NULL,
                token_expires_at TEXT NULL,
                is_active INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                last_used_at TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS skins (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                file_path TEXT NOT NULL,
                variant INTEGER NOT NULL DEFAULT 0,
                source_url TEXT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS servers (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                address TEXT NOT NULL,
                port INTEGER NOT NULL DEFAULT 25565,
                instance_id TEXT NULL REFERENCES instances(id) ON DELETE SET NULL,
                sort_order INTEGER NOT NULL DEFAULT 0,
                last_motd TEXT NULL,
                last_icon_base64 TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS launch_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                instance_id TEXT NOT NULL REFERENCES instances(id) ON DELETE CASCADE,
                account_id TEXT NULL,
                started_at TEXT NOT NULL,
                ended_at TEXT NULL,
                exit_code INTEGER NULL,
                crashed INTEGER NOT NULL DEFAULT 0,
                crash_summary TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_launch_history_instance_id ON launch_history(instance_id);
            """;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = schemaSql;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await EnsureMigrationVersionAsync(connection, 1, ct).ConfigureAwait(false);
        await ApplyMigration2RemoveDefaultGroupsAsync(connection, ct).ConfigureAwait(false);
        await ApplyMigration3AddInstanceSortOrderAsync(connection, ct).ConfigureAwait(false);
        await ApplyMigration4AddInstanceFolderNameAsync(connection, ct).ConfigureAwait(false);
        await ApplyMigration5AddInstalledModIconAndTypeAsync(connection, ct).ConfigureAwait(false);
        await ApplyMigration6RemoveDefaultSeededServersAsync(connection, ct).ConfigureAwait(false);
        await SeedInitialDataIfEmptyAsync(connection, ct).ConfigureAwait(false);
    }

    private static async Task ApplyMigration6RemoveDefaultSeededServersAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(1) FROM schema_migrations WHERE version = 6;";
        if (Convert.ToInt64(await check.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0)
            return;

        // Удаляем автодобавленные ранее демо-серверы — пользователь добавляет серверы сам.
        await using (var del = connection.CreateCommand())
        {
            del.CommandText = "DELETE FROM servers WHERE id IN ('srv_hypixel', 'srv_cubecraft', 'srv_gomme');";
            await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await EnsureMigrationVersionAsync(connection, 6, ct).ConfigureAwait(false);
    }

    private static async Task ApplyMigration5AddInstalledModIconAndTypeAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(1) FROM schema_migrations WHERE version = 5;";
        if (Convert.ToInt64(await check.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0)
            return;

        var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(installed_mods);";
            await using var reader = await pragma.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                existingCols.Add(reader.GetString(1));
        }

        if (!existingCols.Contains("icon_url"))
        {
            await using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE installed_mods ADD COLUMN icon_url TEXT NULL;";
            await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (!existingCols.Contains("content_type"))
        {
            await using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE installed_mods ADD COLUMN content_type INTEGER NOT NULL DEFAULT 0;";
            await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await EnsureMigrationVersionAsync(connection, 5, ct).ConfigureAwait(false);
    }

    private static async Task ApplyMigration4AddInstanceFolderNameAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(1) FROM schema_migrations WHERE version = 4;";
        if (Convert.ToInt64(await check.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0)
            return;

        var hasColumn = false;
        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(instances);";
            await using var reader = await pragma.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(1), "folder_name", StringComparison.OrdinalIgnoreCase))
                {
                    hasColumn = true;
                    break;
                }
            }
        }

        if (!hasColumn)
        {
            await using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE instances ADD COLUMN folder_name TEXT NULL;";
            await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await EnsureMigrationVersionAsync(connection, 4, ct).ConfigureAwait(false);
    }

    private static async Task ApplyMigration3AddInstanceSortOrderAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(1) FROM schema_migrations WHERE version = 3;";
        if (Convert.ToInt64(await check.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0)
            return;

        // Ensure sort_order column exists on older databases created before migration 3
        var hasColumn = false;
        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(instances);";
            await using var reader = await pragma.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(1), "sort_order", StringComparison.OrdinalIgnoreCase))
                {
                    hasColumn = true;
                    break;
                }
            }
        }

        if (!hasColumn)
        {
            await using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE instances ADD COLUMN sort_order INTEGER NOT NULL DEFAULT 0;";
            await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // Seed sequential initial sort_order matching current visual order
        var ids = new List<string>();
        await using (var selectIds = connection.CreateCommand())
        {
            selectIds.CommandText = "SELECT id FROM instances ORDER BY is_pinned DESC, COALESCE(last_played_at, created_at) DESC;";
            await using var reader = await selectIds.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                ids.Add(reader.GetString(0));
        }

        for (var i = 0; i < ids.Count; i++)
        {
            await using var upd = connection.CreateCommand();
            upd.CommandText = "UPDATE instances SET sort_order = $order WHERE id = $id;";
            upd.Parameters.AddWithValue("$order", i);
            upd.Parameters.AddWithValue("$id", ids[i]);
            await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await EnsureMigrationVersionAsync(connection, 3, ct).ConfigureAwait(false);
    }

    private static async Task ApplyMigration2RemoveDefaultGroupsAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(1) FROM schema_migrations WHERE version = 2;";
        if (Convert.ToInt64(await check.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0)
            return;

        // Удаляем предустановленные тестовые категории «Ванилла» и «Модпаки» — игрок создаёт категории сам.
        await using (var del = connection.CreateCommand())
        {
            del.CommandText = "DELETE FROM instance_groups WHERE name IN ('Ванилла', 'Модпаки');";
            await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await EnsureMigrationVersionAsync(connection, 2, ct).ConfigureAwait(false);
    }

    private static async Task EnsureMigrationVersionAsync(SqliteConnection connection, int version, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO schema_migrations(version, applied_at) VALUES ($v, $ts);";
        cmd.Parameters.AddWithValue("$v", version);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task SeedInitialDataIfEmptyAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var checkAccounts = connection.CreateCommand();
        checkAccounts.CommandText = "SELECT COUNT(1) FROM accounts;";
        var accountCount = Convert.ToInt64(await checkAccounts.ExecuteScalarAsync(ct).ConfigureAwait(false));

        if (accountCount == 0)
        {
            const string defaultName = "Player";
            var offlineUuid = GenerateOfflineUuid(defaultName);
            await using var insertAccount = connection.CreateCommand();
            insertAccount.CommandText = """
                INSERT INTO accounts(id, username, uuid, account_type, skin_variant, is_active, created_at, last_used_at)
                VALUES ($id, $username, $uuid, 0, 0, 1, $now, $now);
                """;
            insertAccount.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            insertAccount.Parameters.AddWithValue("$username", defaultName);
            insertAccount.Parameters.AddWithValue("$uuid", offlineUuid);
            insertAccount.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await insertAccount.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public static string GenerateOfflineUuid(string username)
    {
        var input = Encoding.UTF8.GetBytes($"OfflinePlayer:{username}");
        var hash = MD5.HashData(input);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30); // UUID v3
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // RFC 4122 variant

        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}";
    }
}
