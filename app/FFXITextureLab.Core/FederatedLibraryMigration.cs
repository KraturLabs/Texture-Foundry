using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FFXITextureLab.Core;

internal enum FederatedLibraryMigrationCheckpoint
{
    BeforeBackup,
    AfterBackup,
    BeforeStageCreation,
    DuringCopy,
    DuringValidation,
    AfterValidation,
    ReplacementPrepared,
    AfterReplacement,
}

internal sealed record FederatedLibraryMigrationReport(
    string BackupPath,
    string ManifestPath,
    long OldDatabaseBytes,
    long NewDatabaseBytes,
    long SourceInventoryRows,
    long MigratedInventoryRows,
    long HistoricalInventoryRowsDiscarded,
    int PreservedCatalogBindings,
    int InvalidatedCatalogBindings);

internal static class FederatedLibraryMigration
{
    private const int SourceSchemaVersion = 6;
    private const int DestinationSchemaVersion = 7;
    private const string ManifestFileName = "library.sqlite3.schema6-to-7.json";
    private const string LockFileName = "library.sqlite3.schema6-to-7.lock";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly string[] DirectCopyTables =
    [
        "launcher_connections", "logical_nodes", "logical_membership",
        "logical_location_path_membership", "pack_excluded_paths", "selections",
        "enhanced_objects", "built_dat_variants", "preferred_built_variants",
        "active_built_recipes", "enhancement_queue", "library_settings",
        "legacy_imports", "legacy_checkpoints", "legacy_custom_membership",
        "pack_generations", "pack_membership", "verified_objects", "telemetry",
    ];

    private static readonly HashSet<string> SchemaSixTables = new(
    [
        "schema_info", "locations", "scan_generations", "active_dats",
        "logical_path_membership", "catalog_imports", .. DirectCopyTables,
    ], StringComparer.OrdinalIgnoreCase);

    internal static FederatedLibraryMigrationReport? RecoverAndMigrateIfNeeded(
        string libraryRoot,
        string databasePath,
        Action<FederatedLibraryMigrationCheckpoint>? checkpoint = null)
    {
        Directory.CreateDirectory(libraryRoot);
        var manifestPath = Path.Combine(libraryRoot, ManifestFileName);
        if (NoMigrationOrRecoveryRequired(databasePath, manifestPath, libraryRoot))
        {
            return null;
        }

        var lockPath = Path.Combine(libraryRoot, LockFileName);
        using var migrationLock = new FileStream(
            lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough);

        var manifest = ReadManifest(manifestPath, libraryRoot);
        if (manifest is not null)
        {
            var recovered = RecoverInterrupted(databasePath, manifestPath, manifest, checkpoint);
            if (recovered is not null || ReadSchemaVersion(databasePath) == DestinationSchemaVersion)
            {
                return recovered;
            }
            manifest = ReadManifest(manifestPath, libraryRoot);
        }

        if (!File.Exists(databasePath))
        {
            return null;
        }
        var version = ReadSchemaVersion(databasePath);
        if (version != SourceSchemaVersion)
        {
            return null;
        }

        return Migrate(databasePath, manifestPath, manifest, checkpoint);
    }

    private static bool NoMigrationOrRecoveryRequired(
        string databasePath,
        string manifestPath,
        string libraryRoot)
    {
        if (!File.Exists(databasePath))
        {
            return true;
        }
        if (ReadSchemaVersion(databasePath) != DestinationSchemaVersion)
        {
            return false;
        }

        // A schema-7 file with an unfinished manifest may be between replacement and final
        // validation, so it must still enter the exclusively locked recovery path. Fresh schema-7
        // libraries have no migration manifest; migrated libraries may bypass the lock only after
        // their manifest is durably complete.
        var manifest = ReadManifest(manifestPath, libraryRoot);
        return manifest is null || manifest.State == "complete";
    }

    private static FederatedLibraryMigrationReport? RecoverInterrupted(
        string databasePath,
        string manifestPath,
        MigrationManifest manifest,
        Action<FederatedLibraryMigrationCheckpoint>? checkpoint)
    {
        var liveVersion = ReadSchemaVersion(databasePath);
        if (manifest.State == "complete")
        {
            if (liveVersion != DestinationSchemaVersion)
            {
                throw new InvalidDataException(
                    "The schema-7 migration manifest is complete, but the live database is not schema 7. " +
                    "The retained backup requires explicit recovery review.");
            }
            return null;
        }

        if (liveVersion == DestinationSchemaVersion)
        {
            ValidateSqliteFile(databasePath, DestinationSchemaVersion);
            if (manifest.StagedSha256 is null || !FileHash(databasePath).Equals(manifest.StagedSha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "The interrupted migration found schema 7, but it does not match the validated staged database.");
            }
            WriteManifest(manifestPath, manifest with { State = "complete", CompletedAtUtc = DateTimeOffset.UtcNow });
            return ReportFromManifest(manifest);
        }

        if (liveVersion is null)
        {
            RestoreBackup(databasePath, manifest);
            liveVersion = ReadSchemaVersion(databasePath);
        }
        else if (liveVersion != SourceSchemaVersion)
        {
            RestoreBackup(databasePath, manifest);
            liveVersion = ReadSchemaVersion(databasePath);
        }

        ValidateSqliteFile(databasePath, SourceSchemaVersion);
        if (manifest.State is "validated" or "replacing")
        {
            if (!SourceIsUnchanged(databasePath, manifest))
            {
                return null;
            }
            if (!File.Exists(manifest.StagedPath) || manifest.StagedSha256 is null ||
                !FileHash(manifest.StagedPath).Equals(manifest.StagedSha256, StringComparison.Ordinal))
            {
                RestoreBackup(databasePath, manifest);
                File.Delete(manifest.StagedPath);
                DeleteSidecars(manifest.StagedPath);
                WriteManifest(manifestPath, manifest with
                {
                    State = "backup-complete",
                    SourceSha256 = FileHash(databasePath),
                    StagedSha256 = null,
                });
                return null;
            }
            ValidateSqliteFile(manifest.StagedPath, DestinationSchemaVersion);
            return ReplaceLiveDatabase(databasePath, manifestPath, manifest, checkpoint);
        }

        return null;
    }

    private static FederatedLibraryMigrationReport Migrate(
        string databasePath,
        string manifestPath,
        MigrationManifest? existingManifest,
        Action<FederatedLibraryMigrationCheckpoint>? checkpoint)
    {
        checkpoint?.Invoke(FederatedLibraryMigrationCheckpoint.BeforeBackup);
        MigrationManifest manifest;
        SqliteConnection? sourceLock = null;
        try
        {
            sourceLock = OpenExclusiveSource(databasePath);
            if (existingManifest is not null && existingManifest.State == "backup-complete" &&
                SourceIsUnchanged(databasePath, existingManifest) &&
                File.Exists(existingManifest.BackupPath) &&
                FileHash(existingManifest.BackupPath).Equals(existingManifest.BackupSha256, StringComparison.Ordinal))
            {
                manifest = existingManifest;
            }
            else
            {
                var migrationId = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..8];
                var backupPath = databasePath + ".schema6-backup-" + migrationId;
                var stagedPath = databasePath + ".schema7-stage-" + migrationId;
                var swapBackupPath = databasePath + ".schema6-swap-" + migrationId;
                CreateCoherentBackup(sourceLock, backupPath);
                ValidateSqliteFile(backupPath, SourceSchemaVersion);
                manifest = new MigrationManifest(
                    1, "schema6-to-schema7", "backup-complete", databasePath, backupPath, stagedPath,
                    swapBackupPath, null, FileHash(backupPath), null, DateTimeOffset.UtcNow, null,
                    new FileInfo(databasePath).Length, 0, 0, 0, 0, 0);
                WriteManifest(manifestPath, manifest);
            }

            checkpoint?.Invoke(FederatedLibraryMigrationCheckpoint.AfterBackup);
            checkpoint?.Invoke(FederatedLibraryMigrationCheckpoint.BeforeStageCreation);
            var copy = BuildAndValidateStage(manifest.BackupPath, manifest.StagedPath, checkpoint);
            manifest = manifest with
            {
                State = "validated",
                StagedSha256 = FileHash(manifest.StagedPath),
                SourceInventoryRows = copy.SourceInventoryRows,
                MigratedInventoryRows = copy.MigratedInventoryRows,
                HistoricalInventoryRowsDiscarded = copy.HistoricalInventoryRowsDiscarded,
                PreservedCatalogBindings = copy.PreservedCatalogBindings,
                InvalidatedCatalogBindings = copy.InvalidatedCatalogBindings,
            };
            WriteManifest(manifestPath, manifest);
            checkpoint?.Invoke(FederatedLibraryMigrationCheckpoint.AfterValidation);
        }
        finally
        {
            sourceLock?.Dispose();
        }

        manifest = manifest with { SourceSha256 = FileHash(databasePath) };
        WriteManifest(manifestPath, manifest);

        return ReplaceLiveDatabase(databasePath, manifestPath, manifest, checkpoint);
    }

    private static SqliteConnection OpenExclusiveSource(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 1,
        }.ToString());
        connection.Open();
        Execute(connection, "PRAGMA busy_timeout=1000; PRAGMA foreign_keys=ON; PRAGMA wal_checkpoint(TRUNCATE); PRAGMA locking_mode=EXCLUSIVE;");
        using var command = connection.CreateCommand();
        command.CommandText = "BEGIN EXCLUSIVE; COMMIT;";
        command.ExecuteNonQuery();
        Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;");
        if (ReadSchemaVersion(connection) != SourceSchemaVersion)
        {
            connection.Dispose();
            throw new InvalidDataException("The migration source changed before an exclusive snapshot could be obtained.");
        }
        return connection;
    }

    private static void CreateCoherentBackup(SqliteConnection source, string backupPath)
    {
        using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        backup.Open();
        source.BackupDatabase(backup);
        Execute(backup, "PRAGMA journal_mode=DELETE;");
    }

    private static CopyResult BuildAndValidateStage(
        string backupPath,
        string stagedPath,
        Action<FederatedLibraryMigrationCheckpoint>? checkpoint)
    {
        if (File.Exists(stagedPath))
        {
            File.Delete(stagedPath);
        }
        DeleteSidecars(stagedPath);
        using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = stagedPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString()))
        {
            destination.Open();
            Execute(destination, "PRAGMA foreign_keys=ON;");
            FederatedLibrary.InitializeSchemaV7(destination);
            using var attach = destination.CreateCommand();
            attach.CommandText = "ATTACH DATABASE $source AS source;";
            attach.Parameters.AddWithValue("$source", backupPath);
            attach.ExecuteNonQuery();
            ValidateSourceShape(destination);
            using var transaction = destination.BeginTransaction();

            Execute(destination, """
                INSERT INTO locations(
                  id,display_name,game_root,enabled,table_fingerprint,source_fingerprint,
                  last_reconciled_at_utc,updated_at_utc)
                SELECT l.id,l.display_name,l.game_root,l.enabled,g.table_fingerprint,NULL,
                       g.completed_at_utc,l.updated_at_utc
                FROM source.locations l
                LEFT JOIN source.scan_generations g ON g.id=l.current_generation_id;

                INSERT INTO installation_inventory(
                  location_id,relative_path,file_ids,exists_on_disk,byte_count,mtime_utc_ticks,sha256)
                SELECT d.location_id,d.relative_path,d.file_ids,d.exists_on_disk,
                       d.byte_count,d.mtime_utc_ticks,d.sha256
                FROM source.locations l
                JOIN source.active_dats d
                  ON d.location_id=l.id AND d.generation_id=l.current_generation_id;
                """, transaction);

            foreach (var table in DirectCopyTables)
            {
                CopyWholeTable(destination, table, transaction);
            }
            Execute(destination, """
                INSERT INTO logical_path_membership(node_id,relative_path)
                SELECT u.node_id,u.relative_path
                FROM source.logical_path_membership u
                WHERE NOT EXISTS(
                  SELECT 1 FROM source.logical_location_path_membership s
                  WHERE s.node_id=u.node_id AND s.relative_path=u.relative_path COLLATE NOCASE);
                """, transaction);

            UpdateSourceFingerprints(destination, transaction);
            Execute(destination, """
                INSERT INTO catalog_imports(location_id,source_fingerprint,catalog_path,imported_at_utc)
                SELECT c.location_id,c.source_fingerprint,c.catalog_path,c.imported_at_utc
                FROM source.catalog_imports c
                JOIN locations l ON l.id=c.location_id AND l.source_fingerprint=c.source_fingerprint;
                """, transaction);

            checkpoint?.Invoke(FederatedLibraryMigrationCheckpoint.DuringCopy);
            transaction.Commit();
            checkpoint?.Invoke(FederatedLibraryMigrationCheckpoint.DuringValidation);
            ValidateMigration(destination);
            Execute(destination, "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;");
        }

        DeleteSidecars(stagedPath);
        ValidateSqliteFile(stagedPath, DestinationSchemaVersion);
        using var source = OpenReadOnly(backupPath);
        using var staged = OpenReadOnly(stagedPath);
        var sourceRows = ScalarLong(source, "SELECT COUNT(*) FROM active_dats;");
        var migratedRows = ScalarLong(staged, "SELECT COUNT(*) FROM installation_inventory;");
        var currentRows = ScalarLong(source, """
            SELECT COUNT(*) FROM locations l JOIN active_dats d
              ON d.location_id=l.id AND d.generation_id=l.current_generation_id;
            """);
        var sourceCatalogs = ScalarInt(source, "SELECT COUNT(*) FROM catalog_imports;");
        var preservedCatalogs = ScalarInt(staged, "SELECT COUNT(*) FROM catalog_imports;");
        return new CopyResult(sourceRows, migratedRows, sourceRows - currentRows,
            preservedCatalogs, sourceCatalogs - preservedCatalogs);
    }

    private static void UpdateSourceFingerprints(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var locations = connection.CreateCommand();
        locations.Transaction = transaction;
        locations.CommandText = "SELECT id FROM locations ORDER BY id;";
        var ids = new List<string>();
        using (var reader = locations.ExecuteReader())
        {
            while (reader.Read()) ids.Add(reader.GetString(0));
        }
        foreach (var id in ids)
        {
            using var rows = connection.CreateCommand();
            rows.Transaction = transaction;
            rows.CommandText = """
                SELECT relative_path,sha256 FROM installation_inventory
                WHERE location_id=$location AND exists_on_disk=1 AND sha256 IS NOT NULL
                ORDER BY relative_path COLLATE NOCASE;
                """;
            rows.Parameters.AddWithValue("$location", id);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.ASCII.GetBytes("texture-foundry-catalog-discovery-v3"));
            hash.AppendData([0]);
            using (var reader = rows.ExecuteReader())
            {
                while (reader.Read())
                {
                    hash.AppendData(Encoding.UTF8.GetBytes(
                        DatCatalog.NormalizeRelativePath(reader.GetString(0)).ToUpperInvariant()));
                    hash.AppendData([0]);
                    hash.AppendData(Encoding.ASCII.GetBytes(reader.GetString(1).ToLowerInvariant()));
                    hash.AppendData([0x0A]);
                }
            }
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE locations SET source_fingerprint=$fingerprint WHERE id=$id;";
            update.Parameters.AddWithValue("$fingerprint", Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }
    }

    private static void ValidateMigration(SqliteConnection connection)
    {
        AssertSingleValue(connection, "PRAGMA integrity_check;", "ok", "SQLite integrity_check");
        if (ScalarLong(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;") != 0)
        {
            throw new InvalidDataException("The staged schema-7 database failed PRAGMA foreign_key_check.");
        }
        if (ReadSchemaVersion(connection) != DestinationSchemaVersion)
        {
            throw new InvalidDataException("The staged database does not identify as schema 7.");
        }

        AssertEquivalent(connection, "locations",
            "id,display_name,game_root,enabled,updated_at_utc",
            "source.locations", "id,display_name,game_root,enabled,updated_at_utc");
        AssertEquivalent(connection, "locations", "id,table_fingerprint,last_reconciled_at_utc",
            "(SELECT l.id,g.table_fingerprint,g.completed_at_utc AS last_reconciled_at_utc " +
            "FROM source.locations l LEFT JOIN source.scan_generations g " +
            "ON g.id=l.current_generation_id AND g.location_id=l.id)",
            "id,table_fingerprint,last_reconciled_at_utc");
        AssertEquivalent(connection, "installation_inventory",
            "location_id,relative_path,file_ids,exists_on_disk,byte_count,mtime_utc_ticks,sha256",
            "(SELECT d.location_id,d.relative_path,d.file_ids,d.exists_on_disk,d.byte_count,d.mtime_utc_ticks,d.sha256 " +
            "FROM source.locations l JOIN source.active_dats d ON d.location_id=l.id AND d.generation_id=l.current_generation_id)",
            "location_id,relative_path,file_ids,exists_on_disk,byte_count,mtime_utc_ticks,sha256");
        foreach (var table in DirectCopyTables)
        {
            var columns = ColumnList(connection, table);
            AssertEquivalent(connection, table, columns, "source." + table, columns);
        }
        AssertEquivalent(connection, "logical_path_membership", "node_id,relative_path",
            "(SELECT u.node_id,u.relative_path FROM source.logical_path_membership u WHERE NOT EXISTS(" +
            "SELECT 1 FROM source.logical_location_path_membership s WHERE s.node_id=u.node_id " +
            "AND s.relative_path=u.relative_path COLLATE NOCASE))", "node_id,relative_path");
        AssertEquivalent(connection, "catalog_imports",
            "location_id,source_fingerprint,catalog_path,imported_at_utc",
            "(SELECT c.location_id,c.source_fingerprint,c.catalog_path,c.imported_at_utc " +
            "FROM source.catalog_imports c JOIN locations l ON l.id=c.location_id " +
            "AND l.source_fingerprint=c.source_fingerprint)",
            "location_id,source_fingerprint,catalog_path,imported_at_utc");

        // Product-level parity checks cover the user-visible aggregates that depend on several tables.
        AssertScalarEqual(connection,
            "SELECT COUNT(*) FROM selections WHERE selected=1;",
            "SELECT COUNT(*) FROM source.selections WHERE selected=1;", "selected logical nodes");
        AssertScalarEqual(connection,
            "SELECT COUNT(DISTINCT i.sha256) FROM installation_inventory i JOIN built_dat_variants b ON b.source_dat_sha256=i.sha256 WHERE i.exists_on_disk=1;",
            "SELECT COUNT(DISTINCT d.sha256) FROM source.locations l JOIN source.active_dats d ON d.location_id=l.id AND d.generation_id=l.current_generation_id JOIN source.built_dat_variants b ON b.source_dat_sha256=d.sha256 WHERE d.exists_on_disk=1;",
            "compatible saved textures");
        AssertScalarEqual(connection, "SELECT COUNT(*) FROM enhancement_queue;",
            "SELECT COUNT(*) FROM source.enhancement_queue;", "queue ownership");
        AssertScalarEqual(connection, "SELECT COUNT(*) FROM launcher_connections WHERE enabled=1;",
            "SELECT COUNT(*) FROM source.launcher_connections WHERE enabled=1;", "enabled launchers");
        AssertScalarEqual(connection, "SELECT COUNT(*) FROM pack_generations WHERE status IN ('current','previous','promoted');",
            "SELECT COUNT(*) FROM source.pack_generations WHERE status IN ('current','previous','promoted');", "pack view state");
    }

    private static FederatedLibraryMigrationReport ReplaceLiveDatabase(
        string databasePath,
        string manifestPath,
        MigrationManifest manifest,
        Action<FederatedLibraryMigrationCheckpoint>? checkpoint)
    {
        ValidateSqliteFile(manifest.StagedPath, DestinationSchemaVersion);
        manifest = manifest with { State = "replacing" };
        WriteManifest(manifestPath, manifest);
        checkpoint?.Invoke(FederatedLibraryMigrationCheckpoint.ReplacementPrepared);

        if (!SourceIsUnchanged(databasePath, manifest))
        {
            throw new InvalidDataException(
                "The schema-6 source changed after its coherent snapshot was validated. It remains authoritative and will be migrated from a new snapshot.");
        }
        DeleteSidecars(databasePath);
        File.Replace(manifest.StagedPath, databasePath, manifest.SwapBackupPath, ignoreMetadataErrors: true);
        checkpoint?.Invoke(FederatedLibraryMigrationCheckpoint.AfterReplacement);
        ValidateSqliteFile(databasePath, DestinationSchemaVersion);
        if (manifest.StagedSha256 is null || !FileHash(databasePath).Equals(manifest.StagedSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The replaced schema-7 database does not match the validated staged database.");
        }
        manifest = manifest with { State = "complete", CompletedAtUtc = DateTimeOffset.UtcNow };
        WriteManifest(manifestPath, manifest);
        return ReportFromManifest(manifest);
    }

    private static void RestoreBackup(string databasePath, MigrationManifest manifest)
    {
        if (!File.Exists(manifest.BackupPath) ||
            !FileHash(manifest.BackupPath).Equals(manifest.BackupSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The interrupted migration's coherent schema-6 backup is missing or changed.");
        }
        ValidateSqliteFile(manifest.BackupPath, SourceSchemaVersion);
        var restore = databasePath + ".restore-" + Guid.NewGuid().ToString("N");
        File.Copy(manifest.BackupPath, restore, overwrite: false);
        DeleteSidecars(databasePath);
        if (File.Exists(databasePath))
        {
            File.Replace(restore, databasePath, null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(restore, databasePath);
        }
    }

    private static void ValidateSqliteFile(string path, int expectedVersion)
    {
        using var connection = OpenReadOnly(path);
        AssertSingleValue(connection, "PRAGMA integrity_check;", "ok", "SQLite integrity_check");
        if (ScalarLong(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;") != 0)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} failed PRAGMA foreign_key_check.");
        }
        if (ReadSchemaVersion(connection) != expectedVersion)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} is not schema {expectedVersion}.");
        }
    }

    private static void CopyWholeTable(SqliteConnection connection, string table, SqliteTransaction transaction)
    {
        var destinationNames = ColumnNames(connection, table);
        var sourceNames = ColumnNames(connection, "source." + table);
        if (!destinationNames.ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(sourceNames))
        {
            throw new InvalidDataException($"Schema-6 table {table} does not match the durable schema-7 shape.");
        }
        var columns = string.Join(',', destinationNames.Select(QuoteIdentifier));
        Execute(connection, $"INSERT INTO {table}({columns}) SELECT {columns} FROM source.{table};", transaction);
    }

    private static void ValidateSourceShape(SqliteConnection connection)
    {
        if (ReadSchemaVersion(connection, "source") != SourceSchemaVersion)
        {
            throw new InvalidDataException("The attached migration backup is not schema 6.");
        }
        using var tables = connection.CreateCommand();
        tables.CommandText = "SELECT name FROM source.sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';";
        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = tables.ExecuteReader())
        {
            while (reader.Read()) actual.Add(reader.GetString(0));
        }
        var unknown = actual.Where(name => !SchemaSixTables.Contains(name)).OrderBy(name => name).ToArray();
        var missing = SchemaSixTables.Where(name => !actual.Contains(name)).OrderBy(name => name).ToArray();
        if (unknown.Length != 0 || missing.Length != 0)
        {
            throw new InvalidDataException(
                $"Schema-6 durable table inventory is not recognized. Missing: {string.Join(", ", missing)}; " +
                $"unclassified: {string.Join(", ", unknown)}.");
        }
        if (ScalarLong(connection, """
            SELECT COUNT(*) FROM source.locations l
            WHERE l.current_generation_id IS NOT NULL AND NOT EXISTS(
              SELECT 1 FROM source.scan_generations g
              WHERE g.id=l.current_generation_id AND g.location_id=l.id AND g.status='complete');
            """) != 0)
        {
            throw new InvalidDataException(
                "A schema-6 installation points to a missing, foreign, or incomplete current inventory generation.");
        }
    }

    private static string ColumnList(SqliteConnection connection, string table)
        => string.Join(',', ColumnNames(connection, table).Select(QuoteIdentifier));

    private static IReadOnlyList<string> ColumnNames(SqliteConnection connection, string table)
    {
        var schema = "main";
        var name = table;
        var dot = table.IndexOf('.');
        if (dot >= 0)
        {
            schema = table[..dot];
            name = table[(dot + 1)..];
        }
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {schema}.table_info('{name.Replace("'", "''", StringComparison.Ordinal)}');";
        using var reader = command.ExecuteReader();
        var columns = new List<string>();
        while (reader.Read()) columns.Add(reader.GetString(1));
        if (columns.Count == 0) throw new InvalidDataException($"Required migration table {table} is missing.");
        return columns;
    }

    private static string QuoteIdentifier(string value) =>
        '"' + value.Replace("\"", "\"\"", StringComparison.Ordinal) + '"';

    private static void AssertEquivalent(
        SqliteConnection connection, string leftTable, string leftColumns, string rightTable, string rightColumns)
    {
        var leftCount = ScalarLong(connection, $"SELECT COUNT(*) FROM {leftTable};");
        var rightCount = ScalarLong(connection, $"SELECT COUNT(*) FROM {rightTable};");
        if (leftCount != rightCount ||
            ScalarLong(connection, $"SELECT COUNT(*) FROM (SELECT {leftColumns} FROM {leftTable} EXCEPT SELECT {rightColumns} FROM {rightTable});") != 0 ||
            ScalarLong(connection, $"SELECT COUNT(*) FROM (SELECT {rightColumns} FROM {rightTable} EXCEPT SELECT {leftColumns} FROM {leftTable});") != 0)
        {
            throw new InvalidDataException($"Migration parity failed for {leftTable}.");
        }
    }

    private static void AssertScalarEqual(SqliteConnection connection, string leftSql, string rightSql, string label)
    {
        if (ScalarLong(connection, leftSql) != ScalarLong(connection, rightSql))
        {
            throw new InvalidDataException($"Product-level migration parity failed for {label}.");
        }
    }

    private static void AssertSingleValue(SqliteConnection connection, string sql, string expected, string label)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var actual = Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"{label} failed: {actual ?? "no result"}.");
        }
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static int? ReadSchemaVersion(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var connection = OpenReadOnly(path);
            return ReadSchemaVersion(connection);
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static int? ReadSchemaVersion(SqliteConnection connection, string schema = "main")
    {
        using var table = connection.CreateCommand();
        table.CommandText = $"SELECT 1 FROM {schema}.sqlite_master WHERE type='table' AND name='schema_info';";
        if (table.ExecuteScalar() is null) return null;
        using var version = connection.CreateCommand();
        version.CommandText = $"SELECT version FROM {schema}.schema_info LIMIT 1;";
        return Convert.ToInt32(version.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long ScalarLong(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static int ScalarInt(SqliteConnection connection, string sql) => checked((int)ScalarLong(connection, sql));

    private static string FileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool SourceIsUnchanged(string databasePath, MigrationManifest manifest) =>
        manifest.SourceSha256 is not null &&
        File.Exists(databasePath) &&
        !File.Exists(databasePath + "-wal") &&
        !File.Exists(databasePath + "-shm") &&
        FileHash(databasePath).Equals(manifest.SourceSha256, StringComparison.Ordinal);

    private static void DeleteSidecars(string databasePath)
    {
        File.Delete(databasePath + "-wal");
        File.Delete(databasePath + "-shm");
    }

    private static MigrationManifest? ReadManifest(string path, string libraryRoot)
    {
        if (!File.Exists(path)) return null;
        var manifest = JsonSerializer.Deserialize<MigrationManifest>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidDataException("The schema migration manifest is empty.");
        foreach (var file in new[] { manifest.LivePath, manifest.BackupPath, manifest.StagedPath, manifest.SwapBackupPath })
        {
            if (!Path.GetDirectoryName(Path.GetFullPath(file))!.Equals(
                    Path.GetFullPath(libraryRoot), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The schema migration manifest names a file outside the library root.");
            }
        }
        if (manifest.FormatVersion != 1 || manifest.Kind != "schema6-to-schema7")
        {
            throw new InvalidDataException("The schema migration manifest format is not supported.");
        }
        return manifest;
    }

    private static void WriteManifest(string path, MigrationManifest manifest)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(
                   temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(stream, manifest, JsonOptions);
            stream.Write(Encoding.UTF8.GetBytes(Environment.NewLine));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private static FederatedLibraryMigrationReport ReportFromManifest(MigrationManifest manifest) => new(
        manifest.BackupPath, Path.Combine(Path.GetDirectoryName(manifest.LivePath)!, ManifestFileName),
        manifest.OldDatabaseBytes, new FileInfo(manifest.LivePath).Length,
        manifest.SourceInventoryRows, manifest.MigratedInventoryRows,
        manifest.HistoricalInventoryRowsDiscarded, manifest.PreservedCatalogBindings,
        manifest.InvalidatedCatalogBindings);

    private sealed record CopyResult(
        long SourceInventoryRows, long MigratedInventoryRows, long HistoricalInventoryRowsDiscarded,
        int PreservedCatalogBindings, int InvalidatedCatalogBindings);

    private sealed record MigrationManifest(
        int FormatVersion,
        string Kind,
        string State,
        string LivePath,
        string BackupPath,
        string StagedPath,
        string SwapBackupPath,
        string? SourceSha256,
        string BackupSha256,
        string? StagedSha256,
        DateTimeOffset StartedAtUtc,
        DateTimeOffset? CompletedAtUtc,
        long OldDatabaseBytes,
        long SourceInventoryRows,
        long MigratedInventoryRows,
        long HistoricalInventoryRowsDiscarded,
        int PreservedCatalogBindings,
        int InvalidatedCatalogBindings);
}
