using System.Text.Json;
using FFXITextureLab.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class FederatedLibraryRelocationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tf-relocation-{Guid.NewGuid():N}");

    [Fact]
    public void DefaultRootIsWorkStorageAndLegacyRootIsFederatedLibrary()
    {
        var projectRoot = Path.Combine(_root, "project");

        Assert.Equal(Path.Combine(projectRoot, "work", "storage"), FederatedLibrary.DefaultRoot(projectRoot));
        Assert.Equal(Path.Combine(projectRoot, "work", "federated-library"), FederatedLibrary.LegacyDefaultRoot(projectRoot));
    }

    [Fact]
    public void CleanInstallCreatesStorageOnly()
    {
        var projectRoot = Path.Combine(_root, "clean");

        Assert.Null(FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(projectRoot));
        using (new FederatedLibrary(FederatedLibrary.DefaultRoot(projectRoot)))
        {
        }

        Assert.True(File.Exists(Path.Combine(projectRoot, "work", "storage", "library.sqlite3")));
        Assert.False(Directory.Exists(Path.Combine(projectRoot, "work", "federated-library")));
        Assert.Null(FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(projectRoot));
    }

    [Fact]
    public async Task LegacyRootMovesWithStatePointersManifestAndJunctionsIntact()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = await CreateLegacyFixtureAsync("move");
        var cacheSentinel = Path.Combine(fixture.ProjectRoot, "work", "cache", "cleaner-v1", "aa", "sentinel");
        Directory.CreateDirectory(Path.GetDirectoryName(cacheSentinel)!);
        File.WriteAllText(cacheSentinel, "cache");
        var junctions = new ManagedJunctionService();

        var report = FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(fixture.ProjectRoot);

        Assert.NotNull(report);
        Assert.True(report.Moved);
        Assert.Equal(1, report.PointersRewritten);
        Assert.True(report.MigrationManifestRewritten);
        Assert.Equal(2, report.JunctionsRetargeted);
        Assert.False(Directory.Exists(fixture.OldRoot));
        Assert.True(Directory.Exists(fixture.NewRoot));
        Assert.True(File.Exists(cacheSentinel));

        var expectedGeneration = Path.Combine(fixture.NewRoot, fixture.GenerationRelativePath);
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.NewRoot, "library.sqlite3.schema6-to-7.json")));
        Assert.Equal("complete", manifest.RootElement.GetProperty("State").GetString());
        Assert.Equal(Path.Combine(fixture.NewRoot, "library.sqlite3"), manifest.RootElement.GetProperty("LivePath").GetString());
        Assert.Equal(Path.Combine(fixture.NewRoot, "library.sqlite3.schema6-backup-x"), manifest.RootElement.GetProperty("BackupPath").GetString());
        Assert.Equal(Path.Combine(fixture.NewRoot, "library.sqlite3.schema7-stage-x"), manifest.RootElement.GetProperty("StagedPath").GetString());
        Assert.Equal(Path.Combine(fixture.NewRoot, "library.sqlite3.schema6-swap-x"), manifest.RootElement.GetProperty("SwapBackupPath").GetString());
        Assert.Equal("keep", manifest.RootElement.GetProperty("Extra").GetString());
        var pointer = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.NewRoot, "views", "locations", fixture.LocationId, "current.json")));
        Assert.Equal(fixture.GenerationId, pointer.RootElement.GetProperty("generationId").GetString());
        Assert.Equal(expectedGeneration, pointer.RootElement.GetProperty("generationRoot").GetString());

        using var library = new FederatedLibrary(FederatedLibrary.DefaultRoot(fixture.ProjectRoot));
        Assert.Equal(fixture.NewRoot, library.Root);
        Assert.Single(library.Locations());
        Assert.Single(library.LauncherConnections(fixture.LocationId));
        Assert.Equal(1, CountRows(library.DatabasePath, "pack_membership"));
        Assert.True(File.Exists(Path.Combine(library.ObjectRoot, fixture.ObjectSha[..2], fixture.ObjectSha)));
        Assert.Equal(expectedGeneration, library.CurrentPackGenerationRoot(fixture.LocationId));
        var service = new FederatedAttachmentService(junctions, (_, _) => { });
        var location = library.Locations().Single();
        Assert.True(service.HasCurrentManagedJunction(location.Id, location.DisplayName, expectedGeneration, fixture.Endpoint));
        var newGenerations = Path.Combine(fixture.NewRoot, "views", "generations");
        Assert.Equal(Path.Combine(expectedGeneration, $"Texture Lab - {location.DisplayName}"),
            junctions.ResolveTargetInside(Path.Combine(fixture.Endpoint.OverlayRoot, $"Texture Foundry - {location.DisplayName}"), newGenerations));
        Assert.Equal(Path.Combine(expectedGeneration, $"Texture Lab - {location.DisplayName}"),
            junctions.ResolveTargetInside(fixture.FriendlyLink, newGenerations));
        Assert.Equal(fixture.FriendlyLink, library.EnsureFriendlyLocationPackRoot(location.Id));
        Assert.True(File.Exists(Path.Combine(fixture.FriendlyLink, "ROM", "1", "1.DAT")));

        Assert.Null(FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(fixture.ProjectRoot));
    }

    [Fact]
    public async Task ADamagedPackPointerDoesNotStopTheMove()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = await CreateLegacyFixtureAsync("damaged-pointer");
        File.WriteAllBytes(Path.Combine(fixture.OldRoot, "views", "locations", fixture.LocationId, "current.json"), new byte[200]);

        Assert.True(FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(fixture.ProjectRoot)!.Moved);

        using var library = new FederatedLibrary(FederatedLibrary.DefaultRoot(fixture.ProjectRoot));
        Assert.Null(library.CurrentPackGenerationRoot(fixture.LocationId));
    }

    [Fact]
    public async Task InterruptedRelocationRepairsJunctionsAndPointersOnNextCall()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = await CreateLegacyFixtureAsync("interrupted");
        Directory.Move(fixture.OldRoot, fixture.NewRoot);

        var report = FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(fixture.ProjectRoot);

        Assert.NotNull(report);
        Assert.False(report.Moved);
        Assert.Equal(1, report.PointersRewritten);
        Assert.True(report.MigrationManifestRewritten);
        Assert.Equal(2, report.JunctionsRetargeted);
        using var library = new FederatedLibrary(FederatedLibrary.DefaultRoot(fixture.ProjectRoot));
        var expectedGeneration = Path.Combine(fixture.NewRoot, fixture.GenerationRelativePath);
        Assert.Equal(expectedGeneration, library.CurrentPackGenerationRoot(fixture.LocationId));
        var location = library.Locations().Single();
        Assert.True(new FederatedAttachmentService(new ManagedJunctionService(), (_, _) => { })
            .HasCurrentManagedJunction(location.Id, location.DisplayName, expectedGeneration, fixture.Endpoint));
        Assert.Null(FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(fixture.ProjectRoot));
    }

    [Fact]
    public async Task BothRootsWithStateRefuseWithoutMutation()
    {
        var fixture = await CreateLegacyFixtureAsync("both", withLauncher: false);
        using (new FederatedLibrary(fixture.NewRoot))
        {
        }
        var before = Snapshot(fixture.OldRoot);

        var error = Assert.Throws<InvalidOperationException>(() =>
            FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(fixture.ProjectRoot));

        Assert.Contains("two places", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(fixture.OldRoot));
        Assert.True(File.Exists(Path.Combine(fixture.NewRoot, "library.sqlite3")));
    }

    [Fact]
    public async Task EmptyNewRootDoesNotBlockRelocation()
    {
        var fixture = await CreateLegacyFixtureAsync("empty-new", withLauncher: false);
        Directory.CreateDirectory(Path.Combine(fixture.NewRoot, "objects"));

        var report = FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(fixture.ProjectRoot);

        Assert.NotNull(report);
        Assert.True(report.Moved);
        Assert.False(Directory.Exists(fixture.OldRoot));
        Assert.True(File.Exists(Path.Combine(fixture.NewRoot, "library.sqlite3")));
    }

    [Fact]
    public async Task HeldActivityLockRefusesWithoutMutation()
    {
        var fixture = await CreateLegacyFixtureAsync("locked", withLauncher: false);
        using var held = CumulativeBatchWorkspace.AcquireExclusiveLibraryActivityLock(fixture.OldRoot);
        var before = Snapshot(fixture.OldRoot);

        var error = Assert.Throws<InvalidOperationException>(() =>
            FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(fixture.ProjectRoot));

        Assert.Contains("in use", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(fixture.OldRoot));
        Assert.False(Directory.Exists(fixture.NewRoot));
        Assert.Equal(before, Snapshot(fixture.OldRoot));
    }

    [Fact]
    public async Task ActiveBatchRefusesWithoutMutation()
    {
        var fixture = await CreateLegacyFixtureAsync("batch", withLauncher: false);
        var batchLock = Path.Combine(fixture.OldRoot, "runtime", "b", "abc123", "b-1", ".batch.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(batchLock)!);
        using var held = new FileStream(batchLock, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var before = Snapshot(fixture.OldRoot);

        var error = Assert.Throws<InvalidOperationException>(() =>
            FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(fixture.ProjectRoot));

        Assert.Contains("still running", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(fixture.OldRoot));
        Assert.False(Directory.Exists(fixture.NewRoot));
        Assert.Equal(before, Snapshot(fixture.OldRoot));
    }

    [Fact]
    public async Task CliDefaultRootMovesLegacyLibraryBeforeOpeningIt()
    {
        var fixture = await CreateLegacyFixtureAsync("cli-move", withLauncher: false);

        using var library = TextureLabCli.OpenLibrary(fixture.NewRoot, fixture.ProjectRoot);

        Assert.Equal(fixture.NewRoot, library.Root);
        Assert.Single(library.Locations());
        Assert.True(File.Exists(Path.Combine(library.ObjectRoot, fixture.ObjectSha[..2], fixture.ObjectSha)));
        Assert.False(Directory.Exists(fixture.OldRoot));
        Assert.True(File.Exists(Path.Combine(fixture.NewRoot, "library.sqlite3")));
    }

    [Fact]
    public async Task CliDefaultRootOpensCompletedRelocationWithoutChangingIt()
    {
        var fixture = await CreateLegacyFixtureAsync("cli-complete", withLauncher: false);
        FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(fixture.ProjectRoot);
        var before = Snapshot(fixture.NewRoot);

        using var library = TextureLabCli.OpenLibrary(fixture.NewRoot, fixture.ProjectRoot);

        Assert.Equal(fixture.NewRoot, library.Root);
        Assert.Single(library.Locations());
        Assert.Equal(before, Snapshot(fixture.NewRoot));
        Assert.Null(FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(fixture.ProjectRoot));
    }

    [Fact]
    public async Task CliCustomRootOpensDirectlyWithoutTouchingLegacyDefault()
    {
        var fixture = await CreateLegacyFixtureAsync("cli-custom", withLauncher: false);
        var before = Snapshot(fixture.OldRoot);
        var customRoot = Path.Combine(fixture.ProjectRoot, "custom-library");

        using var library = TextureLabCli.OpenLibrary(customRoot, fixture.ProjectRoot);

        Assert.Equal(customRoot, library.Root);
        Assert.True(File.Exists(Path.Combine(customRoot, "library.sqlite3")));
        Assert.True(Directory.Exists(fixture.OldRoot));
        Assert.False(Directory.Exists(fixture.NewRoot));
        Assert.Equal(before, Snapshot(fixture.OldRoot));
    }

    private sealed record LegacyFixture(
        string ProjectRoot,
        string OldRoot,
        string NewRoot,
        string LocationId,
        string GenerationId,
        string GenerationRelativePath,
        string ObjectSha,
        string FriendlyLink,
        XipivotEndpoint Endpoint);

    private async Task<LegacyFixture> CreateLegacyFixtureAsync(string name, bool withLauncher = true)
    {
        var projectRoot = Path.Combine(_root, name);
        var oldRoot = FederatedLibrary.LegacyDefaultRoot(projectRoot);
        var newRoot = FederatedLibrary.DefaultRoot(projectRoot);
        var gameRoot = CreateGame($"{name}-game");
        string locationId;
        string generationId;
        string generationRoot;
        string objectSha;
        var friendlyLink = string.Empty;
        XipivotEndpoint endpoint = null!;
        using (var library = new FederatedLibrary(oldRoot))
        {
            var location = library.RegisterLocation("Relocation game", gameRoot);
            locationId = location.Id;
            await library.ReconcileLocationAsync(location.Id);
            var generatedDat = Path.Combine(_root, $"{name}-generated.dat");
            File.WriteAllBytes(generatedDat, [9, 8, 7, 6]);
            var stored = await library.PutObjectAsync(generatedDat);
            objectSha = stored.Sha256;
            var pack = await library.MaterializeLocationPackViewAsync(location.Id,
                [new PackViewCandidate(location.Id, "ROM/1/1.DAT", stored.Sha256)]);
            generationId = pack.GenerationId;
            generationRoot = pack.GenerationRoot;
            if (withLauncher && OperatingSystem.IsWindows())
            {
                endpoint = CreateAshita($"{name}-ashita");
                library.AddLauncherConnection(location.Id, LauncherKind.Ashita, endpoint.LauncherRoot);
                new FederatedAttachmentService(new ManagedJunctionService(), (_, _) => { })
                    .Attach(location.Id, location.DisplayName, location.GameRoot, generationRoot, endpoint, activate: true);
                friendlyLink = library.EnsureFriendlyLocationPackRoot(location.Id)!;
                Assert.Equal(Path.Combine(projectRoot, "work", "Texture Foundry Packs", "Relocation game"), friendlyLink);
            }
        }
        var manifest = new Dictionary<string, object>
        {
            ["FormatVersion"] = 1,
            ["Kind"] = "schema6-to-schema7",
            ["State"] = "complete",
            ["LivePath"] = Path.Combine(oldRoot, "library.sqlite3"),
            ["BackupPath"] = Path.Combine(oldRoot, "library.sqlite3.schema6-backup-x"),
            ["StagedPath"] = Path.Combine(oldRoot, "library.sqlite3.schema7-stage-x"),
            ["SwapBackupPath"] = Path.Combine(oldRoot, "library.sqlite3.schema6-swap-x"),
            ["Extra"] = "keep",
        };
        File.WriteAllText(Path.Combine(oldRoot, "library.sqlite3.schema6-to-7.json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        return new LegacyFixture(
            projectRoot, oldRoot, newRoot, locationId, generationId,
            Path.GetRelativePath(oldRoot, generationRoot), objectSha, friendlyLink, endpoint);
    }

    private static string Snapshot(string root) =>
        string.Join("\n", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path))
            .Order(StringComparer.OrdinalIgnoreCase));

    private static long CountRows(string databasePath, string table)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return (long)command.ExecuteScalar()!;
    }

    private string CreateGame(string name)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(root, "ROM", "1"));
        File.WriteAllBytes(Path.Combine(root, "FTABLE.DAT"), [0x81, 0x00]);
        File.WriteAllBytes(Path.Combine(root, "VTABLE.DAT"), [0x01]);
        File.WriteAllBytes(Path.Combine(root, "ROM", "1", "1.DAT"), [1, 2, 3, 4]);
        return root;
    }

    private XipivotEndpoint CreateAshita(string name)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(root, "config", "boot"));
        Directory.CreateDirectory(Path.Combine(root, "polplugins"));
        File.WriteAllText(Path.Combine(root, "Ashita-cli.exe"), string.Empty);
        File.WriteAllText(Path.Combine(root, "Ashita.dll"), string.Empty);
        var configuration = Path.Combine(root, "config", "pivot", "pivot.ini");
        var overlayRoot = Path.Combine(root, "overlays");
        Directory.CreateDirectory(Path.GetDirectoryName(configuration)!);
        Directory.CreateDirectory(overlayRoot);
        File.WriteAllText(Path.Combine(root, "polplugins", "pivot.dll"), string.Empty);
        File.WriteAllText(configuration,
            $"[settings]{Environment.NewLine}root_path={overlayRoot}{Environment.NewLine}" +
            $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}");
        return new XipivotEndpoint(LauncherKind.Ashita, root, configuration, overlayRoot);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }
        // Remove junction leaves first so recursive deletion never follows them into targets.
        foreach (var directory in new DirectoryInfo(_root).EnumerateDirectories("*", SearchOption.AllDirectories)
                     .Where(item => (item.Attributes & FileAttributes.ReparsePoint) != 0)
                     .ToArray())
        {
            try
            {
                Directory.Delete(directory.FullName, recursive: false);
            }
            catch (IOException)
            {
            }
        }
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
