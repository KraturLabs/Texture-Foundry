using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FFXITextureLab.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class FederatedLibraryMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tf-schema-migration-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void SchemaSixMigratesCurrentInventoryAndEveryDurableTableSideBySide()
    {
        var libraryRoot = CreateSchemaSixFixture("complete");
        var databasePath = Path.Combine(libraryRoot, "library.sqlite3");

        var report = FederatedLibraryMigration.RecoverAndMigrateIfNeeded(libraryRoot, databasePath);

        Assert.NotNull(report);
        Assert.Equal(8, report.SourceInventoryRows);
        Assert.Equal(5, report.MigratedInventoryRows);
        Assert.Equal(3, report.HistoricalInventoryRowsDiscarded);
        Assert.Equal(1, report.PreservedCatalogBindings);
        Assert.Equal(1, report.InvalidatedCatalogBindings);
        Assert.True(File.Exists(report.BackupPath));
        Assert.True(File.Exists(report.ManifestPath));
        Assert.False(File.Exists(databasePath + "-wal"));
        Assert.False(File.Exists(databasePath + "-shm"));

        using var connection = Open(databasePath);
        Assert.Equal(7, ScalarLong(connection, "SELECT version FROM schema_info;"));
        Assert.Equal(0, ScalarLong(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('active_dats','scan_generations');"));
        Assert.Equal(5, ScalarLong(connection, "SELECT COUNT(*) FROM installation_inventory;"));
        Assert.Equal(0, ScalarLong(connection, "SELECT COUNT(*) FROM installation_inventory WHERE relative_path LIKE 'OLD/%';"));
        Assert.Equal("10,11", ScalarString(connection, "SELECT file_ids FROM installation_inventory WHERE location_id='loc-a' AND relative_path='ROM/1/1.DAT';"));
        Assert.Equal(0, ScalarLong(connection, "SELECT exists_on_disk FROM installation_inventory WHERE location_id='loc-a' AND relative_path='ROM/1/2.DAT';"));
        Assert.Equal(1, ScalarLong(connection, "SELECT COUNT(*) FROM catalog_imports WHERE location_id='loc-a';"));
        Assert.Equal(0, ScalarLong(connection, "SELECT COUNT(*) FROM catalog_imports WHERE location_id='loc-b';"));
        Assert.Equal(1, ScalarLong(connection, "SELECT COUNT(*) FROM logical_location_path_membership;"));
        Assert.Equal(1, ScalarLong(connection, "SELECT COUNT(*) FROM logical_path_membership WHERE node_id='node-unscoped';"));
        Assert.Equal(0, ScalarLong(connection, "SELECT COUNT(*) FROM logical_path_membership WHERE node_id='node-scoped';"));

        foreach (var table in DurableTables)
        {
            Assert.True(ScalarLong(connection, $"SELECT COUNT(*) FROM {table};") > 0, table);
        }
        Assert.Equal("queued", ScalarString(connection, "SELECT state FROM enhancement_queue;"));
        Assert.Equal("previous", ScalarString(connection, "SELECT status FROM pack_generations WHERE id='pack-previous';"));
        Assert.Equal("complete", JsonDocument.Parse(File.ReadAllText(report.ManifestPath)).RootElement.GetProperty("State").GetString());

        using var migratedLibrary = new FederatedLibrary(libraryRoot);
        Assert.Equal(1, migratedLibrary.LogicalPathCountForNodes(["node-scoped"]));
        Assert.Equal(1, migratedLibrary.SelectionSummary().SelectedPathCount);
    }

    [Fact]
    public void CompletedSchemaSevenLibraryOpensDoNotAcquireMigrationLock()
    {
        var libraryRoot = CreateSchemaSixFixture("completed-schema-seven-lock");
        var databasePath = Path.Combine(libraryRoot, "library.sqlite3");
        var report = FederatedLibraryMigration.RecoverAndMigrateIfNeeded(libraryRoot, databasePath);
        Assert.NotNull(report);

        var lockPath = Path.Combine(libraryRoot, "library.sqlite3.schema6-to-7.lock");
        using var heldMigrationLock = new FileStream(
            lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        using var first = new FederatedLibrary(libraryRoot);
        using var second = new FederatedLibrary(libraryRoot);
        Assert.Equal(2, first.Locations().Count);
        Assert.Equal(2, second.Locations().Count);
        var firstSelection = first.SelectionSummary();
        var secondSelection = second.SelectionSummary();
        Assert.Equal(firstSelection.SelectedNodeCount, secondSelection.SelectedNodeCount);
        Assert.Equal(firstSelection.SelectedPathCount, secondSelection.SelectedPathCount);
        Assert.Equal(firstSelection.RecipeId, secondSelection.RecipeId);
    }

    [Fact]
    public void SchemaSixMigrationStillRequiresAndReleasesExclusiveMigrationLock()
    {
        var libraryRoot = CreateSchemaSixFixture("exclusive-schema-six-lock");
        var databasePath = Path.Combine(libraryRoot, "library.sqlite3");
        var lockPath = Path.Combine(libraryRoot, "library.sqlite3.schema6-to-7.lock");

        using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() =>
                FederatedLibraryMigration.RecoverAndMigrateIfNeeded(libraryRoot, databasePath));
            Assert.Equal(6, ReadVersion(databasePath));
        }

        Assert.NotNull(FederatedLibraryMigration.RecoverAndMigrateIfNeeded(libraryRoot, databasePath));
        Assert.Equal(7, ReadVersion(databasePath));
        using var releasedProbe = new FileStream(
            lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void InterruptedSchemaSevenReplacementDoesNotBypassMigrationLock()
    {
        var libraryRoot = CreateSchemaSixFixture("interrupted-schema-seven-lock");
        var databasePath = Path.Combine(libraryRoot, "library.sqlite3");
        var lockPath = Path.Combine(libraryRoot, "library.sqlite3.schema6-to-7.lock");
        Assert.Throws<SimulatedInterruption>(() =>
            FederatedLibraryMigration.RecoverAndMigrateIfNeeded(libraryRoot, databasePath, point =>
            {
                if (point == FederatedLibraryMigrationCheckpoint.AfterReplacement)
                {
                    throw new SimulatedInterruption();
                }
            }));
        Assert.Equal(7, ReadVersion(databasePath));

        using var heldMigrationLock = new FileStream(
            lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => new FederatedLibrary(libraryRoot));
    }

    public static TheoryData<int> FailureBoundaries => new()
    {
        (int)FederatedLibraryMigrationCheckpoint.BeforeBackup,
        (int)FederatedLibraryMigrationCheckpoint.AfterBackup,
        (int)FederatedLibraryMigrationCheckpoint.BeforeStageCreation,
        (int)FederatedLibraryMigrationCheckpoint.DuringCopy,
        (int)FederatedLibraryMigrationCheckpoint.DuringValidation,
        (int)FederatedLibraryMigrationCheckpoint.AfterValidation,
        (int)FederatedLibraryMigrationCheckpoint.ReplacementPrepared,
        (int)FederatedLibraryMigrationCheckpoint.AfterReplacement,
    };

    [Theory]
    [MemberData(nameof(FailureBoundaries))]
    public void EveryInterruptedBoundaryReopensToOneCoherentDatabase(int failurePointValue)
    {
        var failurePoint = (FederatedLibraryMigrationCheckpoint)failurePointValue;
        var libraryRoot = CreateSchemaSixFixture("failure-" + failurePoint);
        var databasePath = Path.Combine(libraryRoot, "library.sqlite3");

        Assert.Throws<SimulatedInterruption>(() =>
            FederatedLibraryMigration.RecoverAndMigrateIfNeeded(libraryRoot, databasePath, point =>
            {
                if (point == failurePoint) throw new SimulatedInterruption();
            }));

        var interruptedVersion = ReadVersion(databasePath);
        Assert.Contains(interruptedVersion, new[] { 6L, 7L });
        AssertIntegrity(databasePath);

        using var reopened = new FederatedLibrary(libraryRoot);
        Assert.Equal(2, reopened.Locations().Count);
        using var verified = Open(databasePath);
        Assert.Equal(5, ScalarLong(verified, "SELECT COUNT(*) FROM installation_inventory;"));
        Assert.Equal(7, ReadVersion(databasePath));
        AssertIntegrity(databasePath);
    }

    [Fact]
    public void SchemaSixBackupIncludesCommittedWalState()
    {
        var libraryRoot = CreateSchemaSixFixture("wal");
        var databasePath = Path.Combine(libraryRoot, "library.sqlite3");
        using (var writer = Open(databasePath))
        {
            Execute(writer, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; UPDATE library_settings SET value='wal-value' WHERE key='gpu_workload_mode';");
        }

        FederatedLibraryMigration.RecoverAndMigrateIfNeeded(libraryRoot, databasePath);

        using var migrated = Open(databasePath);
        Assert.Equal("wal-value", ScalarString(migrated, "SELECT value FROM library_settings WHERE key='gpu_workload_mode';"));
    }

    [Fact]
    public void UnclassifiedSchemaSixTableFailsClosedWithoutReplacingSource()
    {
        var libraryRoot = CreateSchemaSixFixture("unknown-table");
        var databasePath = Path.Combine(libraryRoot, "library.sqlite3");
        using (var connection = Open(databasePath)) Execute(connection, "CREATE TABLE unclassified_product_state(id TEXT PRIMARY KEY,value TEXT NOT NULL);");

        var error = Assert.Throws<InvalidDataException>(() =>
            FederatedLibraryMigration.RecoverAndMigrateIfNeeded(libraryRoot, databasePath));

        Assert.Contains("unclassified_product_state", error.Message);
        Assert.Equal(6, ReadVersion(databasePath));
        AssertIntegrity(databasePath);
    }

    [Fact]
    public void SourceWriteBeforeReplacementCancelsStageAndNextStartupMigratesNewState()
    {
        var libraryRoot = CreateSchemaSixFixture("source-race");
        var databasePath = Path.Combine(libraryRoot, "library.sqlite3");
        var error = Assert.Throws<InvalidDataException>(() =>
            FederatedLibraryMigration.RecoverAndMigrateIfNeeded(libraryRoot, databasePath, point =>
            {
                if (point != FederatedLibraryMigrationCheckpoint.ReplacementPrepared) return;
                using var writer = Open(databasePath);
                Execute(writer, "UPDATE library_settings SET value='newer-state' WHERE key='gpu_workload_mode';");
            }));
        Assert.Contains("source changed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(6, ReadVersion(databasePath));

        using var reopened = new FederatedLibrary(libraryRoot);
        using var migrated = Open(databasePath);
        Assert.Equal(7, ReadVersion(databasePath));
        Assert.Equal("newer-state", ScalarString(migrated, "SELECT value FROM library_settings WHERE key='gpu_workload_mode';"));
    }

    [Fact]
    public async Task MigratedDatabaseCompletesNormalMultiInstallationLifecycleWithoutHistoryReturning()
    {
        var libraryRoot = CreateSchemaSixFixture("full-lifecycle");
        var databasePath = Path.Combine(libraryRoot, "library.sqlite3");
        var firstGame = CreateGame("lifecycle-first", 1);
        var secondGame = CreateGame("lifecycle-second", 2);
        var movedSecondGame = CreateGame("lifecycle-second-moved", 3);
        var thirdGame = CreateGame("lifecycle-third", 4);
        using (var source = Open(databasePath))
        {
            using var roots = source.CreateCommand();
            roots.CommandText = "UPDATE locations SET game_root=CASE id WHEN 'loc-a' THEN $first ELSE $second END;";
            roots.Parameters.AddWithValue("$first", firstGame);
            roots.Parameters.AddWithValue("$second", secondGame);
            roots.ExecuteNonQuery();
            for (var index = 0; index < 100; index++)
            {
                Execute(source, $"""
                    INSERT INTO scan_generations(id,location_id,status,table_fingerprint,started_at_utc,completed_at_utc,active_path_count)
                    VALUES('history-{index}','loc-a','complete','old-{index}','2025-01-01T00:00:00Z','2025-01-01T00:00:01Z',1);
                    INSERT INTO active_dats(generation_id,location_id,relative_path,source_path,file_ids,exists_on_disk,byte_count,mtime_utc_ticks,sha256)
                    VALUES('history-{index}','loc-a','HISTORY/{index}.DAT','missing','{index}',0,NULL,NULL,NULL);
                    """);
            }
        }

        var migration = FederatedLibraryMigration.RecoverAndMigrateIfNeeded(libraryRoot, databasePath);
        Assert.NotNull(migration);
        Assert.Equal(103, migration.HistoricalInventoryRowsDiscarded);
        string thirdId;
        using (var library = new FederatedLibrary(libraryRoot))
        {
            var first = await library.ReconcileInstallationForTestAsync(
                new InstallationReconciliationTarget("loc-a", "Alpha", firstGame));
            var second = await library.ReconcileInstallationForTestAsync(
                new InstallationReconciliationTarget("loc-b", "Beta", secondGame));
            var unchangedFirst = await library.ReconcileInstallationForTestAsync(
                new InstallationReconciliationTarget("loc-a", "Alpha", firstGame));
            var unchangedSecond = await library.ReconcileInstallationForTestAsync(
                new InstallationReconciliationTarget("loc-b", "Beta", secondGame));
            Assert.Equal(0, unchangedFirst.HashedFileCount);
            Assert.Equal(0, unchangedSecond.HashedFileCount);

            var secondBeforeFirstChange = library.Locations().Single(item => item.Id == "loc-b");
            File.AppendAllText(Path.Combine(firstGame, "ROM", "0", "1.DAT"), "changed");
            var changed = await library.ReconcileInstallationForTestAsync(
                new InstallationReconciliationTarget("loc-a", "Alpha", firstGame));
            Assert.Equal(1, changed.HashedFileCount);
            Assert.Equal(secondBeforeFirstChange, library.Locations().Single(item => item.Id == "loc-b"));

            thirdId = (await library.ReconcileInstallationForTestAsync(
                new InstallationReconciliationTarget(null, "Gamma", thirdGame))).LocationId;
            await library.ReconcileInstallationForTestAsync(
                new InstallationReconciliationTarget("loc-b", "Beta", movedSecondGame));
            var removal = library.RemoveLocation(first.LocationId);
            Assert.Equal(4, removal.InventoryRows);
            Assert.Equal(2, library.Locations().Count);
        }

        using (var reopened = new FederatedLibrary(libraryRoot))
        {
            var second = await reopened.ReconcileInstallationForTestAsync(
                new InstallationReconciliationTarget("loc-b", "Beta", movedSecondGame));
            var third = await reopened.ReconcileInstallationForTestAsync(
                new InstallationReconciliationTarget(thirdId, "Gamma", thirdGame));
            Assert.Equal(0, second.HashedFileCount);
            Assert.Equal(0, third.HashedFileCount);
            Assert.Equal(8, reopened.Locations().Sum(location =>
                reopened.ActiveDatPage(location.Id, 0, 100).Count));
        }

        using var verified = Open(databasePath);
        Assert.Equal(0, ScalarLong(verified,
            "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('scan_generations','active_dats');"));
        Assert.Equal(1, ScalarLong(verified, "SELECT COUNT(*) FROM enhanced_objects;"));
        Assert.Equal(1, ScalarLong(verified, "SELECT COUNT(*) FROM built_dat_variants;"));
        Assert.Equal(1, ScalarLong(verified, "SELECT COUNT(*) FROM preferred_built_variants;"));
        Assert.Equal(1, ScalarLong(verified, "SELECT COUNT(*) FROM active_built_recipes;"));
        Assert.Equal(2, ScalarLong(verified, "SELECT COUNT(*) FROM pack_generations;"));
        Assert.Equal(2, ScalarLong(verified, "SELECT COUNT(*) FROM catalog_imports;"));
        Assert.Equal(2, ScalarLong(verified, "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership;"));
        AssertIntegrity(databasePath);
    }

    private string CreateSchemaSixFixture(string name)
    {
        var libraryRoot = Path.Combine(_root, name);
        Directory.CreateDirectory(libraryRoot);
        using (new FederatedLibrary(libraryRoot)) { }
        var databasePath = Path.Combine(libraryRoot, "library.sqlite3");
        using var connection = Open(databasePath);
        Execute(connection, """
            PRAGMA foreign_keys=OFF;
            ALTER TABLE locations ADD COLUMN current_generation_id TEXT NULL;
            CREATE TABLE scan_generations(
              id TEXT PRIMARY KEY, location_id TEXT NOT NULL REFERENCES locations(id),
              status TEXT NOT NULL, table_fingerprint TEXT NOT NULL, started_at_utc TEXT NOT NULL,
              completed_at_utc TEXT NULL, active_path_count INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE active_dats(
              generation_id TEXT NOT NULL REFERENCES scan_generations(id) ON DELETE CASCADE,
              location_id TEXT NOT NULL REFERENCES locations(id), relative_path TEXT NOT NULL COLLATE NOCASE,
              source_path TEXT NOT NULL, file_ids TEXT NOT NULL, exists_on_disk INTEGER NOT NULL,
              byte_count INTEGER NULL, mtime_utc_ticks INTEGER NULL, sha256 TEXT NULL,
              PRIMARY KEY(generation_id,relative_path));
            DROP TABLE installation_inventory;
            DROP TABLE active_built_recipes;
            CREATE TABLE active_built_recipes(
              source_dat_sha256 TEXT PRIMARY KEY, recipe_id TEXT NOT NULL,
              variant_key TEXT NOT NULL REFERENCES built_dat_variants(variant_key),
              policy_mode TEXT NOT NULL DEFAULT 'default');
            DROP TABLE enhancement_queue;
            CREATE TABLE enhancement_queue(
              source_dat_sha256 TEXT NOT NULL, recipe_id TEXT NOT NULL,
              relative_path TEXT NOT NULL COLLATE NOCASE, location_id TEXT NOT NULL REFERENCES locations(id),
              source_path TEXT NOT NULL, state TEXT NOT NULL, error TEXT NULL,
              scan_policy_json TEXT NULL, scan_policy_sha256 TEXT NULL, updated_at_utc TEXT NOT NULL,
              policy_mode TEXT NOT NULL DEFAULT 'default',
              PRIMARY KEY(source_dat_sha256,recipe_id));
            UPDATE schema_info SET version=6;
            INSERT INTO locations(id,display_name,game_root,enabled,current_generation_id,updated_at_utc) VALUES
              ('loc-a','Alpha','C:\Games\Alpha',1,'gen-a-current','2026-09-01T00:00:00Z'),
              ('loc-b','Beta','D:\Games\Beta',0,'gen-b-current','2026-09-02T00:00:00Z');
            INSERT INTO scan_generations(id,location_id,status,table_fingerprint,started_at_utc,completed_at_utc,active_path_count) VALUES
              ('gen-a-old','loc-a','complete','table-a-old','2026-08-01T00:00:00Z','2026-08-01T00:01:00Z',2),
              ('gen-a-current','loc-a','complete','table-a','2026-09-01T00:00:00Z','2026-09-01T00:01:00Z',3),
              ('gen-b-old','loc-b','complete','table-b-old','2026-08-02T00:00:00Z','2026-08-02T00:01:00Z',1),
              ('gen-b-current','loc-b','complete','table-b','2026-09-02T00:00:00Z','2026-09-02T00:01:00Z',2);
            """);
        InsertDat(connection, "gen-a-old", "loc-a", "OLD/A.DAT", "C:\\Games\\Alpha\\OLD\\A.DAT", "1", true, 9, 90, Hash('9'));
        InsertDat(connection, "gen-a-old", "loc-a", "OLD/B.DAT", "C:\\Games\\Alpha\\OLD\\B.DAT", "2", true, 8, 80, Hash('8'));
        InsertDat(connection, "gen-a-current", "loc-a", "ROM/1/1.DAT", "C:\\Games\\Alpha\\ROM\\1\\1.DAT", "10,11", true, 100, 1000, Hash('a'));
        InsertDat(connection, "gen-a-current", "loc-a", "ROM/1/2.DAT", "C:\\Games\\Alpha\\ROM\\1\\2.DAT", "12", false, null, null, null);
        InsertDat(connection, "gen-a-current", "loc-a", "ROM2/2/3.DAT", "C:\\Games\\Alpha\\ROM2\\2\\3.DAT", "13", true, 300, 3000, Hash('b'));
        InsertDat(connection, "gen-b-old", "loc-b", "OLD/C.DAT", "D:\\Games\\Beta\\OLD\\C.DAT", "20", true, 7, 70, Hash('7'));
        InsertDat(connection, "gen-b-current", "loc-b", "ROM/3/4.DAT", "D:\\Games\\Beta\\ROM\\3\\4.DAT", "21", true, 400, 4000, Hash('c'));
        InsertDat(connection, "gen-b-current", "loc-b", "ROM/3/5.DAT", "D:\\Games\\Beta\\ROM\\3\\5.DAT", "22", true, 500, 5000, Hash('d'));

        var alphaFingerprint = Fingerprint(("ROM/1/1.DAT", Hash('a')), ("ROM2/2/3.DAT", Hash('b')));
        Execute(connection, $$"""
            INSERT INTO launcher_connections(id,location_id,kind,launcher_root,config_relative_path,enabled,updated_at_utc)
              VALUES('launcher','loc-a','ashita','C:\Launchers\Ashita','config\pivot.ini',1,'2026-09-01T00:00:00Z');
            INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key) VALUES
              ('node-scoped',NULL,'category','Scoped','1'),('node-unscoped',NULL,'category','Unscoped','2');
            INSERT INTO logical_membership(node_id,source_dat_sha256) VALUES('node-scoped','{{Hash('a')}}');
            INSERT INTO logical_location_path_membership(node_id,location_id,relative_path,policy_mode)
              VALUES('node-scoped','loc-a','ROM/1/1.DAT','default');
            INSERT INTO logical_path_membership(node_id,relative_path) VALUES
              ('node-scoped','ROM/1/1.DAT'),('node-unscoped','ROM/9/9.DAT');
            INSERT INTO pack_excluded_paths(relative_path,reason) VALUES('ROM/9/9.DAT','original');
            INSERT INTO selections(node_id,selected,updated_at_utc) VALUES('node-scoped',1,'2026-09-01T00:00:00Z');
            INSERT INTO enhanced_objects(object_key,source_payload_sha256,recipe_id,provenance_json,object_sha256,byte_count)
              VALUES('object-key','payload','recipe','{"exact":true}','object-hash',123);
            INSERT INTO built_dat_variants(variant_key,source_dat_sha256,provenance_json,object_sha256,validation_schema)
              VALUES('variant','{{Hash('a')}}','{"recipe":"exact"}','object-hash',1);
            INSERT INTO preferred_built_variants(source_dat_sha256,variant_key) VALUES('{{Hash('a')}}','variant');
            INSERT INTO active_built_recipes(source_dat_sha256,recipe_id,policy_mode,variant_key)
              VALUES('{{Hash('a')}}','recipe','default','variant');
            INSERT INTO enhancement_queue(source_dat_sha256,recipe_id,relative_path,location_id,source_path,state,error,policy_mode,scan_policy_json,scan_policy_sha256,updated_at_utc)
              VALUES('{{Hash('b')}}','recipe','ROM2/2/3.DAT','loc-a','C:\Games\Alpha\ROM2\2\3.DAT','queued',NULL,'default','{"v":1}','policy','2026-09-01T00:00:00Z');
            INSERT INTO library_settings(key,value,updated_at_utc) VALUES('gpu_workload_mode','full-speed','2026-09-01T00:00:00Z');
            INSERT INTO catalog_imports(location_id,source_fingerprint,catalog_path,imported_at_utc) VALUES
              ('loc-a','{{alphaFingerprint}}','C:\Catalogs\alpha.json','2026-09-01T00:00:00Z'),
              ('loc-b','not-coherent','C:\Catalogs\beta.json','2026-09-02T00:00:00Z');
            INSERT INTO legacy_imports(project_id,imported_at_utc,report_json) VALUES('legacy','2026-09-01T00:00:00Z','{}');
            INSERT INTO legacy_checkpoints(project_id,entry_id,relative_path,source_dat_sha256,recipe_id,report_sha256,imported_at_utc)
              VALUES('legacy','entry','ROM/1/1.DAT','{{Hash('a')}}','recipe','report','2026-09-01T00:00:00Z');
            INSERT INTO legacy_custom_membership(project_id,relative_path,source_dat_sha256,label)
              VALUES('legacy','ROM/1/1.DAT','{{Hash('a')}}','Legacy');
            INSERT INTO pack_generations(id,status,created_at_utc,promoted_at_utc) VALUES
              ('pack-current','current','2026-09-02T00:00:00Z','2026-09-02T00:01:00Z'),
              ('pack-previous','previous','2026-09-01T00:00:00Z','2026-09-01T00:01:00Z');
            INSERT INTO pack_membership(generation_id,view_name,location_id,relative_path,object_sha256) VALUES
              ('pack-current','view-a','loc-a','ROM/1/1.DAT','object-hash'),
              ('pack-previous','view-a','loc-a','ROM2/2/3.DAT','object-hash');
            INSERT INTO verified_objects(object_sha256,byte_count,mtime_utc_ticks,verified_at_utc)
              VALUES('object-hash',123,1234,'2026-09-01T00:00:00Z');
            INSERT INTO telemetry(report_version,stage,started_at_utc,elapsed_ms,details_json)
              VALUES(1,'fixture','2026-09-01T00:00:00Z',1.5,'{}');
            """);
        return libraryRoot;
    }

    private static readonly string[] DurableTables =
    [
        "launcher_connections", "logical_nodes", "logical_membership", "logical_location_path_membership",
        "logical_path_membership", "pack_excluded_paths", "selections", "enhanced_objects",
        "built_dat_variants", "preferred_built_variants", "active_built_recipes", "enhancement_queue",
        "library_settings", "catalog_imports", "legacy_imports", "legacy_checkpoints",
        "legacy_custom_membership", "pack_generations", "pack_membership", "verified_objects", "telemetry",
    ];

    private static void InsertDat(SqliteConnection connection, string generation, string location, string relative,
        string source, string ids, bool exists, long? bytes, long? ticks, string? hash)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO active_dats(generation_id,location_id,relative_path,source_path,file_ids,exists_on_disk,byte_count,mtime_utc_ticks,sha256)
            VALUES($generation,$location,$relative,$source,$ids,$exists,$bytes,$ticks,$hash);
            """;
        command.Parameters.AddWithValue("$generation", generation);
        command.Parameters.AddWithValue("$location", location);
        command.Parameters.AddWithValue("$relative", relative);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$ids", ids);
        command.Parameters.AddWithValue("$exists", exists);
        command.Parameters.AddWithValue("$bytes", (object?)bytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$ticks", (object?)ticks ?? DBNull.Value);
        command.Parameters.AddWithValue("$hash", (object?)hash ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static string Fingerprint(params (string Path, string Hash)[] rows)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes("texture-foundry-catalog-discovery-v3"));
        hash.AppendData([0]);
        foreach (var row in rows.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(row.Path.ToUpperInvariant()));
            hash.AppendData([0]);
            hash.AppendData(Encoding.ASCII.GetBytes(row.Hash));
            hash.AppendData([0x0A]);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static string Hash(char value) => new(value, 64);

    private string CreateGame(string name, int value)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(root);
        var ftable = new byte[8];
        var vtable = new byte[4];
        for (var index = 0; index < 4; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(ftable.AsSpan(index * 2, 2), (ushort)(index + 1));
            vtable[index] = 1;
        }
        File.WriteAllBytes(Path.Combine(root, "FTABLE.DAT"), ftable);
        File.WriteAllBytes(Path.Combine(root, "VTABLE.DAT"), vtable);
        Directory.CreateDirectory(Path.Combine(root, "ROM", "0"));
        File.WriteAllBytes(Path.Combine(root, "ROM", "0", "1.DAT"), [(byte)value]);
        return root;
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long ScalarLong(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string ScalarString(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private static long ReadVersion(string path)
    {
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT version FROM schema_info;";
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void AssertIntegrity(string path)
    {
        using var connection = Open(path);
        Assert.Equal("ok", ScalarString(connection, "PRAGMA integrity_check;"));
        Assert.Equal(0, ScalarLong(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class SimulatedInterruption : Exception;
}
