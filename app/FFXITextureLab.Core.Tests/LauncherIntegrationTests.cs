using FFXITextureLab.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class LauncherIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-launchers-{Guid.NewGuid():N}");

    [Theory]
    [InlineData("\r\n", "")]
    [InlineData("\n", "")]
    [InlineData("\r\n", "\r\n\r\n   \r\n")]
    public void AshitaOverlayUpdatesNormalizeOnlySectionSpacingAndStayStable(string newline, string blanks)
    {
        var endpoint = new XipivotEndpoint(LauncherKind.Ashita, _root, "pivot.ini", "overlays");
        var prefix = string.Join(newline, new[] { "; heading  ", "[settings]", "root_path=X", "", "", "[overlays]", "" });
        var suffix = string.Join(newline, new[] { "[other]", "; untouched  ", "", "setting = value  ", "", "" });
        suffix += "; mixed ending\nkeep = exact\r\n\r\n";
        var original = prefix + blanks + "; overlay comment  " + newline + "custom = keep  " + newline
            + "0=User pack" + newline + "1=Old" + newline + suffix;
        var expected = prefix + "; overlay comment  " + newline + "custom = keep  " + newline
            + "0=User pack" + newline + "1=New" + newline + suffix;
        var updated = XipivotConfiguration.ReplaceManagedOverlays(endpoint, original, "key", ["Old"], ["New"]);
        Assert.Equal(expected, updated);
        for (var i = 0; i < 5; i++)
        {
            updated = XipivotConfiguration.ReplaceManagedOverlays(endpoint, updated, "key", ["Old"], ["New"]);
            Assert.Equal(expected, updated);
        }
        Assert.Equal(["User pack", "New"], XipivotConfiguration.ReadOverlayValues(endpoint, updated));
    }

    [Fact]
    public void AshitaFinalOverlaySectionAddRemoveAndReorderAreByteStable()
    {
        var endpoint = new XipivotEndpoint(LauncherKind.Ashita, _root, "pivot.ini", "overlays");
        var text = "[overlays]\r\n0=User pack\r\n";
        foreach (var names in new[] { new[] { "A", "B" }, new[] { "B", "A" }, new[] { "B" }, Array.Empty<string>() })
        {
            text = XipivotConfiguration.ReplaceManagedOverlays(endpoint, text, "key", ["A", "B"], names);
            var expected = "[overlays]\r\n" + string.Concat(new[] { "User pack" }.Concat(names)
                .Select((value, index) => $"{index}={value}\r\n"));
            Assert.Equal(expected, text);
            for (var i = 0; i < 5; i++)
                Assert.Equal(text, XipivotConfiguration.ReplaceManagedOverlays(endpoint, text, "key", ["A", "B"], names));
        }
        var removed = XipivotConfiguration.RemoveOverlays(endpoint, text, ["User pack"]);
        Assert.Equal("[overlays]\r\n", removed);
        Assert.Equal(removed, XipivotConfiguration.RemoveOverlays(endpoint, removed, ["User pack"]));
    }

    [Fact]
    public void WindowerDiscoveryFindsAValidGameInTheNearbyBundledLayout()
    {
        var launcher = CreateWindower(Path.Combine(_root, "PromathiaXI", "Windower"));
        var game = CreateGameTables(Path.Combine(
            _root, "PromathiaXI", "Game", "SquareEnix", "FINAL FANTASY XI"));

        var discovered = LauncherIntegration.FindGameRoots(LauncherKind.Windower, launcher);

        Assert.Equal([game], discovered);
    }

    [Fact]
    public void AshitaDiscoveryCanUseAnAbsoluteExecutablePathOutsideTheLauncherTree()
    {
        var launcher = CreateAshita(Path.Combine(_root, "launchers", "Ashita"));
        var game = CreateGameTables(Path.Combine(_root, "games", "retail", "FINAL FANTASY XI"));
        var executable = Path.Combine(game, "pol.exe");
        File.WriteAllText(executable, string.Empty);
        File.WriteAllText(
            Path.Combine(launcher, "config", "boot", "retail.ini"),
            $"executable=\"{executable}\"{Environment.NewLine}");

        var discovered = LauncherIntegration.FindGameRoots(LauncherKind.Ashita, launcher);

        Assert.Equal([game], discovered);
    }

    [Fact]
    public void WindowerXmlElevenRoundTripsOnlyTheOverlayValue()
    {
        var launcher = CreateWindower(Path.Combine(_root, "Windower"));
        var config = Path.Combine(launcher, "addons", "XIPivot", "data", "settings.xml");
        var overlayRoot = Path.Combine(launcher, "addons", "XIPivot", "data", "DATs");
        var endpoint = new XipivotEndpoint(LauncherKind.Windower, launcher, config, overlayRoot);
        var original = """
            <?xml version="1.1" ?>
            <settings>
                <global>
                    <overlays>XI-View,Texture Lab - Old</overlays>
                    <unrelated>keep-me</unrelated>
                </global>
            </settings>
            """;

        var updated = XipivotConfiguration.ReplaceManagedOverlays(
            endpoint,
            original,
            "abcdefgh",
            ["Texture Lab - Old"],
            ["Texture Lab - PromathiaXI", "Texture Lab - Shared"]);

        Assert.Contains("<?xml version=\"1.1\" ?>", updated, StringComparison.Ordinal);
        Assert.Contains("<unrelated>keep-me</unrelated>", updated, StringComparison.Ordinal);
        Assert.Equal(
            ["XI-View", "Texture Lab - PromathiaXI", "Texture Lab - Shared"],
            XipivotConfiguration.ReadOverlayValues(endpoint, updated));
    }

    [Fact]
    public void WindowerEmptyOverlayElementCanReceiveItsFirstManagedPack()
    {
        var launcher = CreateWindower(Path.Combine(_root, "empty-Windower"));
        var config = Path.Combine(launcher, "addons", "XIPivot", "data", "settings.xml");
        var overlayRoot = Path.Combine(launcher, "addons", "XIPivot", "data", "DATs");
        var endpoint = new XipivotEndpoint(LauncherKind.Windower, launcher, config, overlayRoot);
        var original = File.ReadAllText(config);

        var updated = XipivotConfiguration.ReplaceManagedOverlays(
            endpoint, original, "abcdefgh", [], ["Texture Lab - PromathiaXI"]);

        Assert.Contains("<overlays>Texture Lab - PromathiaXI</overlays>", updated, StringComparison.Ordinal);
        Assert.Equal(["Texture Lab - PromathiaXI"], XipivotConfiguration.ReadOverlayValues(endpoint, updated));
    }

    [Fact]
    public void DiagnosticsKeepLauncherProblemsSpecific()
    {
        var missingRoot = new LauncherConnection(
            "missing", "game", LauncherKind.Ashita, Path.Combine(_root, "missing"), null, true,
            DateTimeOffset.UtcNow);
        var incompleteWindower = Path.Combine(_root, "incomplete-windower");
        Directory.CreateDirectory(incompleteWindower);
        File.WriteAllText(Path.Combine(incompleteWindower, "Windower.exe"), string.Empty);
        var missingXipivot = new LauncherConnection(
            "windower", "game", LauncherKind.Windower, incompleteWindower, null, true,
            DateTimeOffset.UtcNow);
        var validAshitaRoot = CreateAshita(Path.Combine(_root, "diagnostic-ashita"));
        var validAshita = new LauncherConnection(
            "ashita", "game", LauncherKind.Ashita, validAshitaRoot, null, true,
            DateTimeOffset.UtcNow);

        Assert.Equal(LauncherDiagnosticCode.MissingLauncherFolder,
            LauncherIntegration.Inspect(missingRoot).Code);
        Assert.Equal(LauncherDiagnosticCode.MissingXipivot,
            LauncherIntegration.Inspect(missingXipivot).Code);
        Assert.True(LauncherIntegration.Inspect(validAshita).IsReady);
    }

    [Fact]
    public void LibraryStoresOneConnectionPerLauncherKindAndReplacesItsFolder()
    {
        var libraryRoot = Path.Combine(_root, "library");
        var game = CreateGameTables(Path.Combine(_root, "game", "FINAL FANTASY XI"));
        var ashita = CreateAshita(Path.Combine(_root, "portable", "Ashita"));
        var movedAshita = CreateAshita(Path.Combine(_root, "moved", "Ashita"));
        var windower = CreateWindower(Path.Combine(_root, "portable", "Windower"));
        string locationId;
        string ashitaConnectionId;

        using (var library = new FederatedLibrary(libraryRoot))
        {
            locationId = library.RegisterLocation("My FFXI", game).Id;
            var first = library.AddLauncherConnection(locationId, LauncherKind.Ashita, ashita);
            var duplicate = library.AddLauncherConnection(locationId, LauncherKind.Ashita, ashita);
            _ = library.AddLauncherConnection(locationId, LauncherKind.Windower, windower);
            var replacement = library.AddLauncherConnection(locationId, LauncherKind.Ashita, movedAshita);
            ashitaConnectionId = first.Id;

            Assert.Equal(first.Id, duplicate.Id);
            Assert.Equal(first.Id, replacement.Id);
            Assert.Equal(movedAshita, replacement.LauncherRoot);
            Assert.Equal(2, library.LauncherConnections(locationId).Count);
        }

        using (var reopened = new FederatedLibrary(libraryRoot))
        {
            Assert.Equal(
                [LauncherKind.Ashita, LauncherKind.Windower],
                reopened.LauncherConnections(locationId).Select(item => item.Kind).ToArray());
            Assert.Equal(movedAshita, reopened.LauncherConnections(locationId)
                .Single(item => item.Kind == LauncherKind.Ashita).LauncherRoot);
            reopened.RemoveLauncherConnection(ashitaConnectionId);
            Assert.Single(reopened.LauncherConnections(locationId));
        }
    }

    [Fact]
    public void LegacyDuplicateLauncherFoldersArePreservedForExplicitResolution()
    {
        var libraryRoot = Path.Combine(_root, "duplicate-library");
        var game = CreateGameTables(Path.Combine(_root, "duplicate-game", "FINAL FANTASY XI"));
        var firstRoot = CreateAshita(Path.Combine(_root, "duplicate-first", "Ashita"));
        var secondRoot = CreateAshita(Path.Combine(_root, "duplicate-second", "Ashita"));
        string locationId;
        using (var library = new FederatedLibrary(libraryRoot))
        {
            locationId = library.RegisterLocation("Duplicate FFXI", game).Id;
            library.AddLauncherConnection(locationId, LauncherKind.Ashita, firstRoot);
        }
        using (var connection = new SqliteConnection(
                   $"Data Source={Path.Combine(libraryRoot, "library.sqlite3")};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO launcher_connections(
                  id,location_id,kind,launcher_root,config_relative_path,enabled,updated_at_utc)
                VALUES('legacy-duplicate',$location,'ashita',$root,'',1,'2026-08-31T00:00:00Z');
                """;
            command.Parameters.AddWithValue("$location", locationId);
            command.Parameters.AddWithValue("$root", secondRoot);
            command.ExecuteNonQuery();
        }

        using var reopened = new FederatedLibrary(libraryRoot);
        var error = Assert.Throws<InvalidOperationException>(() =>
            reopened.AddLauncherConnection(locationId, LauncherKind.Ashita, firstRoot));

        Assert.Contains("multiple Ashita folders", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, reopened.LauncherConnections(locationId).Count);
    }

    [Fact]
    public void SchemaThreeIsRejectedWithoutImportingNearbyAshitaConnection()
    {
        var libraryRoot = Path.Combine(_root, "legacy-library");
        Directory.CreateDirectory(libraryRoot);
        var bundle = Path.Combine(_root, "legacy-bundle");
        var ashita = CreateAshita(Path.Combine(bundle, "Ashita"));
        var game = CreateGameTables(Path.Combine(bundle, "Game", "SquareEnix", "FINAL FANTASY XI"));
        var database = Path.Combine(libraryRoot, "library.sqlite3");
        using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE schema_info(version INTEGER NOT NULL);
                INSERT INTO schema_info(version) VALUES(3);
                CREATE TABLE locations(
                  id TEXT PRIMARY KEY, display_name TEXT NOT NULL COLLATE NOCASE UNIQUE,
                  game_root TEXT NOT NULL COLLATE NOCASE UNIQUE, enabled INTEGER NOT NULL DEFAULT 1,
                  current_generation_id TEXT NULL, updated_at_utc TEXT NOT NULL);
                INSERT INTO locations(id,display_name,game_root,enabled,updated_at_utc)
                VALUES('legacy','Legacy FFXI',$root,1,'2026-08-30T00:00:00Z');
                """;
            command.Parameters.AddWithValue("$root", game);
            command.ExecuteNonQuery();
        }

        var error = Assert.Throws<InvalidDataException>(() => new FederatedLibrary(libraryRoot));
        Assert.Contains("dedicated version-7 migration", error.Message);
        using var reopened = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
        reopened.Open();
        using var verify = reopened.CreateCommand();
        verify.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='launcher_connections';";
        Assert.Equal(0L, verify.ExecuteScalar());
    }

    [Fact]
    public void WindowerEndpointAttachesAndDetachesWithoutChangingOtherSettings()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var launcher = CreateWindower(Path.Combine(_root, "Windower"));
        var config = Path.Combine(launcher, "addons", "XIPivot", "data", "settings.xml");
        var overlayRoot = Path.Combine(launcher, "addons", "XIPivot", "data", "DATs");
        File.WriteAllText(config, """
            <?xml version="1.1" ?>
            <settings><global><overlays>XI-View</overlays><unrelated>keep-me</unrelated></global></settings>
            """);
        var endpoint = new XipivotEndpoint(LauncherKind.Windower, launcher, config, overlayRoot);
        var generation = Path.Combine(_root, "library", "views", "generations", "generation0001");
        var delta = Path.Combine(generation, "Texture Lab - PromathiaXI");
        var shared = Path.Combine(generation, "Texture Lab Upscale");
        Directory.CreateDirectory(delta);
        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(delta, "delta.txt"), "delta");
        File.WriteAllText(Path.Combine(shared, "shared.txt"), "shared");
        var service = new FederatedAttachmentService(ensureGameNotRunning: (_, _) => { });

        var attachment = service.Attach(
            "abcdefgh12345678", "PromathiaXI", Path.Combine(_root, "game"), generation, endpoint);

        Assert.Equal(
            ["XI-View", "Texture Foundry - PromathiaXI", "Texture Foundry - Shared"],
            XipivotConfiguration.ReadOverlayValues(endpoint, File.ReadAllText(config)));
        Assert.All(attachment.JunctionPaths, path => Assert.True(Directory.Exists(path)));
        Assert.Contains("<unrelated>keep-me</unrelated>", File.ReadAllText(config), StringComparison.Ordinal);

        service.Detach(attachment);

        Assert.Equal(["XI-View"], XipivotConfiguration.ReadOverlayValues(endpoint, File.ReadAllText(config)));
        Assert.All(attachment.JunctionPaths, path => Assert.False(Directory.Exists(path)));
        Assert.Equal("delta", File.ReadAllText(Path.Combine(delta, "delta.txt")));
        Assert.Equal("shared", File.ReadAllText(Path.Combine(shared, "shared.txt")));
    }

    private string CreateAshita(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "config", "boot"));
        Directory.CreateDirectory(Path.Combine(root, "config", "pivot"));
        Directory.CreateDirectory(Path.Combine(root, "polplugins"));
        var overlays = Path.Combine(root, "overlays");
        Directory.CreateDirectory(overlays);
        File.WriteAllText(Path.Combine(root, "Ashita-cli.exe"), string.Empty);
        File.WriteAllText(Path.Combine(root, "Ashita.dll"), string.Empty);
        File.WriteAllText(Path.Combine(root, "polplugins", "pivot.dll"), string.Empty);
        File.WriteAllText(
            Path.Combine(root, "config", "pivot", "pivot.ini"),
            $"[settings]{Environment.NewLine}root_path={overlays}{Environment.NewLine}[overlays]{Environment.NewLine}");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    private string CreateWindower(string root)
    {
        var addon = Path.Combine(root, "addons", "XIPivot");
        var data = Path.Combine(addon, "data");
        Directory.CreateDirectory(Path.Combine(addon, "libs"));
        Directory.CreateDirectory(Path.Combine(data, "DATs"));
        File.WriteAllText(Path.Combine(root, "Windower.exe"), string.Empty);
        File.WriteAllText(Path.Combine(addon, "XIPivot.lua"), string.Empty);
        File.WriteAllText(Path.Combine(addon, "libs", "_XIPivot.dll"), string.Empty);
        File.WriteAllText(
            Path.Combine(data, "settings.xml"),
            "<?xml version=\"1.1\" ?><settings><global><overlays /></global></settings>");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    private static string CreateGameTables(string root)
    {
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "FTABLE.DAT"), []);
        File.WriteAllBytes(Path.Combine(root, "VTABLE.DAT"), []);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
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
