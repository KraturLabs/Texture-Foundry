using FFXITextureLab.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class CumulativeMaintenanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-cumulative-{Guid.NewGuid():N}");

    [Fact]
    public void BatchWorkspaceDeletesOnDisposeAndSweepSkipsAnActiveBatch()
    {
        var libraryRoot = Path.Combine(_root, "library");
        var gameRoot = Path.Combine(_root, "game");
        var source = Path.Combine(gameRoot, "ROM", "1", "1.DAT");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        var item = new EnhancementQueueItem(
            FileHash.Sha256(source), BuildVariants.Enhanced4X, "ROM/1/1.DAT", "location-one", source, null);

        string workspace;
        using (var batch = CumulativeBatchWorkspace.Create(
                   libraryRoot, "location-one", gameRoot, [item]))
        {
            workspace = batch.WorkspacePath;
            Assert.True(File.Exists(Path.Combine(batch.Manifests[0].WorkspacePath, "job.json")));
            Assert.Equal(0, CumulativeBatchWorkspace.SweepStale(libraryRoot));
            Assert.True(Directory.Exists(workspace));
        }
        Assert.False(Directory.Exists(workspace));

        var stale = Path.Combine(libraryRoot, "runtime", "b", "locat2", "old-batch");
        Directory.CreateDirectory(stale);
        File.WriteAllText(Path.Combine(stale, ".batch.lock"), string.Empty);
        using (new FileStream(Path.Combine(stale, "held.bin"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Assert.Equal(0, CumulativeBatchWorkspace.SweepStale(libraryRoot));
        }
        Assert.Equal(1, CumulativeBatchWorkspace.SweepStale(libraryRoot));
        Assert.False(Directory.Exists(stale));
    }

    [Fact]
    public void LateFailureCannotDowngradeACompletedQueueItem()
    {
        var libraryRoot = Path.Combine(_root, "guard-library");
        string recipe;
        using (var library = new FederatedLibrary(libraryRoot))
        {
            recipe = library.ActiveRecipe;
        }
        var sourceHash = new string('a', 64);
        InsertQueueRows(libraryRoot,
            (sourceHash, recipe, "ROM/1/1.DAT", "location", "C:/game/ROM/1/1.DAT", "complete"));

        using var reopened = new FederatedLibrary(libraryRoot);
        reopened.MarkEnhancementFailed(new EnhancementQueueItem(
            sourceHash, recipe, "ROM/1/1.DAT", "location", "C:/game/ROM/1/1.DAT", null),
            "A later batch item failed");

        using var command = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(libraryRoot, "library.sqlite3"),
                Pooling = false,
            }.ToString());
        command.Open();
        using var stateCommand = command.CreateCommand();
        stateCommand.CommandText = "SELECT state,error FROM enhancement_queue WHERE source_dat_sha256=$hash;";
        stateCommand.Parameters.AddWithValue("$hash", sourceHash);
        using var reader = stateCommand.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal("complete", reader.GetString(0));
        Assert.True(reader.IsDBNull(1));
    }

    [Fact]
    public void NextBatchKeepsOneLocationTogetherBeforeApplyingTheLimit()
    {
        var libraryRoot = Path.Combine(_root, "order-library");
        string recipe;
        using (var library = new FederatedLibrary(libraryRoot))
        {
            recipe = library.ActiveRecipe;
        }
        InsertQueueRows(libraryRoot,
            (new string('a', 64), recipe, "ROM/1/1.DAT", "z-location", "C:/z/1.DAT", "queued"),
            (new string('b', 64), recipe, "ROM/1/2.DAT", "a-location", "C:/a/2.DAT", "queued"),
            (new string('c', 64), recipe, "ROM/1/3.DAT", "a-location", "C:/a/3.DAT", "queued"));

        using var reopened = new FederatedLibrary(libraryRoot);
        var batch = reopened.NextEnhancementBatch(2);
        Assert.Equal(2, batch.Count);
        Assert.All(batch, item => Assert.Equal("a-location", item.LocationId));
    }

    [Fact]
    public void ResumedFailuresComeLastAndAlone()
    {
        var libraryRoot = Path.Combine(_root, "retry-library");
        string recipe;
        using (var library = new FederatedLibrary(libraryRoot))
        {
            recipe = library.ActiveRecipe;
        }
        InsertQueueRows(libraryRoot, Enumerable.Range(1, 4).Select(index =>
            (new string((char)('a' + index), 64), recipe, $"ROM/1/{index}.DAT", "game", $"C:/g/{index}.DAT", "queued")).ToArray());
        using var reopened = new FederatedLibrary(libraryRoot);
        foreach (var item in reopened.NextEnhancementBatch(2)) reopened.MarkEnhancementFailed(item, "The worker crashed.");
        Assert.Equal(4, reopened.ResumePendingEnhancements().QueuedSourceCount);

        var seen = new List<string[]>();
        while (reopened.NextEnhancementBatch(16) is { Count: > 0 } batch)
        {
            seen.Add(batch.Select(item => item.RelativePath).ToArray());
            foreach (var item in batch) reopened.MarkEnhancementFailed(item, "Done.");
        }
        Assert.Equal([["ROM/1/3.DAT", "ROM/1/4.DAT"], ["ROM/1/1.DAT"], ["ROM/1/2.DAT"]], seen);
    }

    private static void InsertQueueRows(
        string libraryRoot,
        params (string Hash, string Recipe, string Relative, string Location, string Source, string State)[] rows)
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(libraryRoot, "library.sqlite3"),
                Pooling = false,
            }.ToString());
        connection.Open();
        foreach (var location in rows.Select(row => row.Location).Distinct(StringComparer.Ordinal))
        {
            using var locationCommand = connection.CreateCommand();
            locationCommand.CommandText = """
                INSERT INTO locations(id,display_name,game_root,enabled,updated_at_utc)
                VALUES($id,$name,$root,1,$updated);
                """;
            locationCommand.Parameters.AddWithValue("$id", location);
            locationCommand.Parameters.AddWithValue("$name", $"Test {location}");
            locationCommand.Parameters.AddWithValue("$root", $"C:/games/{location}");
            locationCommand.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
            locationCommand.ExecuteNonQuery();
        }
        foreach (var row in rows)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO enhancement_queue(
                  source_dat_sha256,recipe_id,relative_path,location_id,source_path,state,updated_at_utc)
                VALUES($hash,$recipe,$relative,$location,$source,$state,$updated);
                """;
            command.Parameters.AddWithValue("$hash", row.Hash);
            command.Parameters.AddWithValue("$recipe", row.Recipe);
            command.Parameters.AddWithValue("$relative", row.Relative);
            command.Parameters.AddWithValue("$location", row.Location);
            command.Parameters.AddWithValue("$source", row.Source);
            command.Parameters.AddWithValue("$state", row.State);
            command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
