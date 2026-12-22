using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using FFXITextureLab.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class FederatedLibraryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-federated-{Guid.NewGuid():N}");

    [Theory]
    [InlineData("{}")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"discovery_counts\":null}")]
    [InlineData("{\"discovery_counts\":[]}")]
    [InlineData("{\"discovery_counts\":{\"reused\":1}}")]
    [InlineData("{\"discovery_counts\":{\"reused\":-1,\"scanned\":0,\"changed\":0}}")]
    [InlineData("{\"discovery_counts\":{\"reused\":\"bad\",\"scanned\":0,\"changed\":0}}")]
    public void InvalidDiscoveryDiagnosticsAreAbsent(string json)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "diagnostics.json");
        File.WriteAllText(path, json);
        Assert.Null(PythonWorker.ReadCatalogDiscoveryCounts(path));
    }

    [Fact]
    public void DiscoveryDiagnosticsReadFailureIsNonfatalButCancellationPropagates()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "diagnostics.json");
        Assert.Null(PythonWorker.ReadCatalogDiscoveryCounts(path));
        var counts = "{\"reused\":2,\"scanned\":1,\"changed\":1}";
        File.WriteAllText(path, "{\"discovery_counts\":" + counts + "}");
        Assert.Equal(counts, PythonWorker.ReadCatalogDiscoveryCounts(path));
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(PythonWorker.ReadCatalogDiscoveryCounts(path));
        }
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            PythonWorker.ReadCatalogDiscoveryCounts(path, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() =>
            PythonWorker.ReadCatalogDiscoveryCounts(path + ".missing", cancellation.Token));
    }

    [Fact]
    public async Task DiscoveryInventoryUsesCurrentInstallationHashes()
    {
        var game = CreateGame("discovery-inventory", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(Path.Combine(_root, "discovery-library"));
        var location = library.RegisterLocation("Discovery", game);
        await library.ReconcileLocationAsync(location.Id);
        var first = library.DiscoveryInventory(location.Id);
        var file = Path.Combine(game, "ROM", "1", "1.DAT");
        Assert.Equal(Path.GetFullPath(game), first.GameRoot);
        Assert.NotEmpty(first.TableFingerprint);
        var before = Assert.Single(first.Files);
        Assert.Equal("rom/1/1.dat", before.Key);
        Assert.Equal(FileHash.Sha256(file), before.Value.Sha256);
        Assert.Equal(new FileInfo(file).Length, before.Value.ByteCount);
        Assert.Equal(File.GetLastWriteTimeUtc(file).Ticks, before.Value.MtimeUtcTicks);

        File.AppendAllText(file, "changed");
        await library.ReconcileLocationAsync(location.Id);
        var after = Assert.Single(library.DiscoveryInventory(location.Id).Files);
        Assert.NotEqual(before.Value.Sha256, after.Value.Sha256);
        Assert.Equal(FileHash.Sha256(file), after.Value.Sha256);
    }

    [Fact]
    public void DiscoveryContextSeparatesInspectionPolicyFromComposition()
    {
        var config = Path.Combine(_root, "config");
        Directory.CreateDirectory(config);
        foreach (var name in new[] { "texture_policy_profiles.json",
                     "dat_identities.json", "catalog_identity_index.json", "collection_definitions.json",
                     "ui_map_dat_exclusions.json" })
        {
            File.WriteAllText(Path.Combine(config, name), "{}");
        }
        var first = PythonWorker.CatalogDiscoveryContext(_root, "table");
        Assert.Equal(first, PythonWorker.CatalogDiscoveryContext(_root, "table"));
        File.WriteAllText(Path.Combine(config, "dat_identities.json"), "{\"changed\":true}");
        var identity = PythonWorker.CatalogDiscoveryContext(_root, "table");
        Assert.Equal(first.PolicySha256, identity.PolicySha256);
        Assert.NotEqual(first.Context, identity.Context);
        Assert.NotEqual(identity.Context, PythonWorker.CatalogDiscoveryContext(_root, "new-table").Context);
        File.WriteAllText(Path.Combine(config, "texture_policy_profiles.json"), "{\"changed\":true}");
        Assert.NotEqual(first.PolicySha256, PythonWorker.CatalogDiscoveryContext(_root, "table").PolicySha256);

        var catalogPath = Path.Combine(_root, "context.json");
        Assert.False(PythonWorker.CatalogDiscoveryIsCurrent(catalogPath, first.Context));
        File.WriteAllText(catalogPath, "{");
        Assert.False(PythonWorker.CatalogDiscoveryIsCurrent(catalogPath, first.Context));
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new { discovery_context = first.Context }));
        Assert.True(PythonWorker.CatalogDiscoveryIsCurrent(catalogPath, first.Context));
        Assert.False(PythonWorker.CatalogDiscoveryIsCurrent(catalogPath, identity.Context));
    }

    [Fact]
    public async Task FailedOrCancelledCandidateImportPreservesPreviousCatalogAndMembership()
    {
        var game = CreateGame("candidate-game", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(Path.Combine(_root, "candidate-library"));
        var location = library.RegisterLocation("Candidate", game);
        await library.ReconcileLocationAsync(location.Id);
        var oldPath = Path.Combine(_root, "previous.json");
        var candidatePath = Path.Combine(_root, "candidate.json");
        string CatalogJson(string label) => JsonSerializer.Serialize(new
        {
            schema_version = 1, generated_at_utc = DateTimeOffset.UtcNow, game_root = game,
            summary = new { texture_bearing_dat_files = 1 },
            entries = new[] { new { relative_path = "ROM/1/1.DAT", workflow_status = "analyzable",
                category = "zone-scenery", eligible_texture_count = 1 } },
            collections_schema_version = 1,
            collections = new[] { new { id = "zone:test", family = "world", kind = "world-area",
                label, diagnostic = false, dat_count = 1, dat_paths = new[] { "ROM/1/1.DAT" } } },
        });
        File.WriteAllText(oldPath, CatalogJson("Previous"));
        File.WriteAllText(candidatePath, CatalogJson("Candidate"));
        var fingerprint = library.ActiveSourceFingerprint(location.Id);
        var fingerprints = new Dictionary<string, string> { [location.Id] = fingerprint };
        library.ImportLogicalCatalogs(new Dictionary<string, DatCatalog>
            { [location.Id] = DatCatalog.Load(oldPath, game) }, sourceFingerprints: fingerprints);
        var oldBytes = File.ReadAllBytes(oldPath);
        var candidate = new Dictionary<string, DatCatalog> { [location.Id] = DatCatalog.Load(candidatePath, game) };

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => library.ImportLogicalCatalogs(
            candidate, sourceFingerprints: fingerprints, cancellationToken: cancelled.Token));
        Assert.Equal(oldPath, library.PreviousCatalogImportPath(location.Id));

        using var connection = new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False");
        connection.Open();
        using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = """
                CREATE TRIGGER reject_catalog BEFORE INSERT ON catalog_imports
                BEGIN SELECT RAISE(ABORT, 'fixture import failure'); END;
                """;
            trigger.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => library.ImportLogicalCatalogs(candidate, sourceFingerprints: fingerprints));
        Assert.Equal(oldPath, library.CurrentCatalogImportPath(location.Id, fingerprint));
        Assert.Equal(oldBytes, File.ReadAllBytes(oldPath));
        using (var label = connection.CreateCommand())
        {
            label.CommandText = "SELECT label FROM logical_nodes WHERE id='zone:test';";
            Assert.Equal("Previous", label.ExecuteScalar());
        }
        using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = "DROP TRIGGER reject_catalog;";
            trigger.ExecuteNonQuery();
        }
        library.ImportLogicalCatalogs(candidate, sourceFingerprints: fingerprints);
        Assert.Equal(candidatePath, library.PreviousCatalogImportPath(location.Id));
        Assert.Equal(oldBytes, File.ReadAllBytes(oldPath));

        var malformed = JsonNode.Parse(CatalogJson("Invalid"))!;
        malformed["summary"]!["texture_bearing_dat_files"] = 2;
        File.WriteAllText(candidatePath + ".invalid", malformed.ToJsonString());
        Assert.Throws<InvalidDataException>(() => DatCatalog.Load(candidatePath + ".invalid", game));
        Assert.Equal(candidatePath, library.PreviousCatalogImportPath(location.Id));
    }

    [Fact]
    public void CatalogQueueCleanupUsesCurrentInventoryLocationPathIndex()
    {
        var libraryRoot = Path.Combine(_root, "catalog-cleanup-library");
        string databasePath;
        using (var library = new FederatedLibrary(libraryRoot))
        {
            databasePath = library.DatabasePath;
        }

        using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        connection.Open();
        using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO locations(id,display_name,game_root,enabled,table_fingerprint,updated_at_utc)
                VALUES('location','Test','C:\\FFXI',1,'fingerprint','2026-09-01T00:00:00Z');
                INSERT INTO installation_inventory(
                  location_id,relative_path,file_ids,exists_on_disk,byte_count,mtime_utc_ticks,sha256)
                VALUES
                  ('location','ROM/1/1.DAT','1',1,1,1,'live-hash'),
                  ('location','ROM/1/2.DAT','2',1,1,1,'other-hash');
                INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key)
                VALUES('node',NULL,'identity','Node','Node');
                INSERT INTO logical_location_path_membership(node_id,location_id,relative_path,policy_mode)
                VALUES('node','location','ROM/1/1.DAT','default');
                INSERT INTO enhancement_queue(
                  source_dat_sha256,recipe_id,relative_path,location_id,source_path,state,error,
                  policy_mode,scan_policy_json,scan_policy_sha256,updated_at_utc)
                VALUES
                  ('live-hash','recipe','ROM/1/1.DAT','location','C:\\FFXI\\ROM\\1\\1.DAT',
                   'queued',NULL,'default',NULL,NULL,'2026-09-01T00:00:00Z'),
                  ('stale-hash','recipe','ROM/1/2.DAT','location','C:\\FFXI\\ROM\\1\\2.DAT',
                   'queued',NULL,'default',NULL,NULL,'2026-09-01T00:00:00Z');
                """;
            seed.ExecuteNonQuery();
        }

        using (var plan = connection.CreateCommand())
        {
            plan.CommandText = "EXPLAIN QUERY PLAN " + FederatedLibrary.CleanupStaleEnhancementQueueSql;
            using var reader = plan.ExecuteReader();
            var details = new List<string>();
            while (reader.Read())
            {
                details.Add(reader.GetString(3));
            }
            Assert.DoesNotContain(details, detail => detail.Equals("SCAN d", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(details, detail =>
                detail.Contains("SEARCH d", StringComparison.OrdinalIgnoreCase) &&
                detail.Contains("location_id", StringComparison.OrdinalIgnoreCase) &&
                detail.Contains("relative_path", StringComparison.OrdinalIgnoreCase));
        }

        using (var cleanup = connection.CreateCommand())
        {
            cleanup.CommandText = FederatedLibrary.CleanupStaleEnhancementQueueSql;
            cleanup.ExecuteNonQuery();
        }
        using var verify = connection.CreateCommand();
        verify.CommandText = "SELECT source_dat_sha256 FROM enhancement_queue ORDER BY source_dat_sha256;";
        Assert.Equal("live-hash", verify.ExecuteScalar());
    }

    [Fact]
    public void StartupCatalogWorkGatesInstallationMutations()
    {
        Assert.False(InstallationActionAvailability.CanMutate(
            startupCatalogWorkRunning: true,
            installationWorkRunning: false,
            packSyncRunning: false,
            enhancementRunning: false));
        Assert.True(InstallationActionAvailability.CanMutate(
            startupCatalogWorkRunning: false,
            installationWorkRunning: false,
            packSyncRunning: false,
            enhancementRunning: false));
    }

    [Fact]
    public async Task StartupLibraryFactsTrackUsableLifecycle()
    {
        var game = CreateGame("startup-library-facts", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        var catalogPath = Path.Combine(_root, "startup-library-facts-catalog.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 1 },
            entries = new[]
            {
                new
                {
                    relative_path = "ROM/1/1.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "zone-scenery",
                    eligible_texture_count = 1,
                },
            },
            collections_schema_version = 1,
            collection_families = new[] { new { id = "world", label = "World areas" } },
            collections = new[]
            {
                new
                {
                    id = "zone:test", family = "world", kind = "world-area",
                    label = "Test area", diagnostic = false, dat_count = 1,
                    blocked_dat_count = 0, texture_count = 1, eligible_texture_count = 1,
                    dat_paths = new[] { "ROM/1/1.DAT" },
                },
            },
        }));
        using var library = new FederatedLibrary(Path.Combine(_root, "startup-library-facts-library"));

        Assert.Equal(new StartupLibraryFacts(0, 0), library.GetStartupLibraryFacts());

        var location = library.RegisterLocation("Startup", game);
        Assert.Equal(new StartupLibraryFacts(1, 0), library.GetStartupLibraryFacts());

        await library.ReconcileLocationAsync(location.Id);
        Assert.Equal(new StartupLibraryFacts(1, 1), library.GetStartupLibraryFacts());

        var fingerprint = library.ActiveSourceFingerprint(location.Id);
        var catalog = DatCatalog.Load(catalogPath, game);
        library.ImportLogicalCatalogs(
            new Dictionary<string, DatCatalog>(StringComparer.Ordinal) { [location.Id] = catalog },
            sourceFingerprints: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [location.Id] = fingerprint,
            });
        var usable = library.GetStartupLibraryFacts();
        Assert.Equal(new StartupLibraryFacts(1, 1), usable);
        Assert.True(usable.HasUsableLibrary);

        library.SetLocationEnabled(location.Id, false);
        var disabled = library.GetStartupLibraryFacts();
        Assert.Equal(new StartupLibraryFacts(1, 0), disabled);
        Assert.False(disabled.HasUsableLibrary);
    }

    [Fact]
    public async Task InternalLibraryWritesWaitForTheCurrentWriter()
    {
        var game = CreateGame("serialized-writes", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(Path.Combine(_root, "serialized-writes-library"));
        var location = library.RegisterLocation("Serialized", game);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var writerStarted = new ManualResetEventSlim();
        var holder = Task.Run(() => LibraryDatabaseWriteCoordinator.Execute(library.DatabasePath, () =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var writer = Task.Run(() =>
        {
            writerStarted.Set();
            library.SetLocationEnabled(location.Id, false);
        });
        Assert.True(writerStarted.Wait(TimeSpan.FromSeconds(5)));
        await Task.Delay(100);
        Assert.False(writer.IsCompleted);

        release.Set();
        await Task.WhenAll(holder, writer);
        Assert.False(Assert.Single(library.Locations()).Enabled);
    }

    [Fact]
    public void ExternalWriteLockRetriesBrieflyThenReturnsFriendlyError()
    {
        var game = CreateGame("external-lock", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(Path.Combine(_root, "external-lock-library"));
        var location = library.RegisterLocation("Locked", game);
        using var blocker = new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False");
        blocker.Open();
        using (var begin = blocker.CreateCommand())
        {
            begin.CommandText = "PRAGMA busy_timeout=0; BEGIN IMMEDIATE;";
            begin.ExecuteNonQuery();
        }
        try
        {
            var error = Assert.Throws<LibraryDatabaseBusyException>(() =>
                library.SetLocationEnabled(location.Id, false));
            Assert.Equal(LibraryDatabaseBusyException.UserMessage, error.Message);
            Assert.DoesNotContain("SQLite", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(error.Message, LibraryDatabaseErrors.FriendlyMessage(error));
            Assert.True(Assert.Single(library.Locations()).Enabled);
        }
        finally
        {
            using var rollback = blocker.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            rollback.ExecuteNonQuery();
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(null, true)]
    public void ParentSelectionToggleTreatsPartialSelectionAsSelectAll(bool? current, bool expected)
    {
        Assert.Equal(expected, LogicalSelectionToggle.TargetState(current));
    }

    [Fact]
    public void GpuWorkloadModeDefaultsToFullSpeedAndPersistsGamingMode()
    {
        var libraryRoot = Path.Combine(_root, "gpu-mode-library");
        using (var library = new FederatedLibrary(libraryRoot))
        {
            Assert.Equal(GpuWorkloadModes.FullSpeed, library.GpuWorkloadMode);
            library.GpuWorkloadMode = GpuWorkloadModes.Gaming;
            Assert.Equal(GpuWorkloadModes.Gaming, library.GpuWorkloadMode);
            Assert.Throws<ArgumentException>(() => library.GpuWorkloadMode = "turbo");
        }

        using var reopened = new FederatedLibrary(libraryRoot);
        Assert.Equal(GpuWorkloadModes.Gaming, reopened.GpuWorkloadMode);
    }

    [Fact]
    public void LegacySchemaIsRejectedWithoutMutation()
    {
        var libraryRoot = Path.Combine(_root, "schema-two-library");
        Directory.CreateDirectory(libraryRoot);
        var databasePath = Path.Combine(libraryRoot, "library.sqlite3");
        using (var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE schema_info(version INTEGER NOT NULL);
                INSERT INTO schema_info(version) VALUES(2);
                CREATE TABLE locations(
                  id TEXT PRIMARY KEY, display_name TEXT NOT NULL COLLATE NOCASE UNIQUE,
                  game_root TEXT NOT NULL COLLATE NOCASE UNIQUE, enabled INTEGER NOT NULL DEFAULT 1,
                  current_generation_id TEXT NULL, updated_at_utc TEXT NOT NULL);
                INSERT INTO locations(id,display_name,game_root,enabled,updated_at_utc)
                VALUES('location','Test','C:\\FFXI',1,'2026-08-26T00:00:00Z');
                CREATE TABLE logical_nodes(
                  id TEXT PRIMARY KEY, parent_id TEXT NULL, kind TEXT NOT NULL,
                  label TEXT NOT NULL, sort_key TEXT NOT NULL);
                INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key) VALUES
                  ('identity:effect',NULL,'identity','Effects','Effects'),
                  ('identity:zone-scenery',NULL,'identity','Scenery','Scenery');
                CREATE TABLE logical_path_membership(
                  node_id TEXT NOT NULL, relative_path TEXT NOT NULL COLLATE NOCASE,
                  PRIMARY KEY(node_id,relative_path));
                INSERT INTO logical_path_membership(node_id,relative_path) VALUES
                  ('identity:effect','ROM/1/1.DAT'),
                  ('identity:zone-scenery','ROM/1/2.DAT');
                CREATE TABLE enhancement_queue(
                  source_dat_sha256 TEXT NOT NULL, recipe_id TEXT NOT NULL,
                  relative_path TEXT NOT NULL COLLATE NOCASE, location_id TEXT NOT NULL,
                  source_path TEXT NOT NULL, state TEXT NOT NULL, error TEXT NULL,
                  scan_policy_json TEXT NULL, scan_policy_sha256 TEXT NULL, updated_at_utc TEXT NOT NULL,
                  PRIMARY KEY(source_dat_sha256,recipe_id));
                INSERT INTO enhancement_queue(
                  source_dat_sha256,recipe_id,relative_path,location_id,source_path,state,updated_at_utc)
                VALUES('hash','refined-4x-enhanced-color','ROM/1/1.DAT','location','C:\\FFXI\\ROM\\1\\1.DAT',
                  'queued','2026-08-26T00:00:00Z');
                """;
            command.ExecuteNonQuery();
        }

        var error = Assert.Throws<InvalidDataException>(() => new FederatedLibrary(libraryRoot));
        Assert.Contains("dedicated version-7 migration", error.Message);

        using var reopened = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        reopened.Open();
        using var verify = reopened.CreateCommand();
        verify.CommandText = """
            SELECT (SELECT version FROM schema_info),
                   (SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='installation_inventory');
            """;
        using var reader = verify.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(2, reader.GetInt32(0));
        Assert.Equal(0, reader.GetInt32(1));
    }

    [Fact]
    public void OpeningAnExistingLibraryAddsTheDeleteIndexes()
    {
        var root = Path.Combine(_root, "index-library");
        string[] indexes = ["ix_active_built_recipes_variant", "ix_pack_membership_object", "ix_preferred_built_variants_variant"];
        string database;
        using (var library = new FederatedLibrary(root)) database = library.DatabasePath;
        using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = string.Concat(indexes.Select(name => $"DROP INDEX {name};"));
        command.ExecuteNonQuery();

        using var reopened = new FederatedLibrary(root);

        command.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('{string.Join("','", indexes)}');";
        Assert.Equal(3L, command.ExecuteScalar());
    }

    [Fact]
    public void FreshSchemaUsesOneCurrentInventoryWithoutGenerationsOrInventoryRevision()
    {
        using var library = new FederatedLibrary(Path.Combine(_root, "fresh-schema-library"));
        using var connection = new SqliteConnection($"Data Source={library.DatabasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              (SELECT version FROM schema_info),
              (SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='installation_inventory'),
              (SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='scan_generations'),
              (SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='active_dats'),
              (SELECT COUNT(*) FROM pragma_table_info('locations') WHERE name='inventory_revision');
            """;
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(7, reader.GetInt32(0));
        Assert.Equal(1, reader.GetInt32(1));
        Assert.Equal(0, reader.GetInt32(2));
        Assert.Equal(0, reader.GetInt32(3));
        Assert.Equal(0, reader.GetInt32(4));
    }

    [Fact]
    public void ActiveTableScannerMergesBanksAndRetainsDuplicateFileIds()
    {
        var game = CreateGame("scan", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 35),
            [1] = (1, 1, 35),
            [2] = (2, 3, 7),
            [3] = (10, 4, 9),
        });

        var inventory = ActiveDatTableScanner.Scan(game);

        Assert.Equal(3, inventory.TableBankCount);
        Assert.Equal(3, inventory.Paths.Count);
        Assert.Equal([0, 1], inventory.Paths.Single(row => row.RelativePath == "ROM/1/35.DAT").FileIds);
        Assert.Contains(inventory.Paths, row => row.RelativePath == "ROM2/3/7.DAT" && row.Exists);
        Assert.Contains(inventory.Paths, row => row.RelativePath == "ROM10/4/9.DAT" && row.Exists);
        Assert.Matches("^[0-9a-f]{64}$", inventory.TableFingerprint);
    }

    [Fact]
    public void ActiveTableScannerOmitsUiAndMapDatsBeforeInventoryHashing()
    {
        var game = CreateGame("scan-ui-exclusion", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 280, 15),
            [1] = (1, 17, 24),
            [2] = (1, 1, 35),
        });
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ROM/280/15.DAT",
            "ROM/17/24.DAT",
        };

        var inventory = ActiveDatTableScanner.Scan(game, excludedPaths: excluded);

        Assert.DoesNotContain(inventory.Paths, row => row.RelativePath == "ROM/280/15.DAT");
        Assert.DoesNotContain(inventory.Paths, row => row.RelativePath == "ROM/17/24.DAT");
        Assert.Contains(inventory.Paths, row => row.RelativePath == "ROM/1/35.DAT");
    }

    [Fact]
    public void UiMapDatExclusionListContainsEveryVerifiedPath()
    {
        var projectRoot = ProjectLocator.FindProjectRoot();
        var excluded = UiMapDatExclusions.Load(Path.Combine(projectRoot, "config", "ui_map_dat_exclusions.json"));

        Assert.Equal(1571, excluded.Count);
        Assert.Contains("ROM/280/15.DAT", excluded);
        Assert.Contains("ROM/18/125.DAT", excluded);
        Assert.Contains("ROM/118/106.DAT", excluded);
        Assert.Contains("ROM/17/24.DAT", excluded);
        Assert.Contains("ROM/239/93.DAT", excluded);
        Assert.Contains("ROM5/5/82.DAT", excluded);
        Assert.DoesNotContain("ROM/8/31.DAT", excluded);
    }

    [Fact]
    public async Task UnclassifiedIsSupportedWhileOtherRequiresExplicitOptInAndOverridesDefaultTreatment()
    {
        var game = CreateGame("unclassified-other", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
            [1] = (10, 4, 9),
        });
        var catalogPath = Path.Combine(_root, "unclassified-other.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 2 },
            entries = new object[]
            {
                new
                {
                    relative_path = "ROM/1/1.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", identity_status = "known",
                    category = "zone-scenery", texture_count = 2, eligible_texture_count = 1,
                    protected_texture_count = 1,
                },
                new
                {
                    relative_path = "ROM10/4/9.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", identity_status = "unknown",
                    category = "unknown", texture_count = 1, eligible_texture_count = 1,
                    protected_texture_count = 0,
                },
            },
            collections_schema_version = 1,
            collection_families = new[] { new { id = "environment", label = "World areas" } },
            collections = new[]
            {
                new
                {
                    id = "region:test", family = "environment", kind = "region", label = "Test region",
                    diagnostic = false, dat_count = 1, blocked_dat_count = 0,
                    texture_count = 2, eligible_texture_count = 1,
                    dat_paths = new[] { "ROM/1/1.DAT" },
                },
            },
        }));
        using var library = new FederatedLibrary(Path.Combine(_root, "unclassified-other-library"));
        var location = library.RegisterLocation("Future client", game);
        await library.ReconcileLocationAsync(location.Id);
        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));

        var families = library.LogicalNodes().ToDictionary(node => node.Id);
        Assert.Equal(["family:environment", "family:other", "family:unclassified"],
            families.Keys.Order(StringComparer.Ordinal).ToArray());
        var bank = Assert.Single(library.LogicalNodes("family:unclassified"));
        Assert.Equal("ROM10", bank.Label);
        Assert.Equal("4/9.DAT", Assert.Single(library.LogicalNodes(bank.Id)).Label);

        library.SetLogicalSelection("family:environment", true);
        library.SetLogicalSelection("family:unclassified", true);
        Assert.Equal(2, library.QueueSelectedEnhancements().SelectedSourceCount);
        var scopedQueue = library.NextEnhancementBatch();
        Assert.All(scopedQueue, item => Assert.Equal(EnhancementPolicies.Default, item.PolicyMode));
        Assert.True(scopedQueue.Single(item => item.RelativePath == "ROM/1/1.DAT").IsWorldArea);
        Assert.False(scopedQueue.Single(item => item.RelativePath == "ROM10/4/9.DAT").IsWorldArea);
        Assert.All(scopedQueue, item => Assert.False(item.IsFurnitureOrWorldObject));

        library.SetLogicalSelection("family:other", true);
        Assert.Equal(2, library.QueueSelectedEnhancements().SelectedSourceCount);
        var queued = library.NextEnhancementBatch();
        Assert.Equal(EnhancementPolicies.Other,
            queued.Single(item => item.RelativePath == "ROM/1/1.DAT").PolicyMode);
        Assert.Equal(EnhancementPolicies.Default,
            queued.Single(item => item.RelativePath == "ROM10/4/9.DAT").PolicyMode);
    }

    [Fact]
    public async Task EffectsAndAnimationsImportAsOneNormallyProcessedEffectsFamily()
    {
        var game = CreateGame("unified-effects", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 37),
            [1] = (1, 1, 38),
        });
        var catalogPath = Path.Combine(_root, "unified-effects.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 2 },
            entries = new object[]
            {
                new
                {
                    relative_path = "ROM/1/37.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", identity_status = "known",
                    category = "effect", texture_count = 1, eligible_texture_count = 1,
                    protected_texture_count = 0,
                },
                new
                {
                    relative_path = "ROM/1/38.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", identity_status = "known",
                    category = "animation", texture_count = 1, eligible_texture_count = 1,
                    protected_texture_count = 0,
                },
            },
            collections_schema_version = 1,
            collection_families = new[] { new { id = "effects", label = "Effects" } },
            collections = new[]
            {
                new
                {
                    id = "identity:effect", family = "effects", kind = "identity", label = "Effects",
                    diagnostic = false, dat_count = 2, blocked_dat_count = 0,
                    texture_count = 2, eligible_texture_count = 2,
                    dat_paths = new[] { "ROM/1/37.DAT", "ROM/1/38.DAT" },
                },
            },
        }));
        using var library = new FederatedLibrary(Path.Combine(_root, "unified-effects-library"));
        var location = library.RegisterLocation("Effects client", game);
        await library.ReconcileLocationAsync(location.Id);

        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));

        var family = Assert.Single(library.LogicalNodes(), node => node.Id == "family:effects");
        Assert.Equal("Effects", family.Label);
        var collection = Assert.Single(library.LogicalNodes(family.Id));
        Assert.Equal("identity:effect", collection.Id);
        Assert.DoesNotContain(library.LogicalNodes(), node => node.Id == "family:other");
        var browse = new LibraryBrowseSession().Prepare(library, library.ActiveRecipe);
        Assert.Equal(new LogicalPathProgress(2, 0), browse.LibraryProgress);
        library.SetLogicalSelection(family.Id, true);
        Assert.Equal(2, library.QueueSelectedEnhancements().SelectedSourceCount);
        Assert.All(
            library.NextEnhancementBatch(),
            item => Assert.Equal(EnhancementPolicies.Default, item.PolicyMode));
    }

    [Fact]
    public void RegisterLocationAcceptsKnownInstallationWrapperFolders()
    {
        var wrapper = Path.Combine(_root, "wrapped-client");
        var game = CreateGame(Path.Combine("wrapped-client", "Game", "FINAL FANTASY XI"),
            new Dictionary<int, (int Volume, int Folder, int File)>
            {
                [0] = (1, 1, 35),
            });
        using var library = new FederatedLibrary(Path.Combine(_root, "wrapped-library"));

        var location = library.RegisterLocation("Wrapped client", wrapper);

        Assert.Equal(Path.GetFullPath(game), location.GameRoot);
        var duplicate = Assert.Throws<InvalidOperationException>(() => library.RegisterLocation("Same client", game));
        Assert.Contains("already uses this FFXI installation", duplicate.Message);
    }

    [Fact]
    public async Task ReconciliationIsIncrementalPagedAndClassifiesLocationDifferences()
    {
        var first = CreateGame("first", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
            [1] = (1, 1, 2),
        }, payloads: new Dictionary<string, byte[]>
        {
            ["ROM/1/1.DAT"] = [1, 2, 3],
            ["ROM/1/2.DAT"] = [4, 5, 6],
        });
        var second = CreateGame("second", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
            [1] = (1, 1, 2),
            [2] = (1, 1, 3),
        }, payloads: new Dictionary<string, byte[]>
        {
            ["ROM/1/1.DAT"] = [1, 2, 3],
            ["ROM/1/2.DAT"] = [9, 9, 9],
            ["ROM/1/3.DAT"] = [7, 8, 9],
        });
        using var library = new FederatedLibrary(Path.Combine(_root, "library"));
        var firstLocation = library.RegisterLocation("First", first);
        var secondLocation = library.RegisterLocation("Second", second);

        var firstResult = await library.ReconcileLocationAsync(firstLocation.Id);
        var secondResult = await library.ReconcileLocationAsync(secondLocation.Id);
        var repeat = await library.ReconcileLocationAsync(secondLocation.Id);

        Assert.Equal(2, firstResult.HashedFileCount);
        Assert.Equal(1, secondResult.ExactSharedPathCount);
        Assert.Equal(1, secondResult.DivergentSharedPathCount);
        Assert.Equal(1, secondResult.LocationOnlyPathCount);
        Assert.Equal(0, secondResult.OtherLocationOnlyPathCount);
        Assert.Equal(0, repeat.HashedFileCount);
        Assert.Equal(3, repeat.ReusedHashCount);
        Assert.Equal(2, library.ActiveDatPage(secondLocation.Id, 0, 2).Count);
        Assert.Single(library.ActiveDatPage(secondLocation.Id, 2, 2));
        var overlap = library.OverlapReport();
        Assert.Equal(3, overlap.UnionPathCount);
        Assert.Equal(2, overlap.CommonPathCount);
        Assert.Equal(1, overlap.CommonExactPathCount);
        Assert.Equal(1, Assert.Single(overlap.Pairs).ExactSharedPathCount);
    }

    [Fact]
    public async Task CurrentStateReconciliationWritesOnlyInventoryDeltasAndHashesOnlyChangedFiles()
    {
        var game = CreateGame("current-state-deltas", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        }, new Dictionary<string, byte[]> { ["ROM/1/1.DAT"] = [1, 2, 3] });
        var libraryRoot = Path.Combine(_root, "current-state-deltas-library");
        using var library = new FederatedLibrary(libraryRoot);
        var location = library.RegisterLocation("Deltas", game);
        var first = await library.ReconcileLocationAsync(location.Id);
        Assert.Equal(1, first.HashedFileCount);
        Assert.Equal(1, first.NewMappingCount);
        Assert.Equal(1, first.InsertedRowCount);

        using (var audit = new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False"))
        {
            audit.Open();
            using var command = audit.CreateCommand();
            command.CommandText = """
                CREATE TABLE inventory_write_audit(operation TEXT NOT NULL);
                CREATE TRIGGER audit_inventory_insert AFTER INSERT ON installation_inventory
                BEGIN INSERT INTO inventory_write_audit VALUES('insert'); END;
                CREATE TRIGGER audit_inventory_update AFTER UPDATE ON installation_inventory
                BEGIN INSERT INTO inventory_write_audit VALUES('update'); END;
                CREATE TRIGGER audit_inventory_delete AFTER DELETE ON installation_inventory
                BEGIN INSERT INTO inventory_write_audit VALUES('delete'); END;
                """;
            command.ExecuteNonQuery();
        }

        var unchanged = await library.ReconcileLocationAsync(location.Id);
        Assert.Equal(0, unchanged.HashedFileCount);
        Assert.Equal(1, unchanged.ReusedHashCount);
        Assert.Equal(1, unchanged.UnchangedFileCount);
        Assert.Equal(0, unchanged.InsertedRowCount);
        Assert.Equal(0, unchanged.UpdatedRowCount);
        Assert.Equal(0, unchanged.DeletedRowCount);
        using (var audit = new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False"))
        {
            audit.Open();
            using var count = audit.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM inventory_write_audit;";
            Assert.Equal(0L, count.ExecuteScalar());
        }

        var firstPath = Path.Combine(game, "ROM", "1", "1.DAT");
        File.AppendAllText(firstPath, "changed");
        File.SetLastWriteTimeUtc(firstPath, DateTime.UtcNow.AddSeconds(2));
        var changed = await library.ReconcileLocationAsync(location.Id);
        Assert.Equal(1, changed.HashedFileCount);
        Assert.Equal(1, changed.ChangedFileCount);
        Assert.Equal(1, changed.UpdatedRowCount);

    }

    [Fact]
    public async Task FileChangeDuringFinalValidationDoesNotPromoteCandidate()
    {
        var game = CreateGame("final-validation-change", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(Path.Combine(_root, "final-validation-change-library"));
        var location = library.RegisterLocation("Changing", game);
        await library.ReconcileLocationAsync(location.Id);
        var before = Assert.Single(library.DiscoveryInventory(location.Id).Files).Value.Sha256;
        var path = Path.Combine(game, "ROM", "1", "1.DAT");
        File.AppendAllText(path, "first change");
        var changedDuringValidation = false;
        var progress = new SynchronousProgress<LibraryProgress>(value =>
        {
            if (!changedDuringValidation && value.Message.StartsWith("Validating", StringComparison.Ordinal))
            {
                File.AppendAllText(path, "second change");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
                changedDuringValidation = true;
            }
        });

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            library.ReconcileLocationAsync(location.Id, progress));

        Assert.True(changedDuringValidation);
        Assert.Equal(before, Assert.Single(library.DiscoveryInventory(location.Id).Files).Value.Sha256);
    }

    [Fact]
    public async Task SqlFailureDuringDeltaPromotionRollsBackAndReopensPreviousInventory()
    {
        var game = CreateGame("promotion-failure", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        var libraryRoot = Path.Combine(_root, "promotion-failure-library");
        string locationId;
        string beforeHash;
        string? beforeFingerprint;
        using (var library = new FederatedLibrary(libraryRoot))
        {
            var location = library.RegisterLocation("Failure", game);
            locationId = location.Id;
            await library.ReconcileLocationAsync(location.Id);
            beforeHash = Assert.Single(library.DiscoveryInventory(location.Id).Files).Value.Sha256;
            beforeFingerprint = library.Locations().Single().SourceFingerprint;
            using (var triggerConnection = new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False"))
            {
                triggerConnection.Open();
                using var trigger = triggerConnection.CreateCommand();
                trigger.CommandText = """
                    CREATE TRIGGER reject_inventory_update BEFORE UPDATE ON installation_inventory
                    BEGIN SELECT RAISE(ABORT,'forced promotion failure'); END;
                    """;
                trigger.ExecuteNonQuery();
            }
            var path = Path.Combine(game, "ROM", "1", "1.DAT");
            File.AppendAllText(path, "changed");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
            await Assert.ThrowsAsync<SqliteException>(() => library.ReconcileLocationAsync(location.Id));
            Assert.Equal(beforeHash, Assert.Single(library.DiscoveryInventory(location.Id).Files).Value.Sha256);
            Assert.Equal(beforeFingerprint, library.Locations().Single().SourceFingerprint);
        }

        using var reopened = new FederatedLibrary(libraryRoot);
        Assert.Equal(beforeHash, Assert.Single(reopened.DiscoveryInventory(locationId).Files).Value.Sha256);
        Assert.Equal(beforeFingerprint, reopened.Locations().Single().SourceFingerprint);
    }

    [Fact]
    public async Task LocationRegistryRenamesDisablesChangesFolderAndRejectsSanitizedNameCollision()
    {
        var first = CreateGame("registry-first", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        var moved = CreateGame("registry-moved", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 2),
        });
        using var library = new FederatedLibrary(Path.Combine(_root, "registry-library"));
        var location = library.RegisterLocation("Altana: XI", first);
        await library.ReconcileLocationAsync(location.Id);

        Assert.Throws<InvalidOperationException>(() => library.RegisterLocation("Altana_ XI", moved));
        library.RenameLocation(location.Id, "My Altana");
        library.SetLocationEnabled(location.Id, false);
        await library.ReconcileInstallationForTestAsync(
            new InstallationReconciliationTarget(location.Id, "My Altana", moved));

        var updated = Assert.Single(library.Locations());
        Assert.Equal("My Altana", updated.DisplayName);
        Assert.False(updated.Enabled);
        Assert.Equal(Path.GetFullPath(moved), updated.GameRoot);
        Assert.NotNull(updated.TableFingerprint);
        library.RemoveLocation(location.Id);
        Assert.Empty(library.Locations());

        var readded = library.RegisterLocation("Re-added Altana", moved);
        Assert.Equal(Path.GetFullPath(moved), readded.GameRoot);
        Assert.Equal(readded.Id, Assert.Single(library.Locations()).Id);
    }

    [Fact]
    public async Task ObjectStoreDeduplicatesAndVerifiesImmutableBytes()
    {
        var source = Path.Combine(_root, "object.dat");
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(source, [1, 4, 9, 16]);
        using var library = new FederatedLibrary(Path.Combine(_root, "object-library"));

        var first = await library.PutObjectAsync(source);
        var second = await library.PutObjectAsync(source);

        Assert.Equal(first, second);
        Assert.Equal([1, 4, 9, 16], await File.ReadAllBytesAsync(first.Path));
        Assert.Single(Directory.EnumerateFiles(library.ObjectRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ExpectedHashObjectStoreStreamsNewObjectsAndReusesVerifiedObjects()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "streamed-output.dat");
        await File.WriteAllBytesAsync(source, [1, 4, 9, 16]);
        var expected = FileHash.Sha256(source);
        using var library = new FederatedLibrary(Path.Combine(_root, "streamed-library"));

        var first = await library.PutObjectAsync(source, expected);
        Assert.True(first.Verification.NewlyInserted);
        Assert.False(first.Verification.FullReadPerformed);
        Assert.Equal(expected, first.Object.Sha256);

        var second = await library.PutObjectAsync(source, expected);
        Assert.False(second.Verification.NewlyInserted);
        Assert.False(second.Verification.FullReadPerformed);

        var objectPath = first.Object.Path;
        File.SetLastWriteTimeUtc(objectPath, DateTime.UtcNow.AddMinutes(1));
        var refreshed = await library.PutObjectAsync(source, expected);
        Assert.False(refreshed.Verification.NewlyInserted);
        Assert.True(refreshed.Verification.FullReadPerformed);
    }

    [Fact]
    public async Task ExpectedHashMismatchFailsClosedWithoutPublishingCasObject()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "mismatch-output.dat");
        await File.WriteAllBytesAsync(source, [2, 3, 5, 7]);
        using var library = new FederatedLibrary(Path.Combine(_root, "mismatch-library"));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            library.PutObjectAsync(source, new string('a', 64)));

        Assert.Empty(Directory.EnumerateFiles(library.ObjectRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DamagedObjectIsReplacedByTheGoodBytes()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "tampered-output.dat");
        await File.WriteAllBytesAsync(source, [10, 20, 30, 40]);
        var expected = FileHash.Sha256(source);
        using var library = new FederatedLibrary(Path.Combine(_root, "tampered-library"));
        var stored = await library.PutObjectAsync(source, expected);

        await File.WriteAllBytesAsync(stored.Object.Path, [40, 30, 20, 10]);
        library.ForgetObjectVerifications();

        await library.PutObjectAsync(source, expected);
        Assert.Equal(expected, FileHash.Sha256(stored.Object.Path));
    }

    [Fact]
    public async Task ExpectedHashCancellationLeavesNoPublishedCasObject()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "cancelled-output.dat");
        await File.WriteAllBytesAsync(source, [6, 7, 8, 9]);
        var expected = FileHash.Sha256(source);
        using var library = new FederatedLibrary(Path.Combine(_root, "cancelled-library"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            library.PutObjectAsync(source, expected, cancellation.Token));

        Assert.Empty(Directory.EnumerateFiles(library.ObjectRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task LegacyImportReusesOnlyExactValidatedEvidenceAndLeavesWorkspaceUntouched()
    {
        var projectRoot = Path.Combine(_root, "project-root");
        var game = CreateGame("legacy-game", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 7),
        }, new Dictionary<string, byte[]> { ["ROM/1/7.DAT"] = [7, 7, 7] });
        var store = new PackProjectStore(projectRoot);
        var project = store.Create("Legacy Bastok", game);
        var entry = store.AddEntry(project, Path.Combine(game, "ROM", "1", "7.DAT"));
        var processPath = Path.Combine(entry.WorkspacePath, "process-report.json");
        Directory.CreateDirectory(entry.WorkspacePath);
        File.WriteAllText(processPath, "{\"status\":\"completed\"}");
        entry.ProcessReportPath = processPath;
        entry.ProcessedVariant = ProcessReport.RefinedFourXRecipe;
        var output = Path.Combine(entry.WorkspacePath, "built", "ROM", "1", "7.DAT");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllBytes(output, [9, 8, 7, 6]);
        var build = new BuildReport
        {
            Status = "completed",
            RestorationRecipe = ProcessReport.RefinedFourXRecipe,
            AlphaRecipe = BuildReport.CurrentAlphaRecipe,
            Variant = BuildVariants.Enhanced4X,
            PackRoot = Path.GetDirectoryName(output)!,
            OutputDat = output,
            OutputBytes = 4,
            OutputSha256 = FileHash.Sha256(output),
            ValidationPassed = true,
            Validation = new BuildValidation
            {
                UntouchedBlocksByteExact = true,
                GateZeroBPassed = true,
                AllReplacementsSingleMip = true,
            },
        };
        var buildPath = Path.Combine(entry.WorkspacePath, "build-report.json");
        File.WriteAllText(buildPath, JsonSerializer.Serialize(build));
        entry.BuildReportPath = buildPath;
        entry.BuiltVariant = BuildVariants.Enhanced4X;
        store.Save(project);
        var manifestBefore = File.ReadAllBytes(Path.Combine(project.WorkspacePath, "project.json"));
        using var library = new FederatedLibrary(Path.Combine(_root, "legacy-library"));
        var location = library.RegisterLocation("Legacy", game);
        await library.ReconcileLocationAsync(location.Id);

        var result = await library.ImportLegacyProjectsAsync(store);

        var imported = Assert.Single(result.Projects);
        Assert.Equal(1, imported.ExactSourceCount);
        Assert.Equal(1, imported.ImportedCheckpointCount);
        Assert.Equal(1, imported.ImportedBuiltDatCount);
        Assert.Equal(1, imported.LegacyCustomCount);
        Assert.Single(library.ImportedPackCandidates());
        Assert.Single(library.ImportedPackCandidates(location.Id));
        Assert.Equal(1, library.CompatibleSavedTextureCounts()[location.Id]);
        var cachedObjects = Directory.EnumerateFiles(
            library.ObjectRoot, "*", SearchOption.AllDirectories).ToArray();
        var catalogPath = Path.Combine(_root, "legacy-effect-policy.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 1 },
            entries = new[]
            {
                new
                {
                    relative_path = "ROM/1/7.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "effect",
                    eligible_texture_count = 1,
                },
            },
            collections_schema_version = 1,
            collection_families = new[] { new { id = "effects-and-animations", label = "Effects and animations" } },
            collections = new[]
            {
                new
                {
                    id = "identity:effect", family = "effects-and-animations", kind = "identity",
                    label = "Effects", diagnostic = false, dat_count = 1, blocked_dat_count = 0,
                    texture_count = 1, eligible_texture_count = 1,
                    dat_paths = new[] { "ROM/1/7.DAT" },
                },
            },
        }));

        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));

        Assert.Single(library.ImportedPackCandidates());
        Assert.Single(library.ImportedPackCandidates(location.Id));
        Assert.Equal(1, library.CompatibleSavedTextureCounts()[location.Id]);
        Assert.Equal(cachedObjects, Directory.EnumerateFiles(
            library.ObjectRoot, "*", SearchOption.AllDirectories).ToArray());
        Assert.Equal(manifestBefore, File.ReadAllBytes(Path.Combine(project.WorkspacePath, "project.json")));
    }

    [Fact]
    public async Task LocationPackViewsRemainIndependentWhenAnotherLocationChanges()
    {
        var firstGame = CreateGame("independent-first", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        var secondGame = CreateGame("independent-second", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(Path.Combine(_root, "independent-library"));
        var first = library.RegisterLocation("PromathiaXI", firstGame);
        var second = library.RegisterLocation("AltanaXI", secondGame);
        var savedDat = Path.Combine(_root, "saved-independent.dat");
        File.WriteAllBytes(savedDat, [1, 2, 3, 4]);
        var savedObject = await library.PutObjectAsync(savedDat);
        var firstCandidates = new[]
        {
            new PackViewCandidate(first.Id, "ROM/1/1.DAT", savedObject.Sha256),
        };
        var secondCandidates = new[]
        {
            new PackViewCandidate(second.Id, "ROM/1/1.DAT", savedObject.Sha256),
        };

        var firstPack = await library.MaterializeLocationPackViewAsync(first.Id, firstCandidates);
        var firstRootBefore = library.CurrentPackGenerationRoot(first.Id);
        var secondPack = await library.MaterializeLocationPackViewAsync(second.Id, secondCandidates);

        Assert.Equal(firstPack.GenerationRoot, firstRootBefore);
        Assert.Equal(firstRootBefore, library.CurrentPackGenerationRoot(first.Id));
        Assert.Equal(secondPack.GenerationRoot, library.CurrentPackGenerationRoot(second.Id));
        Assert.True(library.CurrentLocationPackMatchesCandidates(first.Id, firstCandidates));
        Assert.True(File.Exists(Path.Combine(firstPack.GenerationRoot,
            "Texture Lab - PromathiaXI", "ROM", "1", "1.DAT")));
        Assert.False(Directory.Exists(Path.Combine(firstPack.GenerationRoot, "Texture Lab Upscale")));

        library.SetLocationEnabled(second.Id, false);
        library.RemoveLocation(second.Id);

        Assert.Equal(firstRootBefore, library.CurrentPackGenerationRoot(first.Id));
        Assert.True(library.CurrentLocationPackMatchesCandidates(first.Id, firstCandidates));
        Assert.True(Directory.Exists(firstPack.GenerationRoot));
    }

    [Fact]
    public async Task PackViewsShareExactObjectsSplitDivergenceAndKeepPriorGenerationOnCancellation()
    {
        var firstGame = CreateGame("view-first", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        var secondGame = CreateGame("view-second", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(Path.Combine(_root, "view-library"));
        var first = library.RegisterLocation("First: Client", firstGame);
        var second = library.RegisterLocation("Second Client", secondGame);
        var commonSource = Path.Combine(_root, "common.dat");
        var firstSource = Path.Combine(_root, "first.dat");
        var secondSource = Path.Combine(_root, "second.dat");
        File.WriteAllBytes(commonSource, [1, 2, 3]);
        File.WriteAllBytes(firstSource, [4, 5, 6]);
        File.WriteAllBytes(secondSource, [7, 8, 9]);
        var common = await library.PutObjectAsync(commonSource);
        var firstOnly = await library.PutObjectAsync(firstSource);
        var secondOnly = await library.PutObjectAsync(secondSource);
        var candidates = new[]
        {
            new PackViewCandidate(first.Id, "ROM/1/1.DAT", common.Sha256),
            new PackViewCandidate(second.Id, "ROM/1/1.DAT", common.Sha256),
            new PackViewCandidate(first.Id, "ROM/1/2.DAT", firstOnly.Sha256),
            new PackViewCandidate(second.Id, "ROM/1/2.DAT", secondOnly.Sha256),
        };

        var completed = await library.MaterializePackViewsAsync(candidates);
        var currentBefore = library.CurrentPackGenerationRoot();
        Assert.True(library.CurrentPackMatchesCandidates(candidates));
        Assert.False(library.CurrentPackMatchesCandidates(candidates[..^1]));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            library.MaterializePackViewsAsync(candidates, cancellationToken: cancellation.Token));

        Assert.Equal(1, completed.SharedPathCount);
        Assert.Equal(2, completed.DeltaPathCount);
        Assert.Equal(completed.GenerationRoot, currentBefore);
        Assert.Equal(currentBefore, library.CurrentPackGenerationRoot());
        Assert.True(File.Exists(Path.Combine(completed.GenerationRoot,
            "Texture Lab Upscale", "ROM", "1", "1.DAT")));
        Assert.True(File.Exists(Path.Combine(completed.GenerationRoot,
            "Texture Lab - First_ Client", "ROM", "1", "2.DAT")));

        library.SetLocationEnabled(first.Id, false);
        Assert.False(library.CurrentPackMatchesCandidates(candidates));
        library.RemoveLocation(first.Id);

        Assert.DoesNotContain(library.Locations(), location => location.Id == first.Id);
        Assert.True(Directory.Exists(completed.GenerationRoot));
    }

    [Fact]
    public async Task LogicalCatalogUsesCompactIndexedNodesTriStateAndSetBasedEnhancementQueue()
    {
        var game = CreateGame("catalog-game", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        var catalogPath = Path.Combine(_root, "logical-catalog.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 1 },
            entries = new[]
            {
                new
                {
                    relative_path = "ROM/1/1.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "zone-scenery",
                    eligible_texture_count = 1,
                },
            },
            collections_schema_version = 1,
            collection_families = new[] { new { id = "world", label = "World areas" } },
            collections = new[]
            {
                new
                {
                    id = "zone:republic-of-bastok", family = "world", kind = "world-area",
                    label = "Republic of Bastok", diagnostic = false, dat_count = 1,
                    blocked_dat_count = 0, texture_count = 1, eligible_texture_count = 1,
                    dat_paths = new[] { "ROM/1/1.DAT" },
                },
            },
        }));
        var catalog = DatCatalog.Load(catalogPath, game);
        var logicalLibraryRoot = Path.Combine(_root, "logical-library");
        using var library = new FederatedLibrary(logicalLibraryRoot);
        var location = library.RegisterLocation("Catalog", game);
        await library.ReconcileLocationAsync(location.Id);

        library.ImportLogicalCatalog(catalog);
        var family = Assert.Single(library.LogicalNodes());
        var bastok = Assert.Single(library.LogicalNodes(family.Id));
        Assert.Equal(1, library.LogicalPathCountForNodes([family.Id]));
        Assert.Equal(new LogicalPathProgress(1, 0), library.LogicalPathProgressForNodes([family.Id]));
        Assert.Equal(new LogicalPathProgress(1, 0), library.LogicalPathLibraryProgressForNodes([family.Id]));
        Assert.Equal(1, library.LogicalPathCountForNodes([bastok.Id]));
        Assert.Equal(new LogicalPathProgress(1, 0), library.LogicalPathProgressForNodes([bastok.Id]));
        Assert.Equal(new LogicalPathProgress(1, 0), library.LogicalPathLibraryProgressForNodes([bastok.Id]));
        Assert.Equal(0, library.SelectionSummary().SelectedPathCount);
        library.SetLogicalSelection(family.Id, true);
        var summary = library.SelectionSummary();
        var queue = library.QueueSelectedEnhancements();

        Assert.Equal("Republic of Bastok", bastok.Label);
        Assert.True(Assert.Single(library.LogicalNodes()).Selected);
        Assert.Equal(1, summary.SelectedPathCount);
        Assert.Contains("Republic of Bastok", summary.CollapsedLabels);
        Assert.Equal(1, queue.SelectedSourceCount);
        Assert.Equal(1, queue.QueuedSourceCount);
        var queuedItem = Assert.Single(library.NextEnhancementBatch());
        queuedItem = queuedItem with
        {
            ScanPolicy = new EnhancementScanPolicy(
                1, queuedItem.SourceDatSha256, "test-profile", 1, SavedVariantTestEvidence.PolicyIdentity,
                1, 1, 0, 0, EnhancementPolicies.Default, Array.Empty<PendingTextureIntent>()),
        };
        var builtRoot = Path.Combine(_root, "logical-built");
        Directory.CreateDirectory(builtRoot);
        var output = Path.Combine(builtRoot, "1.DAT");
        var reportPath = Path.Combine(builtRoot, "build-report.json");
        File.WriteAllBytes(output, [4, 3, 2, 1]);
        var build = new BuildReport
        {
            Status = "completed",
            Variant = BuildVariants.Enhanced4XSinglePass,
            Scale = 4,
            RestorationRecipe = ProcessReport.RefinedFourXRecipe,
            AlphaRecipe = BuildReport.CurrentAlphaRecipe,
            SourceSha256 = queuedItem.SourceDatSha256,
            PolicyMode = EnhancementPolicies.Default,
                    PolicyProfileSha256 = SavedVariantTestEvidence.PolicyIdentity,
                    SourceSha256AfterBuild = queuedItem.SourceDatSha256,
            SourceHashMatches = true,
            SourceRelativePath = queuedItem.RelativePath,
            OutputDat = output,
            OutputBytes = 4,
            OutputSha256 = FileHash.Sha256(output),
            ValidationPassed = true,
            Validation = new BuildValidation
            {
                UntouchedBlocksByteExact = true,
                GateZeroBPassed = true,
                AlphaExactAfterQuantization = true,
                AllReplacementsSingleMip = true,
            },
        };
        File.WriteAllText(reportPath, JsonSerializer.Serialize(build));
        var verifiedOutput = await library.PutObjectAsync(output, build.OutputSha256);
        using var lockedVerifiedObject = new FileStream(
            verifiedOutput.Object.Path, FileMode.Open, FileAccess.Read, FileShare.None);
        // The retained report, not the supplied in-memory object, owns the evidence.
        await library.RegisterBuiltDatAsync(queuedItem, new BuildReport(), reportPath, "entry-1");
        var invalidReportPath = Path.Combine(builtRoot, "invalid-report.json");
        File.WriteAllText(invalidReportPath, JsonSerializer.Serialize(new BuildReport()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            library.RegisterBuiltDatAsync(queuedItem, build, invalidReportPath, "must-not-register"));
        // A build from before the transparency fix (GitHub #13) is never registered.
        var olderAlphaReportPath = Path.Combine(builtRoot, "older-alpha-report.json");
        File.WriteAllText(olderAlphaReportPath, JsonSerializer.Serialize(new BuildReport
        {
            Status = build.Status, Variant = build.Variant, Scale = build.Scale,
            RestorationRecipe = build.RestorationRecipe, SourceSha256 = build.SourceSha256,
            PolicyMode = build.PolicyMode, PolicyProfileSha256 = build.PolicyProfileSha256,
            SourceSha256AfterBuild = build.SourceSha256AfterBuild, SourceHashMatches = true,
            SourceRelativePath = build.SourceRelativePath, OutputDat = output, OutputBytes = 4,
            OutputSha256 = build.OutputSha256, ValidationPassed = true, Validation = build.Validation,
        }));
        var olderAlpha = await Assert.ThrowsAsync<InvalidDataException>(() =>
            library.RegisterBuiltDatAsync(queuedItem, build, olderAlphaReportPath, "must-not-register-either"));
        Assert.Contains("older transparency recipe", olderAlpha.Message);
        var evaluator = library.CreateCompatibilityEvaluator();
        Assert.True(evaluator.ResolveCompatibleVariant(queuedItem.SourceDatSha256, queuedItem.RecipeId,
            [new(queuedItem.RelativePath, queuedItem.PolicyMode)]).IsCompatible);
        Assert.Equal(0, evaluator.ReportsParsed);
        Assert.Equal(0, evaluator.ObjectsHashed);
        var browse = new LibraryBrowseSession().Prepare(library, queuedItem.RecipeId);
        Assert.Equal(1, browse.LibraryProgress.FinishedPathCount);
        Assert.Equal(1, browse.Selection(library).Preview.ReusableSourceCount);
        Assert.Equal(1, library.UseCompatibleSelectedVariants());

        var completedQueue = library.EnhancementQueueStatus();
        var completion = library.LogicalNodeProgressById();
        Assert.Equal(1, completedQueue.ReusableSourceCount);
        Assert.Equal(0, completedQueue.QueuedSourceCount);
        Assert.Equal(0, completedQueue.CompletedSourceCount);
        Assert.True(completion[bastok.Id].IsFinished);
        Assert.Equal(1, completion[bastok.Id].FinishedPathCount);
        Assert.Equal(new LogicalPathProgress(1, 1), library.LogicalPathProgressForNodes([bastok.Id]));
        Assert.Equal(new LogicalPathProgress(1, 1), library.LogicalPathLibraryProgressForNodes([bastok.Id]));
        library.ActiveRecipe = BuildVariants.Standard2X;
        Assert.Equal(new LogicalPathProgress(1, 0), library.LogicalPathProgressForNodes([bastok.Id]));
        Assert.Equal(new LogicalPathProgress(1, 0), library.LogicalPathLibraryProgressForNodes([bastok.Id]));
        library.ActiveRecipe = BuildVariants.Enhanced4XSinglePass;
        Assert.Single(library.ImportedPackCandidates());

        // Older releases retained completed rows beside a later unfinished queue. They are saved
        // builds, not pending work, so the recovery summary must ignore them and Resume must prune
        // them without touching the active built recipe.
        using (var connection = new SqliteConnection(
                   $"Data Source={Path.Combine(logicalLibraryRoot, "library.sqlite3")};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO enhancement_queue(
                  source_dat_sha256,recipe_id,relative_path,location_id,source_path,state,error,
                  policy_mode,scan_policy_json,scan_policy_sha256,updated_at_utc)
                VALUES($source,$recipe,$relative,$location,$path,'complete',NULL,$policy,NULL,NULL,$updated);
                """;
            command.Parameters.AddWithValue("$source", queuedItem.SourceDatSha256);
            command.Parameters.AddWithValue("$recipe", queuedItem.RecipeId);
            command.Parameters.AddWithValue("$relative", queuedItem.RelativePath);
            command.Parameters.AddWithValue("$location", queuedItem.LocationId);
            command.Parameters.AddWithValue("$path", queuedItem.SourcePath);
            command.Parameters.AddWithValue("$policy", queuedItem.PolicyMode);
            command.Parameters.AddWithValue("$updated", "2026-08-30T00:00:00+00:00");
            command.ExecuteNonQuery();
        }
        Assert.Equal(0, library.PendingEnhancementQueue().SelectedSourceCount);
        Assert.Equal(0, library.ResumePendingEnhancements().SelectedSourceCount);

        var finishedOnlyQueue = library.QueueSelectedEnhancements();
        Assert.Equal(1, finishedOnlyQueue.SelectedSourceCount);
        Assert.Equal(1, finishedOnlyQueue.ReusableSourceCount);
        Assert.Equal(0, finishedOnlyQueue.QueuedSourceCount);
        Assert.Equal(0, library.DiscardPendingEnhancements());
        Assert.Equal(0, library.PendingEnhancementQueue().SelectedSourceCount);
        Assert.True(library.LogicalNodeProgressById()[bastok.Id].IsFinished);
        Assert.Single(library.ImportedPackCandidates());

        var divergentGame = CreateGame(
            "catalog-game-divergent",
            new Dictionary<int, (int Volume, int Folder, int File)> { [0] = (1, 1, 1) },
            new Dictionary<string, byte[]> { ["ROM/1/1.DAT"] = [9, 9, 9] });
        var divergentLocation = library.RegisterLocation("Divergent catalog", divergentGame);
        await library.ReconcileLocationAsync(divergentLocation.Id);
        var divergentCatalogPath = Path.Combine(_root, "logical-catalog-divergent.json");
        var divergentCatalogJson = JsonNode.Parse(File.ReadAllText(catalogPath))!.AsObject();
        divergentCatalogJson["game_root"] = divergentGame;
        File.WriteAllText(divergentCatalogPath, divergentCatalogJson.ToJsonString());
        library.ImportLogicalCatalogs(new Dictionary<string, DatCatalog>
        {
            [location.Id] = catalog,
            [divergentLocation.Id] = DatCatalog.Load(divergentCatalogPath, divergentGame),
        });
        Assert.Equal(new LogicalPathProgress(1, 0), library.LogicalPathProgressForNodes([bastok.Id]));
        Assert.Equal(new LogicalPathProgress(1, 0), library.LogicalPathLibraryProgressForNodes([bastok.Id]));
        var mixedPreview = library.EnhancementQueuePreview();
        Assert.Equal(2, mixedPreview.SelectedSourceCount);
        Assert.Equal(1, mixedPreview.ReusableSourceCount);
        Assert.Equal(1, mixedPreview.QueuedSourceCount);
        var mixedQueue = library.QueueSelectedEnhancements();
        Assert.Equal(2, mixedQueue.SelectedSourceCount);
        Assert.Equal(1, mixedQueue.ReusableSourceCount);
        Assert.Equal(1, mixedQueue.QueuedSourceCount);
        Assert.Equal(0, mixedQueue.CompletedSourceCount);

        library.ClearLogicalSelections();
        Assert.Equal(0, library.SelectionSummary().SelectedPathCount);
        Assert.False(Assert.Single(library.LogicalNodes()).Selected);
    }

    [Fact]
    public async Task BastokFourZoneSelectionCollapsesToCanonicalRepublicParent()
    {
        var mappings = Enumerable.Range(1, 4).ToDictionary(
            index => index - 1,
            index => (Volume: 1, Folder: 1, File: index));
        var game = CreateGame("bastok-hierarchy", mappings);
        var paths = Enumerable.Range(1, 4).Select(index => $"ROM/1/{index}.DAT").ToArray();
        var catalogPath = Path.Combine(_root, "bastok-hierarchy.json");
        var collections = new List<object>
        {
            new
            {
                id = "region:bastok-city", family = "environment", kind = "region",
                label = "Bastok city scenery", diagnostic = false, dat_count = 4,
                blocked_dat_count = 0, texture_count = 4, eligible_texture_count = 4, dat_paths = paths,
            },
        };
        collections.AddRange(paths.Select((path, index) => (object)new
        {
            id = $"zone:bastok-{index + 1}", family = "environment", kind = "zone-scenery",
            label = $"Bastok zone {index + 1}", diagnostic = false, dat_count = 1,
            blocked_dat_count = 0, texture_count = 1, eligible_texture_count = 1,
            dat_paths = new[] { path },
        }));
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 4 },
            entries = paths.Select(path => new
            {
                relative_path = path, workflow_status = "analyzable",
                client_usage_status = "table-referenced", category = "zone-scenery",
                eligible_texture_count = 1,
            }).ToArray(),
            collections_schema_version = 1,
            collection_families = new[] { new { id = "environment", label = "Environment" } },
            collections,
        }));
        using var library = new FederatedLibrary(Path.Combine(_root, "bastok-hierarchy-library"));
        var location = library.RegisterLocation("Bastok", game);
        await library.ReconcileLocationAsync(location.Id);
        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));

        var world = Assert.Single(library.LogicalNodes());
        var republic = Assert.Single(library.LogicalNodes(world.Id));
        library.SetLogicalSelection(republic.Id, true);
        var summary = library.SelectionSummary();

        Assert.Equal("World areas", world.Label);
        Assert.Equal("Republic of Bastok", republic.Label);
        Assert.Equal(4, library.LogicalNodes(republic.Id).Count);
        Assert.Equal(4, summary.SelectedPathCount);
        Assert.Contains("Republic of Bastok", summary.CollapsedLabels);
        Assert.DoesNotContain(summary.CollapsedLabels, label => label.StartsWith("Bastok zone", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RomOneThirtyFiveScanPolicyPersistsAllProtectedKeepOriginalIntents()
    {
        var game = CreateGame("rom-1-35-policy", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 35),
        });
        var source = Path.Combine(game, "ROM", "1", "35.DAT");
        var catalogPath = Path.Combine(_root, "rom-1-35-policy-catalog.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 1 },
            entries = new[]
            {
                new
                {
                    relative_path = "ROM/1/35.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "zone-scenery",
                    eligible_texture_count = 62,
                },
            },
            collections_schema_version = 1,
            collection_families = new[] { new { id = "environment", label = "Environment" } },
            collections = new[]
            {
                new
                {
                    id = "zone:bastok-markets", family = "environment", kind = "zone-scenery",
                    label = "Bastok Markets", diagnostic = false, dat_count = 1,
                    blocked_dat_count = 0, texture_count = 65, eligible_texture_count = 62,
                    dat_paths = new[] { "ROM/1/35.DAT" },
                },
            },
        }));
        var libraryRoot = Path.Combine(_root, "rom-1-35-policy-library");
        using (var library = new FederatedLibrary(libraryRoot))
        {
            var location = library.RegisterLocation("AltanaXI", game);
            await library.ReconcileLocationAsync(location.Id);
            library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));
            library.SetLogicalSelection("zone:bastok-markets", true);
            library.QueueSelectedEnhancements();
            var item = Assert.Single(library.NextEnhancementBatch());
            var reportPath = Path.Combine(_root, "rom-1-35-analysis-report.json");
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new
            {
                analysis_succeeded = true,
                source_hash_matches = true,
                source_sha256_actual = FileHash.Sha256(source),
                counts = new { recognized_textures = 66, ignored_original = 1 },
                policy_routing = new
                {
                    profile_set_id = "ffxi-empirical-all-textures",
                    profile_set_version = 3,
                    profile_set_sha256 = new string('a', 64),
                    action_counts = new Dictionary<string, int>
                    {
                        ["enhance"] = 62,
                        ["keep-original"] = 4,
                    },
                },
                categories = new
                {
                    @protected = new[]
                    {
                        new { block_index = 560, texture_name = "effect  light", policy_action = "keep-original" },
                        new { block_index = 566, texture_name = "effect  light2", policy_action = "keep-original" },
                        new { block_index = 674, texture_name = "effect  light", policy_action = "keep-original" },
                    },
                    ignored_original = new[]
                    {
                        new { block_index = 900, texture_name = "shiplt  lt", policy_action = "keep-original" },
                    },
                    unsupported_processing = Array.Empty<object>(),
                },
            }));

            var policy = library.PersistEnhancementScanPolicy(item, reportPath);

            Assert.Equal(66, policy.RecognizedTextureCount);
            Assert.Equal(62, policy.EnhanceTextureCount);
            Assert.Equal(1, policy.IgnoredOriginalTextureCount);
            Assert.Equal(0, policy.UnsupportedTextureCount);
            Assert.Equal([560, 566, 674, 900], policy.KeepOriginalIntents.Select(intent => intent.BlockIndex));
            Assert.All(policy.KeepOriginalIntents, intent => Assert.True(intent.KeepOriginal));

            var originalReport = File.ReadAllText(reportPath);
            var unsupportedReport = JsonNode.Parse(originalReport)!.AsObject();
            unsupportedReport["counts"]!["recognized_textures"] = 67;
            unsupportedReport["policy_routing"]!["action_counts"]!["unsupported"] = 1;
            unsupportedReport["categories"]!["unsupported_processing"]!.AsArray().Add(new JsonObject
            {
                ["block_index"] = 777,
                ["texture_name"] = "codec   index4",
                ["policy_action"] = "unsupported",
            });
            File.WriteAllText(reportPath, unsupportedReport.ToJsonString());
            var withUnsupported = library.PersistEnhancementScanPolicy(item, reportPath);
            Assert.Equal(1, withUnsupported.UnsupportedTextureCount);
            Assert.Contains(withUnsupported.KeepOriginalIntents, intent => intent.BlockIndex == 777);

            File.WriteAllText(reportPath, originalReport);
            library.PersistEnhancementScanPolicy(item, reportPath);
        }

        using var reopened = new FederatedLibrary(libraryRoot);
        var persisted = Assert.Single(reopened.NextEnhancementBatch()).ScanPolicy;
        Assert.NotNull(persisted);
        Assert.Equal([560, 566, 674, 900], persisted.KeepOriginalIntents.Select(intent => intent.BlockIndex));
    }

    [Fact]
    public async Task SupportedEffectsAndOtherStaySeparateAndUnchangedCatalogReimportPreservesIntent()
    {
        var game = CreateGame("everything-preset", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
            [1] = (1, 1, 2),
            [2] = (1, 1, 3),
            [3] = (1, 1, 4),
        });
        var catalogPath = Path.Combine(_root, "everything-preset-catalog.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 4 },
            entries = new object[]
            {
                new
                {
                    relative_path = "ROM/1/1.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "zone-scenery",
                    eligible_texture_count = 1,
                },
                new
                {
                    relative_path = "ROM/1/2.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "ui",
                    eligible_texture_count = 1,
                },
                new
                {
                    relative_path = "ROM/1/3.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "effect",
                    eligible_texture_count = 1,
                },
                new
                {
                    relative_path = "ROM/1/4.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "animation",
                    eligible_texture_count = 1,
                },
            },
            collections_schema_version = 1,
            collection_families = new[] { new { id = "diagnostic", label = "All content" } },
            collections = new[]
            {
                new
                {
                    id = "preset:everything-restorable", family = "diagnostic", kind = "preset",
                    label = "Everything enhanceable", diagnostic = true, dat_count = 4,
                    blocked_dat_count = 3, texture_count = 4, eligible_texture_count = 4,
                    dat_paths = new[] { "ROM/1/1.DAT", "ROM/1/2.DAT", "ROM/1/3.DAT", "ROM/1/4.DAT" },
                },
            },
        }));
        var catalog = DatCatalog.Load(catalogPath, game);
        using var library = new FederatedLibrary(Path.Combine(_root, "everything-preset-library"));
        var location = library.RegisterLocation("Everything", game);
        await library.ReconcileLocationAsync(location.Id);
        library.ImportLogicalCatalog(catalog);

        var families = library.LogicalNodes().ToDictionary(node => node.Id);
        Assert.Equal(3, families.Count);
        Assert.Single(library.LogicalNodes("family:environment"));
        var other = library.LogicalNodes("family:other");
        Assert.Single(other);
        var effectsFamily = families["family:effects"];
        var effects = Assert.Single(library.LogicalNodes("family:effects"));
        Assert.Equal("identity:effect", effects.Id);
        Assert.Equal(2, effects.MemberPathCount);
        library.SetLogicalSelections(
            families.Values.Where(node => node.Id != "family:other").Select(node => node.Id).ToArray(),
            true);
        Assert.Equal(3, library.SelectionSummary().SelectedPathCount);
        Assert.Equal(3, library.QueueSelectedEnhancements().QueuedSourceCount);
        Assert.All(library.NextEnhancementBatch(), item =>
            Assert.Equal(EnhancementPolicies.Default, item.PolicyMode));

        library.ImportLogicalCatalog(catalog);

        Assert.Equal(3, library.SelectionSummary().SelectedPathCount);
        Assert.True(Assert.Single(library.LogicalNodes("family:environment")).Selected);
        Assert.All(library.LogicalNodes("family:other"), node => Assert.False(node.Selected));
        Assert.True(Assert.Single(library.LogicalNodes(effectsFamily.Id)).Selected);
        Assert.Equal(3, library.QueueSelectedEnhancements().QueuedSourceCount);
        Assert.Equal(3, library.NextEnhancementBatch().Count);
    }

    [Fact]
    public async Task PackLeavesOutADamagedTextureUntilItIsMadeAgain()
    {
        var game = CreateGame("damaged", new Dictionary<int, (int Volume, int Folder, int File)> { [0] = (1, 1, 1) });
        using var library = new FederatedLibrary(Path.Combine(_root, "damaged-library"));
        var location = library.RegisterLocation("Damaged", game);
        var goodFile = Path.Combine(_root, "good.dat");
        var badFile = Path.Combine(_root, "bad.dat");
        File.WriteAllBytes(goodFile, [1, 2, 3]);
        File.WriteAllBytes(badFile, [4, 5, 6]);
        var good = await library.PutObjectAsync(goodFile);
        var bad = await library.PutObjectAsync(badFile);
        var candidates = new[]
        {
            new PackViewCandidate(location.Id, "ROM/1/1.DAT", good.Sha256),
            new PackViewCandidate(location.Id, "ROM/1/2.DAT", bad.Sha256),
        };
        var whole = await library.MaterializeLocationPackViewAsync(location.Id, candidates);
        Assert.Equal(0, whole.DamagedTextureCount);
        File.WriteAllBytes(bad.Path, [0, 0, 0, 0]);

        var partial = await library.MaterializeLocationPackViewAsync(location.Id, candidates);
        var folder = Path.Combine(partial.GenerationRoot, "Texture Lab - Damaged", "ROM", "1");
        Assert.Equal(1, partial.DamagedTextureCount);
        Assert.True(File.Exists(Path.Combine(folder, "1.DAT")));
        Assert.False(File.Exists(Path.Combine(folder, "2.DAT")));
        // Otherwise every synchronization would build the same pack again.
        Assert.True(library.CurrentLocationPackMatchesCandidates(location.Id, candidates));

        await library.PutObjectAsync(badFile);
        Assert.False(library.CurrentLocationPackMatchesCandidates(location.Id, candidates));
        var repaired = await library.MaterializeLocationPackViewAsync(location.Id, candidates);
        Assert.Equal(0, repaired.DamagedTextureCount);
        Assert.Equal([4, 5, 6], File.ReadAllBytes(
            Path.Combine(repaired.GenerationRoot, "Texture Lab - Damaged", "ROM", "1", "2.DAT")));

        // A power cut can leave the pointer full of zeros.
        var pointer = Path.Combine(library.ViewRoot, "locations", location.Id, "current.json");
        File.WriteAllBytes(pointer, new byte[200]);
        Assert.Null(library.CurrentPackGenerationRoot(location.Id));
        Assert.False(library.CurrentLocationPackMatchesCandidates(location.Id, candidates));
        await library.MaterializeLocationPackViewAsync(location.Id, candidates);
        Assert.True(library.CurrentLocationPackMatchesCandidates(location.Id, candidates));
    }

    [Fact]
    public async Task CopiedLibraryUsesItsOwnPackAndRemovedGamesLeaveNone()
    {
        var game = CreateGame("copied", new Dictionary<int, (int Volume, int Folder, int File)> { [0] = (1, 1, 1) });
        var originalRoot = Path.Combine(_root, "original-library");
        var copyRoot = Path.Combine(_root, "copied-library");
        string id;
        string generation;
        using (var library = new FederatedLibrary(originalRoot))
        {
            id = library.RegisterLocation("Copied", game).Id;
            var file = Path.Combine(_root, "copied.dat");
            File.WriteAllBytes(file, [1, 2, 3]);
            var candidates = new[] { new PackViewCandidate(id, "ROM/1/1.DAT", (await library.PutObjectAsync(file)).Sha256) };
            var first = await library.MaterializeLocationPackViewAsync(id, candidates);
            await library.MaterializeLocationPackViewAsync(id, candidates);
            generation = (await library.MaterializeLocationPackViewAsync(id, candidates)).GenerationRoot;
            library.PruneSupersededLocationGenerations(id, generation);
            Assert.False(Directory.Exists(first.GenerationRoot));
            Assert.Equal((2L, 2L), PackRows(library));
        }
        foreach (var file in Directory.EnumerateFiles(originalRoot, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(copyRoot, Path.GetRelativePath(originalRoot, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }

        using var copied = new FederatedLibrary(copyRoot);
        Assert.Equal(Path.Combine(copyRoot, Path.GetRelativePath(originalRoot, generation)),
            copied.CurrentPackGenerationRoot(id));
        copied.SetLocationEnabled(id, false);
        copied.RemoveLocation(id);
        Assert.False(Directory.Exists(Path.Combine(copied.ViewRoot, "generations", id)));
        Assert.False(Directory.Exists(Path.Combine(copied.ViewRoot, "locations", id)));
        Assert.Equal((0L, 0L), PackRows(copied));
        Assert.True(Directory.Exists(generation));
    }

    private static (long Generations, long Members) PackRows(FederatedLibrary library)
    {
        using var connection = new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False");
        connection.Open();
        long Count(string table)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table};";
            return (long)command.ExecuteScalar()!;
        }
        return (Count("pack_generations"), Count("pack_membership"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedResetIsFinishedAtTheNextOpen(bool committed)
    {
        var root = FederatedLibrary.DefaultRoot(Path.Combine(_root, $"interrupted-{committed}"));
        var game = CreateGame($"interrupted-game-{committed}",
            new Dictionary<int, (int Volume, int Folder, int File)> { [0] = (1, 1, 1) });
        var quarantine = Path.Combine(root, "reset-quarantine", Guid.NewGuid().ToString("N"));
        string id;
        string generation;
        LibraryObject stored;
        using (var library = new FederatedLibrary(root))
        {
            id = library.RegisterLocation("Interrupted", game).Id;
            var file = Path.Combine(_root, "interrupted.dat");
            File.WriteAllBytes(file, [1, 2, 3]);
            stored = await library.PutObjectAsync(file);
            generation = (await library.MaterializeLocationPackViewAsync(
                id, [new PackViewCandidate(id, "ROM/1/1.DAT", stored.Sha256)])).GenerationRoot;
            Directory.CreateDirectory(quarantine);
            Directory.Move(library.ObjectRoot, Path.Combine(quarantine, "d-00"));
            Directory.Move(Path.Combine(library.ViewRoot, "generations"), Path.Combine(quarantine, "d-01"));
            Directory.Move(Path.Combine(library.ViewRoot, "locations"), Path.Combine(quarantine, "d-02"));
            if (committed)
            {
                using var connection = new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False");
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM pack_membership; DELETE FROM pack_generations;";
                command.ExecuteNonQuery();
            }
        }

        using var reopened = new FederatedLibrary(root);

        for (var wait = 0; committed && Directory.Exists(quarantine) && wait < 100; wait++) await Task.Delay(50);
        Assert.False(Directory.Exists(quarantine));
        Assert.Equal(!committed, File.Exists(stored.Path));
        Assert.Equal(committed ? null : generation, reopened.CurrentPackGenerationRoot(id));
    }

    [Fact]
    public async Task PackBuildRejectsAlteredObjectsAndPrunesSupersededGenerations()
    {
        var game = CreateGame("verify-cache", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
            [1] = (1, 1, 2),
        });
        using var library = new FederatedLibrary(Path.Combine(_root, "verify-library"));
        var location = library.RegisterLocation("PromathiaXI", game);
        var savedDat = Path.Combine(_root, "verify-saved.dat");
        File.WriteAllBytes(savedDat, [9, 9, 9, 9]);
        var saved = await library.PutObjectAsync(savedDat);
        var candidates = new[] { new PackViewCandidate(location.Id, "ROM/1/1.DAT", saved.Sha256) };

        var first = await library.MaterializeLocationPackViewAsync(location.Id, candidates);
        var second = await library.MaterializeLocationPackViewAsync(location.Id, candidates);
        var third = await library.MaterializeLocationPackViewAsync(location.Id, candidates);

        // Materialization alone never reclaims a generation that XIPivot might still be using.
        var generationsRoot = Path.Combine(library.ViewRoot, "generations", location.Id);
        Assert.Equal(3, new DirectoryInfo(generationsRoot).GetDirectories().Length);
        library.PruneSupersededLocationGenerations(location.Id, second.GenerationRoot);

        // The explicitly attached generation and the newest prepared generation survive. Once the
        // newest generation is attached, the former target becomes its one rollback generation.
        Assert.True(Directory.Exists(third.GenerationRoot));
        Assert.True(Directory.Exists(second.GenerationRoot));
        Assert.False(Directory.Exists(first.GenerationRoot));
        Assert.Equal(2, new DirectoryInfo(generationsRoot).GetDirectories().Length);
        library.PruneSupersededLocationGenerations(location.Id, third.GenerationRoot);
        Assert.True(Directory.Exists(second.GenerationRoot));

        // An object whose bytes and size changed is caught even though it was verified before.
        var objectPath = Path.Combine(library.ObjectRoot, saved.Sha256[..2], saved.Sha256);
        File.WriteAllBytes(objectPath, [7, 7, 7, 7, 7, 7]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            library.MaterializeLocationPackViewAsync(location.Id, candidates));

        // Forgetting the cached verifications also catches a same-size, same-stamp substitution.
        var stamp = new FileInfo(objectPath).LastWriteTimeUtc;
        File.WriteAllBytes(objectPath, [1, 1, 1, 1]);
        File.SetLastWriteTimeUtc(objectPath, stamp);
        library.ForgetObjectVerifications();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            library.MaterializeLocationPackViewAsync(location.Id, candidates));
    }

    [Fact]
    public async Task DeepVerificationCatchesSameSizeSameStampObjectChanges()
    {
        var game = CreateGame("deep-verify", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(Path.Combine(_root, "deep-verify-library"));
        var location = library.RegisterLocation("Deep verify", game);
        var savedDat = Path.Combine(_root, "deep-verify-saved.dat");
        File.WriteAllBytes(savedDat, [1, 2, 3, 4]);
        var saved = await library.PutObjectAsync(savedDat);
        await library.MaterializeLocationPackViewAsync(location.Id,
            [new PackViewCandidate(location.Id, "ROM/1/1.DAT", saved.Sha256)]);

        var passed = await library.DeepVerifyLibraryObjectsAsync();
        Assert.Equal(1, passed.ObjectCount);
        Assert.Equal(4, passed.ByteCount);

        var objectPath = Path.Combine(library.ObjectRoot, saved.Sha256[..2], saved.Sha256);
        var stamp = new FileInfo(objectPath).LastWriteTimeUtc;
        File.WriteAllBytes(objectPath, [4, 3, 2, 1]);
        File.SetLastWriteTimeUtc(objectPath, stamp);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            library.DeepVerifyLibraryObjectsAsync());
    }

    [Fact]
    public async Task RepresentativeSourcesBalanceTheFullFurnitureAndObjectScope()
    {
        var mappings = Enumerable.Range(1, 12).ToDictionary(
            file => file - 1,
            file => (Volume: 1, Folder: 1, File: file));
        var game = CreateGame("comparison-scope", mappings);
        var furniturePaths = Enumerable.Range(1, 6).Select(file => $"ROM/1/{file}.DAT").ToArray();
        var objectPaths = Enumerable.Range(7, 6).Select(file => $"ROM/1/{file}.DAT").ToArray();
        var catalogPath = Path.Combine(_root, "comparison-scope-catalog.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 12 },
            entries = furniturePaths.Select(path => new
            {
                relative_path = path, workflow_status = "analyzable",
                client_usage_status = "table-referenced", category = "furniture",
                eligible_texture_count = 1,
            }).Concat(objectPaths.Select(path => new
            {
                relative_path = path, workflow_status = "analyzable",
                client_usage_status = "table-referenced", category = "object",
                eligible_texture_count = 1,
            })).ToArray(),
            collections_schema_version = 1,
            collection_families = new[]
            {
                new { id = "furniture-and-objects", label = "Furniture and world objects" },
            },
            collections = new[]
            {
                new
                {
                    id = "identity:furniture", family = "furniture-and-objects", kind = "identity",
                    label = "Furniture", diagnostic = false, dat_count = 6, blocked_dat_count = 0,
                    texture_count = 6, eligible_texture_count = 6, dat_paths = furniturePaths,
                },
                new
                {
                    id = "identity:object", family = "furniture-and-objects", kind = "identity",
                    label = "World objects", diagnostic = false, dat_count = 6, blocked_dat_count = 0,
                    texture_count = 6, eligible_texture_count = 6, dat_paths = objectPaths,
                },
            },
        }));
        using var library = new FederatedLibrary(Path.Combine(_root, "comparison-scope-library"));
        var location = library.RegisterLocation("Comparison", game);
        await library.ReconcileLocationAsync(location.Id);
        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));

        var first = library.RepresentativeSources(
            ["identity:furniture", "identity:object"], 10);
        var second = library.RepresentativeSources(
            ["identity:furniture", "identity:object"], 10);

        Assert.Equal(10, first.Count);
        Assert.Equal(5, first.Count(source => furniturePaths.Contains(source.RelativePath)));
        Assert.Equal(5, first.Count(source => objectPaths.Contains(source.RelativePath)));
        Assert.Equal(first.Select(source => source.RelativePath), second.Select(source => source.RelativePath));
        Assert.All(first, source =>
        {
            Assert.False(source.IsWorldArea);
            Assert.True(source.IsFurnitureOrWorldObject);
        });

        library.SetLogicalSelection("family:furniture-and-objects", true);
        library.QueueSelectedEnhancements();
        Assert.All(library.NextEnhancementBatch(), item =>
        {
            Assert.True(item.IsFurnitureOrWorldObject);
            Assert.False(item.IsWorldArea);
        });
    }

    [Fact]
    public async Task RepresentativeWorldSourceCarriesEnhanceRoutingContextIntoPreviewManifest()
    {
        var game = CreateGame("preview-routing-context", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 62),
        });
        var relativePath = "ROM/1/62.DAT";
        var catalogPath = Path.Combine(_root, "preview-routing-context-catalog.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 1 },
            entries = new[]
            {
                new
                {
                    relative_path = relativePath, workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "zone-scenery",
                    eligible_texture_count = 2,
                },
            },
            collections_schema_version = 1,
            collection_families = new[] { new { id = "environment", label = "World areas" } },
            collections = new[]
            {
                new
                {
                    id = "zone-interior:bastok-markets", family = "environment", kind = "zone-interior",
                    label = "Bastok Markets interiors", diagnostic = false, dat_count = 1,
                    blocked_dat_count = 0, texture_count = 2, eligible_texture_count = 2,
                    dat_paths = new[] { relativePath },
                },
            },
        }));
        using var library = new FederatedLibrary(Path.Combine(_root, "preview-routing-context-library"));
        var location = library.RegisterLocation("Preview routing", game);
        await library.ReconcileLocationAsync(location.Id);
        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));

        var source = Assert.Single(library.RepresentativeSources("zone-interior:bastok-markets", 1));
        Assert.Equal("Bastok Markets interiors", source.SampleCategory);
        // Custom Models samples carry their own curated categories; the routing facts must match.
        Assert.Equal(source with { SampleCategory = string.Empty },
            Assert.Single(library.CustomModelSampleSources([relativePath])));
        Assert.Empty(library.CustomModelSampleSources([relativePath, "ROM/1/63.DAT"]));
        library.SetLocationEnabled(location.Id, false);
        Assert.Empty(library.CustomModelSampleSources([relativePath]));
        library.SetLocationEnabled(location.Id, true);
        Assert.True(source.IsWorldArea);
        Assert.False(source.IsFurnitureOrWorldObject);

        library.SetLogicalSelection("family:environment", true);
        library.QueueSelectedEnhancements();
        var enhance = Assert.Single(library.NextEnhancementBatch());
        Assert.Equal(source.IsWorldArea, enhance.IsWorldArea);
        Assert.Equal(source.IsFurnitureOrWorldObject, enhance.IsFurnitureOrWorldObject);

        using var preview = AppearancePreviewWorkspace.Create(
            Path.Combine(_root, "preview-routing-context-runtime"), game);
        var entry = preview.Store.AddEntry(preview.Project, source.SourcePath);
        var manifest = preview.Store.WriteEntryJobManifest(preview.Project, entry, source);
        Assert.Equal(enhance.IsWorldArea, manifest.IsWorldArea);
        Assert.Equal(enhance.IsFurnitureOrWorldObject, manifest.IsFurnitureOrWorldObject);

        using var saved = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(entry.WorkspacePath, "job.json")));
        Assert.True(saved.RootElement.GetProperty("isWorldArea").GetBoolean());
        Assert.False(saved.RootElement.GetProperty("isFurnitureOrWorldObject").GetBoolean());
    }

    [Fact]
    public async Task QueuePreviewReportsRemainingWorkWithoutWritingTheQueue()
    {
        var game = CreateGame("preview", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
            [1] = (1, 1, 2),
        });
        var catalogPath = Path.Combine(_root, "preview-catalog.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 2 },
            entries = new[]
            {
                new
                {
                    relative_path = "ROM/1/1.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "zone-scenery",
                    eligible_texture_count = 1,
                },
                new
                {
                    relative_path = "ROM/1/2.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "zone-scenery",
                    eligible_texture_count = 1,
                },
            },
            collections_schema_version = 1,
            collection_families = new[] { new { id = "world", label = "World areas" } },
            collections = new[]
            {
                new
                {
                    id = "zone:republic-of-bastok", family = "world", kind = "world-area",
                    label = "Republic of Bastok", diagnostic = false, dat_count = 2,
                    blocked_dat_count = 0, texture_count = 2, eligible_texture_count = 2,
                    dat_paths = new[] { "ROM/1/1.DAT", "ROM/1/2.DAT" },
                },
            },
        }));
        using var library = new FederatedLibrary(Path.Combine(_root, "preview-library"));
        var location = library.RegisterLocation("PromathiaXI", game);
        await library.ReconcileLocationAsync(location.Id);
        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));
        foreach (var node in library.LogicalNodes())
        {
            library.SetLogicalSelection(node.Id, true);
        }

        var preview = library.EnhancementQueuePreview();
        var queued = library.QueueSelectedEnhancements();

        Assert.Equal(queued.SelectedSourceCount, preview.SelectedSourceCount);
        Assert.Equal(queued.ReusableSourceCount, preview.ReusableSourceCount);
        Assert.Equal(queued.QueuedSourceCount, preview.QueuedSourceCount);
        Assert.True(preview.SelectedSourceCount > 0);

        // A preview taken after the queue exists still reports the same remaining work, and taking
        // it never changes what is stored.
        var afterQueue = library.EnhancementQueuePreview();
        Assert.Equal(queued.QueuedSourceCount, afterQueue.QueuedSourceCount);
        Assert.Equal(queued.SelectedSourceCount, afterQueue.SelectedSourceCount);

        // A failure remains part of the visible remaining work so the Enhance button can reset and
        // retry it. Failed does not mean finished.
        var failedItem = Assert.Single(library.NextEnhancementBatch(1));
        library.MarkEnhancementFailed(failedItem, "Synthetic failure");
        var afterFailure = library.EnhancementQueuePreview();
        Assert.Equal(queued.QueuedSourceCount, afterFailure.QueuedSourceCount);
        Assert.Equal(1, afterFailure.FailedSourceCount);
        Assert.Equal(0, afterFailure.ReusableSourceCount);
        Assert.True(library.SelectionMatchesPendingEnhancementQueue());
        var failure = library.LatestEnhancementFailure();
        Assert.NotNull(failure);
        Assert.Equal(failedItem.RelativePath, failure.RelativePath);
        Assert.Equal("Synthetic failure", failure.Error);

        library.QueueSelectedEnhancements();
        Assert.Null(library.LatestEnhancementFailure());

        // Closing the WPF window used to clear the logical selection while leaving the durable
        // queue intact. A restart must still surface that stored work as the resumable plan.
        library.ClearLogicalSelections();
        var afterRestart = library.EnhancementQueuePreview();
        Assert.Equal(queued.SelectedSourceCount, afterRestart.SelectedSourceCount);
        Assert.Equal(queued.QueuedSourceCount, afterRestart.QueuedSourceCount);
        Assert.Equal(0, afterRestart.FailedSourceCount);
        Assert.False(library.SelectionMatchesPendingEnhancementQueue());

        var interruptedItem = Assert.Single(library.NextEnhancementBatch(1));
        library.MarkEnhancementFailed(interruptedItem, "Interrupted failure");
        var interrupted = library.EnhancementQueuePreview();
        Assert.Equal(queued.SelectedSourceCount, interrupted.SelectedSourceCount);
        Assert.Equal(queued.QueuedSourceCount - 1, interrupted.QueuedSourceCount);
        Assert.Equal(1, interrupted.FailedSourceCount);
        Assert.Equal("Interrupted failure", library.LatestEnhancementFailure()!.Error);

        var resumed = library.ResumePendingEnhancements();
        Assert.Equal(queued.QueuedSourceCount, resumed.QueuedSourceCount);
        Assert.Equal(0, resumed.FailedSourceCount);

        Assert.Equal(queued.SelectedSourceCount, library.DiscardPendingEnhancements());
        Assert.Equal(0, library.PendingEnhancementQueue().SelectedSourceCount);
    }

    [Fact]
    public async Task RaceAndWearableEquipmentMembershipOverlapWithoutDuplicatingEnhanceWork()
    {
        var races = new[] { "hume", "elvaan", "tarutaru", "mithra", "galka" };
        var slots = new[] { "head", "body", "hands", "legs", "feet" };
        var racePaths = races.ToDictionary(
            race => race,
            race => new List<string>(),
            StringComparer.Ordinal);
        var slotPaths = slots.ToDictionary(
            slot => slot,
            slot => new List<string>(),
            StringComparer.Ordinal);
        var allPaths = new List<string>();
        string AddPath()
        {
            var path = $"ROM/1/{allPaths.Count + 1}.DAT";
            allPaths.Add(path);
            return path;
        }
        foreach (var race in races)
        {
            racePaths[race].Add(AddPath());
            foreach (var slot in slots)
            {
                var path = AddPath();
                racePaths[race].Add(path);
                slotPaths[slot].Add(path);
            }
        }
        var humeElvaanHead = AddPath();
        racePaths["hume"].Add(humeElvaanHead);
        racePaths["elvaan"].Add(humeElvaanHead);
        slotPaths["head"].Add(humeElvaanHead);
        var mithraGalkaMixed = AddPath();
        racePaths["mithra"].Add(mithraGalkaMixed);
        racePaths["galka"].Add(mithraGalkaMixed);
        slotPaths["head"].Add(mithraGalkaMixed);
        var mainWeapon = AddPath();
        var subWeapon = AddPath();
        var rangeWeapon = AddPath();
        var additionalCharacterIdentity = AddPath();
        var equipmentPaths = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["main"] = [mainWeapon, mithraGalkaMixed],
            ["sub"] = [subWeapon],
            ["range"] = [rangeWeapon],
        };
        foreach (var slot in slots)
        {
            equipmentPaths[slot] = slotPaths[slot].ToArray();
        }

        var game = CreateGame("race-wearable-membership",
            Enumerable.Range(0, allPaths.Count).ToDictionary(index => index, index => (1, 1, index + 1)));
        var catalogPath = Path.Combine(_root, "race-wearable-membership.json");
        var collections = new List<object>();
        foreach (var race in races)
        {
            var paths = racePaths[race].ToArray();
            collections.Add(new
            {
                id = $"race:{race}", family = "playable-characters", kind = "playable-race",
                label = char.ToUpperInvariant(race[0]) + race[1..] + " characters", diagnostic = false,
                dat_count = paths.Length, blocked_dat_count = 0, texture_count = paths.Length,
                eligible_texture_count = paths.Length, dat_paths = paths,
            });
        }
        foreach (var (slot, paths) in equipmentPaths)
        {
            collections.Add(new
            {
                id = $"equipment:{slot}", family = "equipment", kind = "equipment-slot",
                label = char.ToUpperInvariant(slot[0]) + slot[1..] + " equipment appearances",
                diagnostic = false, dat_count = paths.Length, blocked_dat_count = 0,
                texture_count = paths.Length, eligible_texture_count = paths.Length, dat_paths = paths,
            });
        }
        collections.Add(new
        {
            id = "identity:character-model", family = "playable-characters", kind = "identity",
            label = "All character models", diagnostic = false, dat_count = allPaths.Count,
            blocked_dat_count = 0, texture_count = allPaths.Count, eligible_texture_count = allPaths.Count,
            dat_paths = allPaths.ToArray(),
        });
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = allPaths.Count },
            entries = allPaths.Select(path => new
            {
                relative_path = path,
                workflow_status = "analyzable",
                client_usage_status = "table-referenced",
                category = "character-model",
                texture_count = 1,
                eligible_texture_count = 1,
                protected_texture_count = 0,
                unsupported_processing_texture_count = 0,
            }),
            collections_schema_version = 1,
            collection_families = new[]
            {
                new { id = "playable-characters", label = "Playable characters" },
                new { id = "equipment", label = "Equipment" },
            },
            collections,
        }));
        using var library = new FederatedLibrary(Path.Combine(_root, "race-wearable-membership-library"));
        var location = library.RegisterLocation("Promathia", game);
        await library.ReconcileLocationAsync(location.Id);
        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));

        var characterNodes = library.LogicalNodes("family:playable-characters");
        Assert.Equal(
            races.Select(race => $"race:{race}").OrderBy(id => id, StringComparer.Ordinal),
            characterNodes.Where(row => row.Kind == "playable-race")
                .Select(row => row.Id).OrderBy(id => id, StringComparer.Ordinal));
        Assert.DoesNotContain(characterNodes, row => row.Id == "identity:character-model");
        foreach (var race in races)
        {
            Assert.Equal(
                new[] { "Base character", "Body", "Feet", "Hands", "Head", "Legs" },
                library.LogicalNodes($"race:{race}").Select(row => row.Label)
                    .OrderBy(label => label, StringComparer.Ordinal));
        }
        var equipmentNodes = library.LogicalNodes("family:equipment");
        Assert.Equal(new[] { "equipment:main", "equipment:range", "equipment:sub" },
            equipmentNodes.Select(row => row.Id).OrderBy(id => id, StringComparer.Ordinal));
        Assert.DoesNotContain(equipmentNodes, row => slots.Contains(row.Id.Split(':')[1]));
        Assert.Contains(DatCatalog.Load(catalogPath, game).Collections,
            row => row.Id == "equipment:body" && row.DatPaths.Count == races.Length);
        Assert.Contains(DatCatalog.Load(catalogPath, game).Collections,
            row => row.Id == "identity:character-model" && row.DatPaths.Count == allPaths.Count);

        library.SetLogicalSelection("race:hume", true);
        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));
        Assert.All(library.LogicalNodes("race:hume"), row => Assert.True(row.Selected));
        library.ClearLogicalSelections();

        library.SetLogicalSelection("race:hume:head", true);
        Assert.Null(Assert.Single(library.LogicalNodes("family:playable-characters"),
            row => row.Id == "race:hume").Selected);
        Assert.Null(Assert.Single(library.LogicalNodes(),
            row => row.Id == "family:playable-characters").Selected);

        library.SetLogicalSelection("race:hume", true);
        Assert.Equal(racePaths["hume"].Count, library.SelectionSummary().SelectedPathCount);
        Assert.DoesNotContain(library.NextEnhancementBatch(), row => row.RelativePath == mainWeapon);

        library.ClearLogicalSelections();
        library.SetLogicalSelection("family:playable-characters", true);
        Assert.All(library.LogicalNodes("family:playable-characters")
            .Where(row => row.Kind == "playable-race"), row => Assert.True(row.Selected));
        Assert.Equal(32, library.SelectionSummary().SelectedPathCount);

        library.ClearLogicalSelections();
        library.SetLogicalSelection("race:mithra", true);
        library.SetLogicalSelection("equipment:main", true);
        var expected = racePaths["mithra"].Append(mainWeapon).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Assert.Equal(expected, library.SelectionSummary().SelectedPathCount);
        Assert.Equal(expected, library.QueueSelectedEnhancements().SelectedSourceCount);
    }

    [Fact]
    public async Task LogicalCatalogExcludesZeroEligibleMembersFromNormalSelectionAndQueue()
    {
        var game = CreateGame("logical-zero-eligible", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
            [1] = (1, 1, 2),
        });
        var catalogPath = Path.Combine(_root, "logical-zero-eligible.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 2 },
            entries = new object[]
            {
                new
                {
                    relative_path = "ROM/1/1.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "character-model",
                    texture_count = 1, eligible_texture_count = 1,
                    protected_texture_count = 0, unsupported_processing_texture_count = 0,
                },
                new
                {
                    relative_path = "ROM/1/2.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "character-model",
                    texture_count = 1, eligible_texture_count = 0,
                    protected_texture_count = 0, unsupported_processing_texture_count = 1,
                },
            },
            collections_schema_version = 1,
            collection_families = new[] { new { id = "characters", label = "Characters" } },
            collections = new[]
            {
                new
                {
                    id = "race:hume", family = "characters", kind = "playable-race",
                    label = "Hume", diagnostic = false, dat_count = 2,
                    blocked_dat_count = 0, texture_count = 2, eligible_texture_count = 1,
                    dat_paths = new[] { "ROM/1/1.DAT", "ROM/1/2.DAT" },
                },
            },
        }));
        using var library = new FederatedLibrary(Path.Combine(_root, "logical-zero-eligible-library"));
        var location = library.RegisterLocation("Altana", game);
        await library.ReconcileLocationAsync(location.Id);

        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));

        var family = Assert.Single(library.LogicalNodes());
        var hume = Assert.Single(library.LogicalNodes(family.Id));
        Assert.Equal(1, hume.MemberPathCount);
        library.SetLogicalSelection(hume.Id, true);
        var queue = library.QueueSelectedEnhancements();
        Assert.Equal(1, queue.SelectedSourceCount);
        Assert.Equal("ROM/1/1.DAT", Assert.Single(library.NextEnhancementBatch()).RelativePath);
    }

    [Fact]
    public async Task ScanPolicyFailureIsAttributedOnlyToTheOffendingDat()
    {
        var game = CreateGame("scan-policy-isolation", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
            [1] = (1, 1, 2),
        });
        var catalogPath = Path.Combine(_root, "scan-policy-isolation.json");
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = game,
            summary = new { texture_bearing_dat_files = 2 },
            entries = new[]
            {
                new
                {
                    relative_path = "ROM/1/1.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "zone-scenery",
                    eligible_texture_count = 1,
                },
                new
                {
                    relative_path = "ROM/1/2.DAT", workflow_status = "analyzable",
                    client_usage_status = "table-referenced", category = "zone-scenery",
                    eligible_texture_count = 1,
                },
            },
            collections_schema_version = 1,
            collection_families = new[] { new { id = "world", label = "World areas" } },
            collections = new[]
            {
                new
                {
                    id = "region:test", family = "world", kind = "region", label = "Test region",
                    diagnostic = false, dat_count = 2, blocked_dat_count = 0,
                    texture_count = 2, eligible_texture_count = 2,
                    dat_paths = new[] { "ROM/1/1.DAT", "ROM/1/2.DAT" },
                },
            },
        }));
        using var library = new FederatedLibrary(Path.Combine(_root, "scan-policy-isolation-library"));
        var location = library.RegisterLocation("Altana", game);
        await library.ReconcileLocationAsync(location.Id);
        library.ImportLogicalCatalog(DatCatalog.Load(catalogPath, game));
        library.SetLogicalSelection("region:test", true);
        Assert.Equal(2, library.QueueSelectedEnhancements().QueuedSourceCount);
        var runner = new CumulativeEnhancementRunner(
            library,
            new ScanNoOpIsolationWorker("ROM/1/2.DAT"));

        var result = await runner.RunNextBatchAsync(batchSize: 2);

        Assert.Equal(2, result.Attempted);
        Assert.Equal(0, result.Completed);
        Assert.Equal(1, result.Failed);
        var pending = library.PendingEnhancementQueue();
        Assert.Equal(1, pending.QueuedSourceCount);
        Assert.Equal(1, pending.FailedSourceCount);
        Assert.Equal("ROM/1/1.DAT", Assert.Single(library.NextEnhancementBatch()).RelativePath);
        var failure = Assert.IsType<EnhancementFailureDetail>(library.LatestEnhancementFailure());
        Assert.Equal("ROM/1/2.DAT", failure.RelativePath);
        Assert.Equal("The DAT contains no textures eligible for enhancement.", failure.Error);
    }

    [Fact]
    public async Task GeneratedTextureResetClearsManagedResultsButPreservesGamesAndInventory()
    {
        var projectRoot = Path.Combine(_root, "reset-project");
        var game = CreateGame("reset-game", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(FederatedLibrary.DefaultRoot(projectRoot));
        var location = library.RegisterLocation("Reset fixture", game);
        await library.ReconcileLocationAsync(location.Id);
        var generatedDat = Path.Combine(_root, "reset-generated.dat");
        File.WriteAllBytes(generatedDat, [9, 8, 7, 6]);
        var stored = await library.PutObjectAsync(generatedDat);
        var pack = await library.MaterializeLocationPackViewAsync(location.Id,
            [new PackViewCandidate(location.Id, "ROM/1/1.DAT", stored.Sha256)]);
        var cleaner = Path.Combine(projectRoot, "work", "cache", "cleaner-v1", "aa");
        Directory.CreateDirectory(cleaner);
        File.WriteAllBytes(Path.Combine(cleaner, "cached.png"), [1]);
        var runtime = Path.Combine(library.Root, "r", "unfinished");
        Directory.CreateDirectory(runtime);
        File.WriteAllBytes(Path.Combine(runtime, "resume.png"), [2]);

        Assert.Equal(Path.Combine(pack.GenerationRoot, "Texture Lab - Reset fixture"),
            library.CurrentLocationPackRoot(location.Id));
        var friendlyPackRoot = library.EnsureFriendlyLocationPackRoot(location.Id);
        Assert.Equal(Path.Combine(projectRoot, "work", "Texture Foundry Packs", "Reset fixture"),
            friendlyPackRoot);
        Assert.True((File.GetAttributes(friendlyPackRoot!) & FileAttributes.ReparsePoint) != 0);
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(library.CurrentLocationPackRoot(location.Id)!)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                new DirectoryInfo(friendlyPackRoot!).ResolveLinkTarget(returnFinalTarget: true)!.FullName)));

        var report = library.ResetAllGeneratedTextures(projectRoot);

        Assert.Equal(1, report.PackGenerationCount);
        Assert.Equal(1, report.StoredObjectFileCount);
        Assert.Equal(0, report.DeferredCleanupCount);
        Assert.Single(library.Locations());
        Assert.Single(library.ActiveDatPage(location.Id, 0, 10));
        Assert.Null(library.CurrentPackGenerationRoot(location.Id));
        Assert.Null(library.CurrentLocationPackRoot(location.Id));
        Assert.Empty(Directory.EnumerateFiles(library.ObjectRoot, "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(library.ViewRoot, "generations")));
        Assert.False(Directory.Exists(Path.Combine(projectRoot, "work", "Texture Foundry Packs")));
        Assert.False(Directory.Exists(Path.Combine(projectRoot, "work", "cache", "cleaner-v1")));
        Assert.False(Directory.Exists(Path.Combine(library.Root, "r")));
        Assert.Throws<InvalidOperationException>(() =>
            library.ResetAllGeneratedTextures(Path.Combine(_root, "different-project")));
    }

    [Fact]
    public async Task GeneratedTextureResetRefusesLiveBatchWithoutChangingLibrary()
    {
        var projectRoot = Path.Combine(_root, "reset-live-batch-project");
        var game = CreateGame("reset-live-batch-game", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(FederatedLibrary.DefaultRoot(projectRoot));
        var location = library.RegisterLocation("Live batch fixture", game);
        await library.ReconcileLocationAsync(location.Id);
        var generatedDat = Path.Combine(_root, "reset-live-batch-generated.dat");
        File.WriteAllBytes(generatedDat, [4, 3, 2, 1]);
        var stored = await library.PutObjectAsync(generatedDat);
        var pack = await library.MaterializeLocationPackViewAsync(location.Id,
            [new PackViewCandidate(location.Id, "ROM/1/1.DAT", stored.Sha256)]);
        var source = Path.Combine(game, "ROM", "1", "1.DAT");
        var item = new EnhancementQueueItem(
            FileHash.Sha256(source), library.ActiveRecipe, "ROM/1/1.DAT", location.Id, source);

        using (var batch = CumulativeBatchWorkspace.Create(
                   library.Root, location.Id, location.GameRoot, [item]))
        {
            Assert.True(CumulativeBatchWorkspace.HasActiveBatch(library.Root));
            var error = Assert.Throws<InvalidOperationException>(() =>
                library.ResetAllGeneratedTextures(projectRoot));
            Assert.Contains("current enhancement", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(pack.GenerationRoot, library.CurrentPackGenerationRoot(location.Id));
            Assert.True(File.Exists(stored.Path));
            Assert.Single(library.Locations());
        }

        Assert.False(CumulativeBatchWorkspace.HasActiveBatch(library.Root));
        library.ResetAllGeneratedTextures(projectRoot);
    }

    [Fact]
    public async Task GeneratedTextureResetRestoresStagedPathsWhenAWorkspaceCannotMove()
    {
        var projectRoot = Path.Combine(_root, "reset-rollback-project");
        var game = CreateGame("reset-rollback-game", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(FederatedLibrary.DefaultRoot(projectRoot));
        var location = library.RegisterLocation("Rollback fixture", game);
        await library.ReconcileLocationAsync(location.Id);
        var generatedDat = Path.Combine(_root, "reset-rollback-generated.dat");
        File.WriteAllBytes(generatedDat, [5, 6, 7, 8]);
        var stored = await library.PutObjectAsync(generatedDat);
        var pack = await library.MaterializeLocationPackViewAsync(location.Id,
            [new PackViewCandidate(location.Id, "ROM/1/1.DAT", stored.Sha256)]);
        var runtime = Path.Combine(library.Root, "runtime", "locked");
        Directory.CreateDirectory(runtime);
        var lockedPath = Path.Combine(runtime, "worker.tmp");
        File.WriteAllBytes(lockedPath, [9]);

        using (var locked = new FileStream(
                   lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => library.ResetAllGeneratedTextures(projectRoot));
            Assert.Equal(pack.GenerationRoot, library.CurrentPackGenerationRoot(location.Id));
            Assert.True(File.Exists(stored.Path));
            Assert.True(File.Exists(lockedPath));
            Assert.Single(library.Locations());
        }

        library.ResetAllGeneratedTextures(projectRoot);
    }

    [Fact]
    public void ReusableProcessingCacheReportsAndClearsOnlyCleanerWork()
    {
        var projectRoot = Path.Combine(_root, "cache-project");
        using var library = new FederatedLibrary(FederatedLibrary.DefaultRoot(projectRoot));
        var cleaner = Path.Combine(projectRoot, "work", "cache", "cleaner-v1", "objects");
        var durable = Path.Combine(library.Root, "objects", "keep.dat");
        Directory.CreateDirectory(cleaner);
        Directory.CreateDirectory(Path.GetDirectoryName(durable)!);
        File.WriteAllBytes(Path.Combine(cleaner, "first.bin"), new byte[17]);
        File.WriteAllBytes(Path.Combine(cleaner, "second.bin"), new byte[29]);
        File.WriteAllBytes(durable, new byte[11]);

        var measured = library.ReusableProcessingCache(projectRoot);

        Assert.Equal(46, measured.Bytes);
        Assert.Equal(2, measured.FileCount);
        Assert.True(measured.HasData);

        var cleared = library.ClearReusableProcessingCache(projectRoot);

        Assert.Equal(measured, cleared);
        Assert.False(Directory.Exists(Path.Combine(projectRoot, "work", "cache", "cleaner-v1")));
        Assert.True(File.Exists(durable));
        Assert.Equal(new ReusableProcessingCacheSummary(0, 0), library.ReusableProcessingCache(projectRoot));
        Assert.Throws<InvalidOperationException>(() =>
            library.ClearReusableProcessingCache(Path.Combine(_root, "different-project")));
    }

    [Fact]
    public async Task FriendlyPackRootsCoexistAcrossIndependentInstallations()
    {
        var projectRoot = Path.Combine(_root, "friendly-pack-project");
        var firstGame = CreateGame("friendly-altana", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        var secondGame = CreateGame("friendly-promathia", new Dictionary<int, (int Volume, int Folder, int File)>
        {
            [0] = (1, 1, 1),
        });
        using var library = new FederatedLibrary(FederatedLibrary.DefaultRoot(projectRoot));
        var first = library.RegisterLocation("Altana", firstGame);
        var second = library.RegisterLocation("PromathiaXI", secondGame);
        await library.ReconcileLocationAsync(first.Id);
        await library.ReconcileLocationAsync(second.Id);

        var generatedDat = Path.Combine(_root, "friendly-shared.dat");
        File.WriteAllBytes(generatedDat, [4, 3, 2, 1]);
        var stored = await library.PutObjectAsync(generatedDat);
        var firstPack = await library.MaterializeLocationPackViewAsync(first.Id,
            [new PackViewCandidate(first.Id, "ROM/1/1.DAT", stored.Sha256)]);
        var secondPack = await library.MaterializeLocationPackViewAsync(second.Id,
            [new PackViewCandidate(second.Id, "ROM/1/1.DAT", stored.Sha256)]);

        var firstFriendly = library.EnsureFriendlyLocationPackRoot(first.Id);
        var secondFriendly = library.EnsureFriendlyLocationPackRoot(second.Id);
        var firstAgain = library.EnsureFriendlyLocationPackRoot(first.Id);

        Assert.Equal(Path.Combine(projectRoot, "work", "Texture Foundry Packs", "Altana"), firstFriendly);
        Assert.Equal(Path.Combine(projectRoot, "work", "Texture Foundry Packs", "PromathiaXI"), secondFriendly);
        Assert.Equal(firstFriendly, firstAgain);
        Assert.Equal(
            Path.Combine(firstPack.GenerationRoot, "Texture Lab - Altana"),
            new DirectoryInfo(firstFriendly!).ResolveLinkTarget(returnFinalTarget: true)!.FullName);
        Assert.Equal(
            Path.Combine(secondPack.GenerationRoot, "Texture Lab - PromathiaXI"),
            new DirectoryInfo(secondFriendly!).ResolveLinkTarget(returnFinalTarget: true)!.FullName);
        library.ResetAllGeneratedTextures(projectRoot);
    }

    private string CreateGame(
        string name,
        IReadOnlyDictionary<int, (int Volume, int Folder, int File)> mappings,
        IReadOnlyDictionary<string, byte[]>? payloads = null)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(root, "ROM"));
        var rowCount = mappings.Keys.DefaultIfEmpty(0).Max() + 1;
        foreach (var bankGroup in mappings.GroupBy(pair => pair.Value.Volume))
        {
            var bank = bankGroup.Key;
            var folder = bank == 1 ? root : Path.Combine(root, $"ROM{bank}");
            Directory.CreateDirectory(folder);
            var suffix = bank == 1 ? string.Empty : bank.ToString();
            var ftable = new byte[rowCount * 2];
            var vtable = new byte[rowCount];
            foreach (var pair in bankGroup)
            {
                vtable[pair.Key] = (byte)bank;
                BinaryPrimitives.WriteUInt16LittleEndian(
                    ftable.AsSpan(pair.Key * 2, 2),
                    checked((ushort)((pair.Value.Folder << 7) | pair.Value.File)));
            }
            File.WriteAllBytes(Path.Combine(folder, $"FTABLE{suffix}.DAT"), ftable);
            File.WriteAllBytes(Path.Combine(folder, $"VTABLE{suffix}.DAT"), vtable);
        }
        foreach (var pair in mappings.Values.Distinct())
        {
            var rom = pair.Volume == 1 ? "ROM" : $"ROM{pair.Volume}";
            var relative = $"{rom}/{pair.Folder}/{pair.File}.DAT";
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, payloads?.GetValueOrDefault(relative) ?? [(byte)pair.File]);
        }
        return root;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
        GC.SuppressFinalize(this);
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class ScanNoOpIsolationWorker(string noOpPath) : ICumulativeEnhancementWorker
    {
        public Task<IReadOnlyList<AnalysisBatchWorkerResult>> AnalyzeManyAsync(
            IReadOnlyList<JobManifest> manifests,
            string resultPath,
            IProgress<string>? progress = null,
            IProgress<WorkerProgressEvent>? batchProgress = null,
            CancellationToken cancellationToken = default)
        {
            var results = new List<AnalysisBatchWorkerResult>();
            foreach (var manifest in manifests)
            {
                var noOp = DatCatalog.NormalizeRelativePath(manifest.SourceRelativePath).Equals(
                    DatCatalog.NormalizeRelativePath(noOpPath), StringComparison.OrdinalIgnoreCase);
                var reportPath = manifest.AnalysisReportPath ??
                    Path.Combine(manifest.WorkspacePath, "artifacts", "analysis-report.json");
                Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
                File.WriteAllText(reportPath, JsonSerializer.Serialize(new
                {
                    analysis_succeeded = true,
                    source_hash_matches = true,
                    source_sha256_actual = manifest.SourceSha256,
                    counts = new { recognized_textures = 1 },
                    policy_routing = new
                    {
                        profile_set_id = "ffxi-empirical-all-textures",
                        profile_set_version = 3,
                        profile_set_sha256 = new string('a', 64),
                        action_counts = noOp
                            ? new Dictionary<string, int> { ["unsupported"] = 1 }
                            : new Dictionary<string, int> { ["enhance"] = 1 },
                    },
                    categories = new
                    {
                        eligible = Array.Empty<object>(),
                        @protected = Array.Empty<object>(),
                        unsupported_processing = noOp
                            ? new object[]
                            {
                                new { block_index = 1, texture_name = "empty", policy_action = "unsupported" },
                            }
                            : Array.Empty<object>(),
                    },
                }));
                results.Add(new AnalysisBatchWorkerResult(
                    manifest,
                    true,
                    reportPath,
                    noOp ? "No textures are enhanceable." : "One texture is ready.",
                    !noOp,
                    null));
            }
            return Task.FromResult<IReadOnlyList<AnalysisBatchWorkerResult>>(results);
        }

        public Task<IReadOnlyList<ProcessBatchWorkerResult>> ProcessManyAsync(
            IReadOnlyList<JobManifest> manifests,
            string resultPath,
            string variant,
            IProgress<string>? progress = null,
            IProgress<WorkerProgressEvent>? batchProgress = null,
            CancellationToken cancellationToken = default,
            string gpuWorkloadMode = GpuWorkloadModes.FullSpeed,
            string? gpuWorkloadControlPath = null,
            string? stopAfterCurrentDatControlPath = null,
            bool directBuild = false,
            EnhanceRecipes? enhanceRecipes = null) =>
            Task.FromResult<IReadOnlyList<ProcessBatchWorkerResult>>(
                manifests.Select(manifest => new ProcessBatchWorkerResult(
                    manifest, false, null, null, null, null, null, Deferred: true)).ToArray());

        public Task<IReadOnlyList<BuildBatchWorkerResult>> BuildManyAsync(
            IReadOnlyList<JobManifest> manifests,
            string resultPath,
            string variant,
            IProgress<string>? progress = null,
            IProgress<WorkerProgressEvent>? batchProgress = null,
            CancellationToken cancellationToken = default,
            bool directBuild = false) =>
            throw new InvalidOperationException("The isolation test defers the valid DAT before Build.");
    }
}
