using FFXITextureLab.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class LauncherCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-launcher-cleanup-{Guid.NewGuid():N}");

    [Fact]
    public void PreflightReportsEveryInvalidOrUnreadableConnectionTogether()
    {
        var viewRoot = Path.Combine(_root, "library", "views");
        Directory.CreateDirectory(viewRoot);
        var missingFolder = Connection("missing-folder", "Missing folder", LauncherKind.Ashita,
            Path.Combine(_root, "does-not-exist"));

        var missingXipivotRoot = CreateAshita("missing-xipivot", validXipivot: false);
        var missingXipivot = Connection("missing-xipivot", "Missing XIPivot", LauncherKind.Ashita,
            missingXipivotRoot.LauncherRoot);

        var invalidAshitaRoot = CreateAshita("invalid-ashita");
        File.WriteAllText(invalidAshitaRoot.ConfigurationPath, "[settings]\n[overlays]\n");
        var invalidAshita = Connection("invalid-ashita", "Invalid Ashita", LauncherKind.Ashita,
            invalidAshitaRoot.LauncherRoot);

        var malformedWindowerRoot = CreateWindower("malformed-windower");
        File.WriteAllText(malformedWindowerRoot.ConfigurationPath, "<settings><global><overlays>");
        var malformedWindower = Connection("malformed-windower", "Malformed Windower", LauncherKind.Windower,
            malformedWindowerRoot.LauncherRoot);

        var lockedAshitaRoot = CreateAshita("locked-ashita");
        var lockedAshita = Connection("locked-ashita", "Locked Ashita", LauncherKind.Ashita,
            lockedAshitaRoot.LauncherRoot);

        using var locked = new FileStream(
            lockedAshitaRoot.ConfigurationPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var error = Assert.Throws<LauncherCleanupBlockedException>(() => CreateService().PreflightLauncherDetach(viewRoot,
        [
            Request(missingFolder),
            Request(missingXipivot),
            Request(invalidAshita),
            Request(malformedWindower),
            Request(lockedAshita),
        ]));

        Assert.DoesNotContain("Missing folder", error.Message, StringComparison.Ordinal);
        Assert.True(error.CanForget);
        Assert.Contains("Missing XIPivot · Ashita", error.Message, StringComparison.Ordinal);
        Assert.Contains("Invalid Ashita · Ashita", error.Message, StringComparison.Ordinal);
        Assert.Contains("Malformed Windower · Windower", error.Message, StringComparison.Ordinal);
        Assert.Contains("Locked Ashita · Ashita", error.Message, StringComparison.Ordinal);
        Assert.Contains("changed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OneBadEndpointPreventsEveryDetach()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var libraryRoot = Path.Combine(_root, "multi-library");
        var gameRoot = CreateGame("multi-game");
        using var library = new FederatedLibrary(libraryRoot);
        var location = library.RegisterLocation("Multi game", gameRoot);
        var ashita = CreateAshita("multi-ashita");
        var healthy = library.AddLauncherConnection(location.Id, LauncherKind.Ashita, ashita.LauncherRoot);
        var windower = CreateWindower("multi-windower");
        var bad = library.AddLauncherConnection(location.Id, LauncherKind.Windower, windower.LauncherRoot);
        File.Delete(Path.Combine(windower.LauncherRoot, "addons", "XIPivot", "libs", "_XIPivot.dll"));
        var generation = CreateGeneration(library.ViewRoot, location);
        var junctions = new ManagedJunctionService();
        var service = CreateService(junctions);
        service.Attach(location.Id, location.DisplayName, location.GameRoot, generation,
            LauncherIntegration.Inspect(healthy).Endpoint!);
        var configurationBefore = File.ReadAllBytes(ashita.ConfigurationPath);
        var friendlyLink = Path.Combine(ashita.OverlayRoot, "Texture Foundry - Multi game");

        var error = Assert.Throws<LauncherCleanupBlockedException>(() => service.PreflightLauncherDetach(
            library.ViewRoot,
            library.LauncherConnections(location.Id)
                .Select(connection => new LauncherDetachRequest(
                    location.Id, location.DisplayName, location.GameRoot, connection))
                .ToArray()));

        Assert.Contains(LauncherIntegration.DisplayName(bad.Kind), error.Message, StringComparison.Ordinal);
        Assert.Equal(configurationBefore, File.ReadAllBytes(ashita.ConfigurationPath));
        Assert.True(Directory.Exists(friendlyLink));
        junctions.RemoveLeaf(friendlyLink, Path.Combine(generation, "Texture Lab - Multi game"));
    }

    [Fact]
    public void FailedDisableLeavesLocationEnabled()
    {
        var (library, location, connection, _) = CreateStoredConnection("disable");
        using (library)
        {
            File.Delete(Path.Combine(connection.LauncherRoot, "polplugins", "pivot.dll"));

            Assert.Throws<LauncherCleanupBlockedException>(() =>
            {
                var plan = CreateService().PreflightLauncherDetach(library.ViewRoot,
                    [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection)]);
                library.SetLocationEnabled(location.Id, false);
                _ = plan;
            });

            Assert.True(Assert.Single(library.Locations()).Enabled);
        }
    }

    [Fact]
    public void FailedRemoveLeavesLauncherRowIntact()
    {
        var (library, location, connection, _) = CreateStoredConnection("remove");
        using (library)
        {
            File.Delete(Path.Combine(connection.LauncherRoot, "polplugins", "pivot.dll"));

            Assert.Throws<LauncherCleanupBlockedException>(() =>
            {
                var plan = CreateService().PreflightLauncherDetach(library.ViewRoot,
                    [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection)]);
                library.RemoveLauncherConnection(connection.Id);
                _ = plan;
            });

            Assert.Equal(connection, Assert.Single(library.LauncherConnections(location.Id)));
        }
    }

    [Fact]
    public void FailedReplacementPreservesOldStoredConnection()
    {
        var (library, location, connection, _) = CreateStoredConnection("replace");
        using (library)
        {
            var replacement = CreateAshita("replacement");
            File.WriteAllText(Path.Combine(connection.LauncherRoot, "config", "pivot", "pivot.ini"),
                "[settings]\n[overlays]\n");

            Assert.Throws<LauncherCleanupBlockedException>(() =>
            {
                var plan = CreateService().PreflightLauncherDetach(library.ViewRoot,
                    [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection)]);
                library.AddLauncherConnection(location.Id, LauncherKind.Ashita, replacement.LauncherRoot);
                _ = plan;
            });

            var stored = Assert.Single(library.LauncherConnections(location.Id));
            Assert.Equal(connection.Id, stored.Id);
            Assert.Equal(connection.LauncherRoot, stored.LauncherRoot);
        }
    }

    [Fact]
    public void VerifiedAbsencePermitsRequestedMutation()
    {
        var (library, location, connection, _) = CreateStoredConnection("absent");
        using (library)
        {
            SetLauncherEnabled(library.DatabasePath, connection.Id, enabled: false);
            connection = Assert.Single(library.LauncherConnections(location.Id));
            Assert.False(connection.Enabled);
            var service = CreateService();
            var plan = service.PreflightLauncherDetach(library.ViewRoot,
                [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection)]);

            Assert.Equal(1, plan.ConnectionCount);
            Assert.Equal(1, plan.VerifiedAbsentCount);
            Assert.Equal(0, service.DetachLauncherConnections(plan));
            library.RemoveLauncherConnection(connection.Id);
            Assert.Empty(library.LauncherConnections(location.Id));
        }
    }

    [Fact]
    public void VerifiedOwnedStaleJunctionIsRemovedWhenConfigurationNoLongerNamesIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var (library, location, connection, endpoint) = CreateStoredConnection("stale-owned");
        using (library)
        {
            var generation = CreateGeneration(library.ViewRoot, location);
            var target = Path.Combine(generation, "Texture Lab - Stale-owned game");
            var sharedTarget = Path.Combine(generation, "Texture Lab Upscale");
            Directory.CreateDirectory(sharedTarget);
            File.WriteAllText(Path.Combine(sharedTarget, "shared-sentinel.txt"), "shared");
            var link = Path.Combine(endpoint.OverlayRoot, "Texture Lab - Stale-owned game");
            var sharedLink = Path.Combine(endpoint.OverlayRoot, "Texture Lab - Shared");
            var legacyLink = Path.Combine(endpoint.OverlayRoot,
                $"texture-lab-{location.Id[..Math.Min(location.Id.Length, 8)].ToLowerInvariant()}-delta-old");
            var junctions = new ManagedJunctionService();
            junctions.Create(link, target);
            junctions.Create(sharedLink, sharedTarget);
            junctions.Create(legacyLink, target);
            var service = CreateService();
            var plan = service.PreflightLauncherDetach(library.ViewRoot,
                [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection)]);

            Assert.Equal(0, plan.VerifiedAbsentCount);
            Assert.Equal(3, service.DetachLauncherConnections(plan));
            Assert.False(Directory.Exists(link));
            Assert.False(Directory.Exists(sharedLink));
            Assert.False(Directory.Exists(legacyLink));
            Assert.True(File.Exists(Path.Combine(target, "sentinel.txt")));
            Assert.True(File.Exists(Path.Combine(sharedTarget, "shared-sentinel.txt")));
        }
    }

    [Fact]
    public void ForeignJunctionBlocksCleanupWithoutModifyingAnything()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var (library, location, connection, endpoint) = CreateStoredConnection("foreign");
        using (library)
        {
            var foreignTarget = Path.Combine(_root, "foreign-target");
            Directory.CreateDirectory(foreignTarget);
            var sentinel = Path.Combine(foreignTarget, "sentinel.txt");
            File.WriteAllText(sentinel, "foreign");
            var link = Path.Combine(endpoint.OverlayRoot, "Texture Lab - Foreign game");
            var junctions = new ManagedJunctionService();
            junctions.Create(link, foreignTarget);
            var configurationBefore = File.ReadAllBytes(endpoint.ConfigurationPath);

            var error = Assert.Throws<LauncherCleanupBlockedException>(() => CreateService(junctions)
                .PreflightLauncherDetach(library.ViewRoot,
                    [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection)]));

            Assert.Contains("could not be verified", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(configurationBefore, File.ReadAllBytes(endpoint.ConfigurationPath));
            Assert.True(Directory.Exists(link));
            Assert.Equal("foreign", File.ReadAllText(sentinel));
            Assert.Single(library.LauncherConnections(location.Id));
            junctions.RemoveLeaf(link, foreignTarget);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnotherFoundrysLinkIsReplacedOnlyOnRequest(bool otherFolderDeleted)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var (library, location, connection, endpoint) = CreateStoredConnection("second");
        using (library)
        {
            var otherRoot = Path.Combine(_root, "other-foundry");
            var other = CreateGeneration(Path.Combine(otherRoot, "views"), location);
            var service = CreateService();
            void AttachOther() => service.Attach(location.Id, location.DisplayName, location.GameRoot, other, endpoint,
                replaceOtherFoundry: true);
            AttachOther();
            if (otherFolderDeleted)
            {
                Directory.Delete(otherRoot, recursive: true);
            }
            var mine = CreateGeneration(library.ViewRoot, location);
            var request = new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection);
            var configurationBefore = File.ReadAllBytes(endpoint.ConfigurationPath);

            Assert.Throws<OtherTextureFoundryLinkException>(() => service.Attach(
                location.Id, location.DisplayName, location.GameRoot, mine, endpoint));
            Assert.Throws<LauncherCleanupBlockedException>(() =>
                service.PreflightLauncherDetach(library.ViewRoot, [request]));
            Assert.Equal(0, service.DetachLocation(
                location.Id, location.DisplayName, location.GameRoot, library.ViewRoot, endpoint));
            var left = service.PreflightLauncherDetach(library.ViewRoot, [request], skipOtherFoundry: true);
            Assert.Equal(0, service.DetachLauncherConnections(left));
            Assert.Single(Directory.EnumerateFileSystemEntries(endpoint.OverlayRoot));
            Assert.Equal(configurationBefore, File.ReadAllBytes(endpoint.ConfigurationPath));

            var plan = service.PreflightLauncherDetach(library.ViewRoot, [request], replaceOtherFoundry: true);
            Assert.Equal(1, service.DetachLauncherConnections(plan));
            Assert.Empty(Directory.EnumerateFileSystemEntries(endpoint.OverlayRoot));
            Assert.False(service.HasManagedAttachment(location.Id, location.DisplayName, endpoint));

            if (otherFolderDeleted)
            {
                return;
            }
            AttachOther();
            service.Attach(location.Id, location.DisplayName, location.GameRoot, mine, endpoint, replaceOtherFoundry: true);
            Assert.True(service.IsAttachedToGeneration(location.Id, location.DisplayName, mine, endpoint));
            Assert.True(File.Exists(Path.Combine(other, $"Texture Lab - {location.DisplayName}", "sentinel.txt")));
            service.DetachLocation(location.Id, location.DisplayName, location.GameRoot, library.ViewRoot, endpoint);
        }
    }

    [Fact]
    public void StorageReachedThroughALinkAttachesAndDetaches()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var (library, location, connection, endpoint) = CreateStoredConnection("behind");
        using (library)
        {
            var real = Path.Combine(_root, "real-storage");
            Directory.CreateDirectory(real);
            var via = Path.Combine(_root, "via");
            new ManagedJunctionService().Create(via, real);
            var viewRoot = Path.Combine(via, "views");
            var generation = CreateGeneration(viewRoot, location);
            var service = CreateService();

            service.Attach(location.Id, location.DisplayName, location.GameRoot, generation, endpoint);
            service.Attach(location.Id, location.DisplayName, location.GameRoot, generation, endpoint);

            Assert.True(service.IsAttachedToGeneration(location.Id, location.DisplayName, generation, endpoint));
            var plan = service.PreflightLauncherDetach(viewRoot,
                [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection)]);
            Assert.Equal(1, service.DetachLauncherConnections(plan));
            Assert.Empty(Directory.EnumerateFileSystemEntries(endpoint.OverlayRoot));
            Directory.Delete(via, recursive: false);
        }
    }

    [Fact]
    public void OrdinaryFolderAtManagedLinkNameBlocksCleanupWithoutModification()
    {
        var (library, location, connection, endpoint) = CreateStoredConnection("occupied");
        using (library)
        {
            var occupied = Path.Combine(endpoint.OverlayRoot, "Texture Lab - Occupied game");
            Directory.CreateDirectory(occupied);
            var sentinel = Path.Combine(occupied, "sentinel.txt");
            File.WriteAllText(sentinel, "ordinary");
            var configurationBefore = File.ReadAllBytes(endpoint.ConfigurationPath);

            var error = Assert.Throws<LauncherCleanupBlockedException>(() => CreateService()
                .PreflightLauncherDetach(library.ViewRoot,
                    [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection)]));

            Assert.Contains("could not be verified", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(configurationBefore, File.ReadAllBytes(endpoint.ConfigurationPath));
            Assert.True(Directory.Exists(occupied));
            Assert.Equal("ordinary", File.ReadAllText(sentinel));
            Assert.Contains("ordinary folder", error.Message, StringComparison.Ordinal);
            Assert.Single(library.LauncherConnections(location.Id));
        }
    }

    [Fact]
    public async Task FailedResetPreservesGeneratedObjectsPacksQueueAndSelections()
    {
        var projectRoot = Path.Combine(_root, "reset-project");
        var gameRoot = CreateGame("reset-game");
        using var library = new FederatedLibrary(FederatedLibrary.DefaultRoot(projectRoot));
        var location = library.RegisterLocation("Reset game", gameRoot);
        await library.ReconcileLocationAsync(location.Id);
        var launcher = CreateAshita("reset-ashita");
        var connection = library.AddLauncherConnection(location.Id, LauncherKind.Ashita, launcher.LauncherRoot);
        var generatedDat = Path.Combine(_root, "reset-generated.dat");
        File.WriteAllBytes(generatedDat, [9, 8, 7, 6]);
        var stored = await library.PutObjectAsync(generatedDat);
        var pack = await library.MaterializeLocationPackViewAsync(location.Id,
            [new PackViewCandidate(location.Id, "ROM/1/1.DAT", stored.Sha256)]);
        SeedQueueAndSelection(library.DatabasePath, location.Id, gameRoot);
        File.Delete(Path.Combine(connection.LauncherRoot, "polplugins", "pivot.dll"));

        Assert.Throws<LauncherCleanupBlockedException>(() =>
        {
            var plan = CreateService().PreflightLauncherDetach(library.ViewRoot,
                [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection)]);
            CreateService().DetachLauncherConnections(plan);
            library.ResetAllGeneratedTextures(projectRoot);
        });

        Assert.True(File.Exists(stored.Path));
        Assert.Equal(pack.GenerationRoot, library.CurrentPackGenerationRoot(location.Id));
        Assert.Equal(1, CountRows(library.DatabasePath, "enhancement_queue"));
        Assert.Equal(1, CountRows(library.DatabasePath, "selections"));
    }

    [Fact]
    public void UnavailableLaunchersAreForgottenOnlyOnRequestAndNeverWhileTheGameRuns()
    {
        var launcher = CreateAshita("forget", validXipivot: false);
        var requests = new[]
        {
            Request(Connection("forget", "Forget", LauncherKind.Ashita, launcher.LauncherRoot)),
            Request(Connection("gone", "Gone", LauncherKind.Ashita, Path.Combine(_root, "gone"))),
        };
        Assert.True(Assert.Throws<LauncherCleanupBlockedException>(() =>
            CreateService().PreflightLauncherDetach(_root, requests)).CanForget);
        Assert.Equal(0, CreateService().PreflightLauncherDetach(_root, requests, forgetUnavailable: true).ConnectionCount);

        var running = new FederatedAttachmentService(null, (_, _) => throw new InvalidOperationException("Close pol"));
        Assert.False(Assert.Throws<LauncherCleanupBlockedException>(() =>
            running.PreflightLauncherDetach(_root, requests, forgetUnavailable: true)).CanForget);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedReplacementOfAnotherFoundrysLinkReportsTheRealErrorAndLeavesNothingHalfMade(bool otherFolderDeleted)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (library, location, _, endpoint) = CreateStoredConnection("rollback");
        using (library)
        {
            var otherRoot = Path.Combine(_root, "other-foundry");
            var other = CreateGeneration(Path.Combine(otherRoot, "views"), location);
            var service = CreateService();
            service.Attach(location.Id, location.DisplayName, location.GameRoot, other, endpoint);
            if (otherFolderDeleted) Directory.Delete(otherRoot, recursive: true);
            var configuration = File.ReadAllBytes(endpoint.ConfigurationPath);
            var mine = CreateGeneration(library.ViewRoot, location);
            File.WriteAllText(Path.Combine(mine, "attachment-backups"), "a file where the backup folder goes");

            var error = Assert.ThrowsAny<IOException>(() => service.Attach(
                location.Id, location.DisplayName, location.GameRoot, mine, endpoint, replaceOtherFoundry: true));

            Assert.Contains("attachment-backups", error.Message, StringComparison.Ordinal);
            Assert.Equal(configuration, File.ReadAllBytes(endpoint.ConfigurationPath));
            var link = Path.Combine(endpoint.OverlayRoot, $"Texture Foundry - {location.DisplayName}");
            if (otherFolderDeleted)
            {
                Assert.Empty(Directory.EnumerateFileSystemEntries(endpoint.OverlayRoot));
                return;
            }
            Assert.True(service.IsAttachedToGeneration(location.Id, location.DisplayName, other, endpoint));
            Directory.Delete(link, recursive: false);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenamedGameLeavesNoOldLinkOrSettingsEntry(bool attachAgain)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (library, location, connection, endpoint) = CreateStoredConnection("old");
        using (library)
        {
            var service = CreateService();
            service.Attach(location.Id, location.DisplayName, location.GameRoot,
                CreateGeneration(library.ViewRoot, location), endpoint);
            library.RenameLocation(location.Id, "New name");
            location = Assert.Single(library.Locations());

            if (attachAgain)
            {
                var generation = CreateGeneration(library.ViewRoot, location);
                Assert.False(service.IsAttachedToGeneration(
                    location.Id, location.DisplayName, generation, endpoint, allowLegacyNames: false));
                service.Attach(location.Id, location.DisplayName, location.GameRoot, generation, endpoint);
                Assert.Equal(["Texture Foundry - New name"],
                    new DirectoryInfo(endpoint.OverlayRoot).GetFileSystemInfos().Select(item => item.Name));
            }
            else
            {
                var plan = service.PreflightLauncherDetach(library.ViewRoot,
                    [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection)]);
                Assert.Equal(1, service.DetachLauncherConnections(plan));
                Assert.Empty(Directory.EnumerateFileSystemEntries(endpoint.OverlayRoot));
            }
            Assert.DoesNotContain("Old game", File.ReadAllText(endpoint.ConfigurationPath), StringComparison.Ordinal);
            service.DetachLocation(location.Id, location.DisplayName, location.GameRoot, library.ViewRoot, endpoint);
        }
    }

    [Fact]
    public void JunctionPathsMayHoldAmpersandsButNotExpansions()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_root, "R & D ^ 100%", "pack");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "sentinel.txt"), "here");
        var link = Path.Combine(_root, "Texture Foundry - R & D");
        var junctions = new ManagedJunctionService();
        junctions.Create(link, target);
        Assert.Equal("here", File.ReadAllText(Path.Combine(link, "sentinel.txt")));
        junctions.RemoveLeaf(link, target);
        Assert.Throws<InvalidDataException>(() => junctions.Create(Path.Combine(_root, "%TEMP%"), target));
    }

    [Fact]
    public void CommaInAGameNameKeepsWindowersOverlayListWhole()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var library = new FederatedLibrary(Path.Combine(_root, "comma-library"));
        var location = library.RegisterLocation("Retail, test", CreateGame("comma-game"));
        var endpoint = CreateWindower("comma-windower");
        var service = CreateService();
        var generation = CreateGeneration(library.ViewRoot, location);

        service.Attach(location.Id, location.DisplayName, location.GameRoot, generation, endpoint);

        Assert.True(service.IsAttachedToGeneration(location.Id, location.DisplayName, generation, endpoint));
        Assert.Equal(1, service.DetachLocation(
            location.Id, location.DisplayName, location.GameRoot, library.ViewRoot, endpoint));
        Assert.Empty(Directory.EnumerateFileSystemEntries(endpoint.OverlayRoot));
    }

    private (FederatedLibrary Library, GameLocation Location, LauncherConnection Connection, XipivotEndpoint Endpoint)
        CreateStoredConnection(string name)
    {
        var library = new FederatedLibrary(Path.Combine(_root, $"{name}-library"));
        var location = library.RegisterLocation($"{char.ToUpperInvariant(name[0])}{name[1..]} game", CreateGame($"{name}-game"));
        var endpoint = CreateAshita($"{name}-ashita");
        var connection = library.AddLauncherConnection(location.Id, LauncherKind.Ashita, endpoint.LauncherRoot);
        return (library, location, connection, endpoint);
    }

    private static FederatedAttachmentService CreateService(ManagedJunctionService? junctions = null) =>
        new(junctions, (_, _) => { });

    private LauncherDetachRequest Request(LauncherConnection connection) =>
        new(connection.LocationId, connection.LocationId, CreateGame($"{connection.Id}-game"), connection);

    private static LauncherConnection Connection(
        string id,
        string locationName,
        LauncherKind kind,
        string launcherRoot) =>
        new(id, locationName, kind, launcherRoot, null, true, DateTimeOffset.UtcNow);

    private string CreateGame(string name)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(root, "ROM", "1"));
        File.WriteAllBytes(Path.Combine(root, "FTABLE.DAT"), [0x81, 0x00]);
        File.WriteAllBytes(Path.Combine(root, "VTABLE.DAT"), [0x01]);
        File.WriteAllBytes(Path.Combine(root, "ROM", "1", "1.DAT"), [1, 2, 3, 4]);
        return root;
    }

    private XipivotEndpoint CreateAshita(string name, bool validXipivot = true)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(root, "config", "boot"));
        Directory.CreateDirectory(Path.Combine(root, "polplugins"));
        File.WriteAllText(Path.Combine(root, "Ashita-cli.exe"), string.Empty);
        File.WriteAllText(Path.Combine(root, "Ashita.dll"), string.Empty);
        var configuration = Path.Combine(root, "config", "pivot", "pivot.ini");
        var overlayRoot = Path.Combine(root, "overlays");
        if (validXipivot)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configuration)!);
            Directory.CreateDirectory(overlayRoot);
            File.WriteAllText(Path.Combine(root, "polplugins", "pivot.dll"), string.Empty);
            File.WriteAllText(configuration,
                $"[settings]{Environment.NewLine}root_path={overlayRoot}{Environment.NewLine}" +
                $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}");
        }
        return new XipivotEndpoint(LauncherKind.Ashita, root, configuration, overlayRoot);
    }

    private XipivotEndpoint CreateWindower(string name)
    {
        var root = Path.Combine(_root, name);
        var addonRoot = Path.Combine(root, "addons", "XIPivot");
        var configuration = Path.Combine(addonRoot, "data", "settings.xml");
        var overlayRoot = Path.Combine(addonRoot, "data", "DATs");
        Directory.CreateDirectory(Path.Combine(addonRoot, "libs"));
        Directory.CreateDirectory(overlayRoot);
        File.WriteAllText(Path.Combine(root, "Windower.exe"), string.Empty);
        File.WriteAllText(Path.Combine(addonRoot, "XIPivot.lua"), string.Empty);
        File.WriteAllText(Path.Combine(addonRoot, "libs", "_XIPivot.dll"), string.Empty);
        File.WriteAllText(configuration, "<settings><global><overlays /></global></settings>");
        return new XipivotEndpoint(LauncherKind.Windower, root, configuration, overlayRoot);
    }

    private static string CreateGeneration(string viewRoot, GameLocation location)
    {
        var generation = Path.Combine(viewRoot, "generations", location.Id, "generation0001");
        var named = Path.Combine(generation, $"Texture Lab - {location.DisplayName}");
        Directory.CreateDirectory(named);
        File.WriteAllText(Path.Combine(named, "sentinel.txt"), "managed");
        return generation;
    }

    private static void SeedQueueAndSelection(string databasePath, string locationId, string gameRoot)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key)
            VALUES('test:selection',NULL,'test','Test','test');
            INSERT INTO selections(node_id,selected,updated_at_utc)
            VALUES('test:selection',1,'2026-09-03T00:00:00Z');
            INSERT INTO enhancement_queue(
              source_dat_sha256,recipe_id,relative_path,location_id,source_path,state,error,
              policy_mode,scan_policy_json,scan_policy_sha256,updated_at_utc)
            VALUES($source,'faithful-2x','ROM/1/1.DAT',$location,$path,'queued',NULL,
              'default',NULL,NULL,'2026-09-03T00:00:00Z');
            """;
        command.Parameters.AddWithValue("$source", new string('a', 64));
        command.Parameters.AddWithValue("$location", locationId);
        command.Parameters.AddWithValue("$path", Path.Combine(gameRoot, "ROM", "1", "1.DAT"));
        command.ExecuteNonQuery();
    }

    private static int CountRows(string databasePath, string table)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void SetLauncherEnabled(string databasePath, string connectionId, bool enabled)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE launcher_connections SET enabled=$enabled WHERE id=$id;";
        command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        command.Parameters.AddWithValue("$id", connectionId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
        GC.SuppressFinalize(this);
    }
}
