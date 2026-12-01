using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using FFXITextureLab.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class InventoryPhaseFourTests : IDisposable
{
    private const int RepresentativeRowCount = 50_000;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-phase4-{Guid.NewGuid():N}");

    [Fact]
    public void LegacyInventoryRuntimeSurfaceIsAbsentButSchemaSixReaderRemains()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FFXITextureLab.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var core = File.ReadAllText(Path.Combine(directory!.FullName, "app", "FFXITextureLab.Core", "FederatedLibrary.cs"));
        var cli = File.ReadAllText(Path.Combine(directory.FullName, "app", "FFXITextureLab.Cli", "Program.cs"));
        var migration = File.ReadAllText(Path.Combine(directory.FullName, "app", "FFXITextureLab.Core", "FederatedLibraryMigration.cs"));

        Assert.DoesNotContain("ReconcileLocationAsync", core, StringComparison.Ordinal);
        Assert.DoesNotContain("ReconcileInventoryAsync", core, StringComparison.Ordinal);
        Assert.DoesNotContain("RepointLocation", core, StringComparison.Ordinal);
        Assert.DoesNotContain("benchmark-synthetic", cli, StringComparison.Ordinal);
        Assert.DoesNotContain("scan_generations", core, StringComparison.Ordinal);
        Assert.DoesNotContain("active_dats", core, StringComparison.Ordinal);
        Assert.Contains("scan_generations", migration, StringComparison.Ordinal);
        Assert.Contains("active_dats", migration, StringComparison.Ordinal);
        Assert.Contains("current_generation_id", migration, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveDeletesOnlyCurrentInstallationOwnershipAndPreservesReusableState()
    {
        var firstGame = CreateGame("remove-first", 4);
        var secondGame = CreateGame("remove-second", 4);
        var libraryRoot = Path.Combine(_root, "remove-library");
        using var library = new FederatedLibrary(libraryRoot);
        var provider = new AuditCatalogProvider(Path.Combine(_root, "remove-catalogs"));
        var first = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "First", firstGame), provider);
        var second = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Second", secondGame), provider);

        SeedRemovalState(library.DatabasePath, first.LocationId, second.LocationId);
        var beforeSecond = InstallationState(library.DatabasePath, second.LocationId);
        InstallCrossInstallationGuards(library.DatabasePath, second.LocationId);

        var summary = library.RemoveLocation(first.LocationId);

        Assert.Equal(4, summary.InventoryRows);
        Assert.True(summary.ScopedMembershipRows > 0);
        Assert.Equal(1, summary.QueueRows);
        Assert.Equal(1, summary.PackMembershipRows);
        Assert.Equal(1, summary.LauncherConnections);
        Assert.Equal(1, summary.CatalogBindings);
        Assert.Equal(1, summary.RemovedSelections);
        Assert.Equal(1, summary.RemovedLogicalNodes);
        Assert.Equal(beforeSecond, InstallationState(library.DatabasePath, second.LocationId));
        Assert.Single(library.Locations());
        Assert.Equal(second.LocationId, library.Locations()[0].Id);
        Assert.Equal(1, Scalar(library.DatabasePath,
            "SELECT COUNT(*) FROM logical_nodes WHERE id='zone:test';"));
        Assert.Equal(1, Scalar(library.DatabasePath,
            "SELECT COUNT(*) FROM selections WHERE node_id='zone:test' AND selected=1;"));
        Assert.Equal(0, Scalar(library.DatabasePath,
            "SELECT COUNT(*) FROM logical_nodes WHERE id='remove:first-only';"));
        Assert.Equal(1, Scalar(library.DatabasePath, "SELECT COUNT(*) FROM enhanced_objects;"));
        Assert.Equal(1, Scalar(library.DatabasePath, "SELECT COUNT(*) FROM built_dat_variants;"));
        Assert.Equal(1, Scalar(library.DatabasePath, "SELECT COUNT(*) FROM preferred_built_variants;"));
        Assert.Equal(1, Scalar(library.DatabasePath, "SELECT COUNT(*) FROM active_built_recipes;"));
        Assert.Equal(1, Scalar(library.DatabasePath, "SELECT COUNT(*) FROM verified_objects;"));
        Assert.Equal(1, Scalar(library.DatabasePath, "SELECT COUNT(*) FROM pack_generations;"));
        Assert.Throws<KeyNotFoundException>(() => library.RemoveLocation(first.LocationId));
    }

    [Fact]
    [Trait("Category", "LongRunning")]
    public async Task HundredUnchangedCyclesStayBoundedScopedAndRemovalCostIgnoresRunHistory()
    {
        var longRoot = Path.Combine(_root, "long");
        var firstGame = CreateGame("long-first", RepresentativeRowCount);
        var secondGame = CreateGame("long-second", RepresentativeRowCount);
        var provider = new AuditCatalogProvider(Path.Combine(_root, "long-catalogs"));
        string firstId;
        string secondId;
        using (var initial = new FederatedLibrary(longRoot))
        {
            firstId = (await initial.ReconcileInstallationAsync(
                new InstallationReconciliationTarget(null, "First", firstGame), provider)).LocationId;
            secondId = (await initial.ReconcileInstallationAsync(
                new InstallationReconciliationTarget(null, "Second", secondGame), provider)).LocationId;
        }
        InstallWriteAudit(Path.Combine(longRoot, "library.sqlite3"));

        var samples = new List<CycleSample>();
        for (var cycle = 1; cycle <= 100; cycle++)
        {
            var stopwatch = Stopwatch.StartNew();
            LocationReconciliationSummary first;
            LocationReconciliationSummary second;
            (long PageCount, long FreelistCount, long DatabaseBytes, long WalBytes) metrics;
            using (var library = new FederatedLibrary(longRoot))
            {
                first = await library.ReconcileInstallationAsync(
                    new InstallationReconciliationTarget(firstId, "First", firstGame), provider);
                second = await library.ReconcileInstallationAsync(
                    new InstallationReconciliationTarget(secondId, "Second", secondGame), provider);
                metrics = DatabaseMetrics(Path.Combine(longRoot, "library.sqlite3"));
            }
            stopwatch.Stop();
            samples.Add(new CycleSample(cycle, stopwatch.Elapsed.TotalMilliseconds,
                metrics.PageCount, metrics.FreelistCount, metrics.DatabaseBytes, metrics.WalBytes,
                first.HashedFileCount + second.HashedFileCount,
                first.InsertedRowCount + second.InsertedRowCount,
                first.UpdatedRowCount + second.UpdatedRowCount,
                first.DeletedRowCount + second.DeletedRowCount,
                InventoryCount(Path.Combine(longRoot, "library.sqlite3"), firstId),
                InventoryCount(Path.Combine(longRoot, "library.sqlite3"), secondId)));
        }

        var audit = ReadAudit(Path.Combine(longRoot, "library.sqlite3"));
        Assert.All(samples, sample =>
        {
            Assert.Equal(RepresentativeRowCount, sample.FirstInventoryRows);
            Assert.Equal(RepresentativeRowCount, sample.SecondInventoryRows);
            Assert.Equal(0, sample.Hashes);
            Assert.Equal(0, sample.InventoryInserts);
            Assert.Equal(0, sample.InventoryUpdates);
            Assert.Equal(0, sample.InventoryDeletes);
        });
        Assert.Equal(0, audit.InventoryWrites);
        Assert.Equal(0, audit.MembershipWrites);
        Assert.Equal(2, provider.BuildCount);
        Assert.True(samples.Max(sample => sample.WalBytes) <= 8 * 1024 * 1024,
            $"WAL exceeded bounded expectation: {samples.Max(sample => sample.WalBytes):N0} bytes.");
        Assert.True(samples.TakeLast(10).Max(sample => sample.PageCount) -
                    samples.TakeLast(10).Min(sample => sample.PageCount) <= 8);
        var earlyMean = samples.Take(10).Average(sample => sample.ElapsedMilliseconds);
        var lateMean = samples.TakeLast(10).Average(sample => sample.ElapsedMilliseconds);
        Assert.True(lateMean <= Math.Max(earlyMean * 3, earlyMean + 250),
            $"Late reconciliation mean {lateMean:N1} ms grew from {earlyMean:N1} ms.");

        LocationRemovalSummary afterHundred;
        using (var library = new FederatedLibrary(longRoot))
            afterHundred = library.RemoveLocation(firstId);
        Assert.Equal(RepresentativeRowCount, afterHundred.InventoryRows);
        Assert.Equal(RepresentativeRowCount,
            InventoryCount(Path.Combine(longRoot, "library.sqlite3"), secondId));

        var shortRoot = Path.Combine(_root, "short");
        var shortFirstGame = CreateGame("short-first", RepresentativeRowCount);
        var shortSecondGame = CreateGame("short-second", RepresentativeRowCount);
        var shortProvider = new AuditCatalogProvider(Path.Combine(_root, "short-catalogs"));
        LocationRemovalSummary afterOne;
        using (var library = new FederatedLibrary(shortRoot))
        {
            var shortFirst = await library.ReconcileInstallationAsync(
                new InstallationReconciliationTarget(null, "First", shortFirstGame), shortProvider);
            _ = await library.ReconcileInstallationAsync(
                new InstallationReconciliationTarget(null, "Second", shortSecondGame), shortProvider);
            afterOne = library.RemoveLocation(shortFirst.LocationId);
        }
        Assert.Equal(afterOne.InventoryRows, afterHundred.InventoryRows);
        Assert.Equal(afterOne.ScopedMembershipRows, afterHundred.ScopedMembershipRows);
        Assert.Equal(afterOne.QueueRows, afterHundred.QueueRows);
        Assert.Equal(afterOne.PackMembershipRows, afterHundred.PackMembershipRows);
        Assert.True(afterHundred.Elapsed <= TimeSpan.FromMilliseconds(
            Math.Max(afterOne.Elapsed.TotalMilliseconds * 4, afterOne.Elapsed.TotalMilliseconds + 500)));

        var evidence = new
        {
            schema_version = 1,
            rows_per_installation = RepresentativeRowCount,
            cycles = samples,
            audit,
            catalog_builds = provider.BuildCount,
            early_mean_ms = earlyMean,
            late_mean_ms = lateMean,
            removal_after_one = afterOne,
            removal_after_hundred = afterHundred,
        };
        if (Environment.GetEnvironmentVariable("TF_PHASE4_EVIDENCE_DIR") is { Length: > 0 } evidenceRoot)
        {
            Directory.CreateDirectory(evidenceRoot);
            File.WriteAllText(Path.Combine(evidenceRoot, "scaling.json"),
                JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private string CreateGame(string name, int rows)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(root);
        var ftable = new byte[rows * 2];
        var vtable = new byte[rows];
        for (var index = 0; index < rows; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(ftable.AsSpan(index * 2, 2), (ushort)(index + 1));
            vtable[index] = 1;
        }
        File.WriteAllBytes(Path.Combine(root, "FTABLE.DAT"), ftable);
        File.WriteAllBytes(Path.Combine(root, "VTABLE.DAT"), vtable);
        Directory.CreateDirectory(Path.Combine(root, "ROM", "0"));
        File.WriteAllBytes(Path.Combine(root, "ROM", "0", "1.DAT"), [1, 2, 3, 4]);
        return root;
    }

    private static void SeedRemovalState(string databasePath, string firstId, string secondId)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key)
              VALUES('remove:first-only',NULL,'test','First only','First only');
            INSERT INTO logical_location_path_membership(node_id,location_id,relative_path,policy_mode)
              VALUES('remove:first-only',$first,'ROM/0/1.DAT','default');
            INSERT INTO selections(node_id,selected,updated_at_utc)
              VALUES('remove:first-only',1,$now),('zone:test',1,$now);
            INSERT INTO enhancement_queue(source_dat_sha256,recipe_id,relative_path,location_id,source_path,state,updated_at_utc)
              VALUES('first-source','recipe','ROM/0/1.DAT',$first,'first','queued',$now),
                    ('second-source','recipe','ROM/0/1.DAT',$second,'second','queued',$now);
            INSERT INTO enhanced_objects(object_key,source_payload_sha256,recipe_id,provenance_json,object_sha256,byte_count)
              VALUES('object-key','payload','recipe','{}','object',4);
            INSERT INTO built_dat_variants(variant_key,source_dat_sha256,provenance_json,object_sha256,validation_schema)
              VALUES('variant','first-source','{}','object',1);
            INSERT INTO preferred_built_variants(source_dat_sha256,variant_key) VALUES('first-source','variant');
            INSERT INTO active_built_recipes(source_dat_sha256,recipe_id,variant_key) VALUES('first-source','recipe','variant');
            INSERT INTO verified_objects(object_sha256,byte_count,mtime_utc_ticks,verified_at_utc)
              VALUES('object',4,1,$now);
            INSERT INTO launcher_connections(id,location_id,kind,launcher_root,config_relative_path,enabled,updated_at_utc)
              VALUES('launcher-first',$first,'ashita','C:\\first','',1,$now),
                    ('launcher-second',$second,'ashita','C:\\second','',1,$now);
            INSERT INTO pack_generations(id,status,created_at_utc,promoted_at_utc)
              VALUES('pack','complete',$now,$now);
            INSERT INTO pack_membership(generation_id,view_name,location_id,relative_path,object_sha256)
              VALUES('pack','First',$first,'ROM/0/1.DAT','object'),
                    ('pack','Second',$second,'ROM/0/2.DAT','object');
            """;
        command.Parameters.AddWithValue("$first", firstId);
        command.Parameters.AddWithValue("$second", secondId);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static string InstallationState(string databasePath, string locationId)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT json_object(
              'location',(SELECT json_group_array(json_array(id,display_name,game_root,enabled,table_fingerprint,source_fingerprint)) FROM locations WHERE id=$id),
              'inventory',(SELECT json_group_array(json_array(relative_path,file_ids,exists_on_disk,byte_count,mtime_utc_ticks,sha256)) FROM (SELECT * FROM installation_inventory WHERE location_id=$id ORDER BY relative_path)),
              'membership',(SELECT json_group_array(json_array(node_id,relative_path,policy_mode)) FROM (SELECT * FROM logical_location_path_membership WHERE location_id=$id ORDER BY node_id,relative_path)),
              'queue',(SELECT json_group_array(json_array(source_dat_sha256,recipe_id,relative_path,state)) FROM enhancement_queue WHERE location_id=$id),
              'catalog',(SELECT json_group_array(json_array(source_fingerprint,catalog_path)) FROM catalog_imports WHERE location_id=$id),
              'launcher',(SELECT json_group_array(json_array(id,kind,launcher_root,enabled)) FROM launcher_connections WHERE location_id=$id),
              'pack',(SELECT json_group_array(json_array(generation_id,view_name,relative_path,object_sha256)) FROM pack_membership WHERE location_id=$id));
            """;
        command.Parameters.AddWithValue("$id", locationId);
        return (string)command.ExecuteScalar()!;
    }

    private static void InstallCrossInstallationGuards(string databasePath, string protectedId)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TRIGGER protect_inventory_delete BEFORE DELETE ON installation_inventory
              WHEN OLD.location_id='{protectedId}' BEGIN SELECT RAISE(ABORT,'cross-installation inventory delete'); END;
            CREATE TRIGGER protect_membership_delete BEFORE DELETE ON logical_location_path_membership
              WHEN OLD.location_id='{protectedId}' BEGIN SELECT RAISE(ABORT,'cross-installation membership delete'); END;
            CREATE TRIGGER protect_queue_delete BEFORE DELETE ON enhancement_queue
              WHEN OLD.location_id='{protectedId}' BEGIN SELECT RAISE(ABORT,'cross-installation queue delete'); END;
            CREATE TRIGGER protect_catalog_delete BEFORE DELETE ON catalog_imports
              WHEN OLD.location_id='{protectedId}' BEGIN SELECT RAISE(ABORT,'cross-installation catalog delete'); END;
            CREATE TRIGGER protect_launcher_delete BEFORE DELETE ON launcher_connections
              WHEN OLD.location_id='{protectedId}' BEGIN SELECT RAISE(ABORT,'cross-installation launcher delete'); END;
            CREATE TRIGGER protect_pack_delete BEFORE DELETE ON pack_membership
              WHEN OLD.location_id='{protectedId}' BEGIN SELECT RAISE(ABORT,'cross-installation pack delete'); END;
            """;
        command.ExecuteNonQuery();
    }

    private static void InstallWriteAudit(string databasePath)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE phase4_write_audit(kind TEXT NOT NULL,location_id TEXT NOT NULL);
            CREATE TRIGGER phase4_inventory_insert AFTER INSERT ON installation_inventory
              BEGIN INSERT INTO phase4_write_audit VALUES('inventory',NEW.location_id); END;
            CREATE TRIGGER phase4_inventory_update AFTER UPDATE ON installation_inventory
              BEGIN INSERT INTO phase4_write_audit VALUES('inventory',NEW.location_id); END;
            CREATE TRIGGER phase4_inventory_delete AFTER DELETE ON installation_inventory
              BEGIN INSERT INTO phase4_write_audit VALUES('inventory',OLD.location_id); END;
            CREATE TRIGGER phase4_membership_insert AFTER INSERT ON logical_location_path_membership
              BEGIN INSERT INTO phase4_write_audit VALUES('membership',NEW.location_id); END;
            CREATE TRIGGER phase4_membership_delete AFTER DELETE ON logical_location_path_membership
              BEGIN INSERT INTO phase4_write_audit VALUES('membership',OLD.location_id); END;
            """;
        command.ExecuteNonQuery();
    }

    private static AuditSummary ReadAudit(string databasePath)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind,COUNT(*) FROM phase4_write_audit GROUP BY kind;";
        using var reader = command.ExecuteReader();
        var inventory = 0;
        var membership = 0;
        while (reader.Read())
        {
            if (reader.GetString(0) == "inventory") inventory = reader.GetInt32(1);
            if (reader.GetString(0) == "membership") membership = reader.GetInt32(1);
        }
        return new AuditSummary(inventory, membership);
    }

    private static (long PageCount, long FreelistCount, long DatabaseBytes, long WalBytes)
        DatabaseMetrics(string databasePath)
    {
        using var connection = Open(databasePath);
        using var page = connection.CreateCommand();
        page.CommandText = "PRAGMA page_count;";
        var pageCount = Convert.ToInt64(page.ExecuteScalar());
        page.CommandText = "PRAGMA freelist_count;";
        var freelist = Convert.ToInt64(page.ExecuteScalar());
        return (pageCount, freelist, new FileInfo(databasePath).Length,
            File.Exists(databasePath + "-wal") ? new FileInfo(databasePath + "-wal").Length : 0);
    }

    private static int InventoryCount(string databasePath, string locationId)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM installation_inventory WHERE location_id=$id;";
        command.Parameters.AddWithValue("$id", locationId);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static int Scalar(string databasePath, string sql)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static SqliteConnection Open(string databasePath)
    {
        var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        connection.Open();
        return connection;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    private sealed class AuditCatalogProvider(string root) : IInstallationCatalogProvider
    {
        public int BuildCount { get; private set; }
        public bool IsCurrent(string catalogPath, string tableFingerprint) => File.Exists(catalogPath);
        public string CreateCandidatePath(string gameRoot)
        {
            Directory.CreateDirectory(root);
            return Path.Combine(root, $"catalog-{Guid.NewGuid():N}.json");
        }

        public Task<DatCatalog> BuildAsync(DiscoveryInventorySnapshot inventory, string outputPath,
            string? previousCatalogPath, IProgress<string>? progress, CancellationToken cancellationToken)
        {
            BuildCount++;
            var paths = inventory.Files.Keys.ToArray();
            File.WriteAllText(outputPath, JsonSerializer.Serialize(new
            {
                schema_version = 1,
                generated_at_utc = DateTimeOffset.UtcNow,
                game_root = inventory.GameRoot,
                summary = new { texture_bearing_dat_files = paths.Length },
                entries = paths.Select(path => new
                {
                    relative_path = path,
                    workflow_status = "analyzable",
                    category = "zone-scenery",
                    identity_status = "known",
                    category_display = "Zone scenery",
                    eligible_texture_count = 1,
                }),
                collections_schema_version = 1,
                collections = new[] { new { id = "zone:test", family = "world", kind = "world-area",
                    label = "Test zone", diagnostic = false, dat_count = paths.Length, dat_paths = paths } },
            }));
            return Task.FromResult(DatCatalog.Load(outputPath, inventory.GameRoot));
        }
    }

    private sealed record CycleSample(
        int Cycle,
        double ElapsedMilliseconds,
        long PageCount,
        long FreelistCount,
        long DatabaseBytes,
        long WalBytes,
        int Hashes,
        int InventoryInserts,
        int InventoryUpdates,
        int InventoryDeletes,
        int FirstInventoryRows,
        int SecondInventoryRows);

    private sealed record AuditSummary(int InventoryWrites, int MembershipWrites);
}
