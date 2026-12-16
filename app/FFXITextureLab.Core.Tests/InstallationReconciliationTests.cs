using System.Buffers.Binary;
using System.Text.Json;
using FFXITextureLab.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class InstallationReconciliationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-reconcile-{Guid.NewGuid():N}");

    [Fact]
    public void StartupAddChangeAndCheckShareTheUnifiedUiBoundary()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FFXITextureLab.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var source = File.ReadAllText(Path.Combine(directory!.FullName, "app", "FFXITextureLab", "LibraryWindow.xaml.cs"));

        Assert.Equal(4, CountOccurrences(source, "new InstallationReconciliationTarget("));
        Assert.Contains("return library.ReconcileInstallationAsync(target, _pythonWorker", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ReconcileLocationInBackgroundAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ImportLogicalCatalogs(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("library.RepointLocation(", source, StringComparison.Ordinal);
        Assert.Contains("ChooseNav.IsEnabled = workflowAvailable;", source, StringComparison.Ordinal);
        Assert.Contains("var workflowAvailable = _startupState == StartupState.Ready && !running;", source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void NoUsableLibraryUsesTheCompactSharedLibrariesRail()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FFXITextureLab.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var source = File.ReadAllText(Path.Combine(directory!.FullName, "app", "FFXITextureLab", "LibraryWindow.xaml.cs"));
        var xaml = File.ReadAllText(Path.Combine(directory.FullName, "app", "FFXITextureLab", "LibraryWindow.xaml"));

        Assert.Contains("ReadyLibrariesRailContent.Visibility = showReadyLibraries || showNoUsableLibrary", source,
            StringComparison.Ordinal);
        Assert.Contains("ReadyLibrariesInfoPanel.Visibility = showReadyLibraries || showNoUsableLibrary", source,
            StringComparison.Ordinal);
        Assert.Contains("ReadyCheckInstallationsButton.Visibility = showReadyLibraries || showNoUsableLibrary", source,
            StringComparison.Ordinal);
        Assert.Contains("ReadyCheckInstallationsButton.IsEnabled = idle && enhancementIdle && hasEnabledLocations", source,
            StringComparison.Ordinal);
        Assert.Contains("var locations = _library.Locations().Where(item => item.Enabled).ToArray();", source,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Disabled games are inspected only.", xaml, StringComparison.Ordinal);
        Assert.Contains("ReadyLibrariesSummaryRail.VerticalAlignment = showLoadFailed", source,
            StringComparison.Ordinal);
        Assert.Contains("Enable a game to continue.", source, StringComparison.Ordinal);
        Assert.Contains("A game needs attention. Check installations to continue.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("NoUsableLibraryRailContent", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("LIBRARY RECOVERY", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("HOW TO CONTINUE", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ReviewNoUsableLibraryButton_Click", source, StringComparison.Ordinal);
        Assert.Contains("Click=\"RescanAllButton_Click\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"AddGameButton_Click\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddPublishesCompleteStateAndFailurePublishesNothing()
    {
        var game = CreateGame("add", 1);
        using var library = new FederatedLibrary(Path.Combine(_root, "library"));
        var provider = new FixtureCatalogProvider(_root);

        var result = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Added", game), provider);

        var location = Assert.Single(library.Locations());
        Assert.Equal(result.LocationId, location.Id);
        Assert.NotNull(location.SourceFingerprint);
        Assert.Single(library.ActiveDatPage(location.Id, 0, 10));
        Assert.True(Count(library.DatabasePath,
            "SELECT COUNT(*) FROM logical_location_path_membership WHERE location_id=$id;", location.Id) > 0);

        provider.FailBuild = true;
        var otherGame = CreateGame("failed-add", 2);
        await Assert.ThrowsAsync<InvalidDataException>(() => library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Failed", otherGame), provider));
        Assert.Single(library.Locations());
    }

    [Fact]
    public async Task CheckReusesCatalogAndUnchangedInventoryWithoutWritesOrHashes()
    {
        var game = CreateGame("reuse", 1);
        using var library = new FederatedLibrary(Path.Combine(_root, "library"));
        var provider = new FixtureCatalogProvider(_root);
        var added = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Reuse", game), provider);
        var beforeMembership = Count(library.DatabasePath,
            "SELECT COUNT(*) FROM logical_location_path_membership WHERE location_id=$id;", added.LocationId);
        // A current catalog is already in the database: loading the file again would fail here.
        File.WriteAllText(Assert.Single(Directory.GetFiles(_root, "catalog-*.json")), "not read");

        var checkedAgain = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(added.LocationId, "Reuse", game), provider);

        Assert.Equal(1, provider.BuildCount);
        Assert.Equal(0, checkedAgain.HashedFileCount);
        Assert.Equal(0, checkedAgain.InsertedRowCount);
        Assert.Equal(0, checkedAgain.UpdatedRowCount);
        Assert.Equal(0, checkedAgain.DeletedRowCount);
        Assert.Equal(beforeMembership, Count(library.DatabasePath,
            "SELECT COUNT(*) FROM logical_location_path_membership WHERE location_id=$id;", added.LocationId));
    }

    [Fact]
    public async Task ChangedInstallationCannotWriteAnotherInstallationsMembership()
    {
        var firstGame = CreateGame("first", 1);
        var secondGame = CreateGame("second", 1);
        using var library = new FederatedLibrary(Path.Combine(_root, "library"));
        var provider = new FixtureCatalogProvider(_root);
        var first = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "First", firstGame), provider);
        var second = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Second", secondGame), provider);
        using (var connection = Open(library.DatabasePath))
        using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = $"""
                CREATE TRIGGER protect_second_delete BEFORE DELETE ON logical_location_path_membership
                WHEN OLD.location_id='{second.LocationId}' BEGIN SELECT RAISE(ABORT,'cross-location delete'); END;
                CREATE TRIGGER protect_second_insert BEFORE INSERT ON logical_location_path_membership
                WHEN NEW.location_id='{second.LocationId}' BEGIN SELECT RAISE(ABORT,'cross-location insert'); END;
                CREATE TRIGGER protect_second_inventory_delete BEFORE DELETE ON installation_inventory
                WHEN OLD.location_id='{second.LocationId}' BEGIN SELECT RAISE(ABORT,'cross-location inventory delete'); END;
                CREATE TRIGGER protect_second_inventory_update BEFORE UPDATE ON installation_inventory
                WHEN OLD.location_id='{second.LocationId}' BEGIN SELECT RAISE(ABORT,'cross-location inventory update'); END;
                CREATE TRIGGER protect_second_inventory_insert BEFORE INSERT ON installation_inventory
                WHEN NEW.location_id='{second.LocationId}' BEGIN SELECT RAISE(ABORT,'cross-location inventory insert'); END;
                """;
            trigger.ExecuteNonQuery();
        }
        File.AppendAllText(Path.Combine(firstGame, "ROM", "1", "1.DAT"), "changed");

        await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(first.LocationId, "First", firstGame), provider);

        Assert.True(Count(library.DatabasePath,
            "SELECT COUNT(*) FROM logical_location_path_membership WHERE location_id=$id;", second.LocationId) > 0);
    }

    [Fact]
    public async Task ChangeFolderOrCatalogFailurePreservesOldAuthoritativeState()
    {
        var firstGame = CreateGame("old", 1);
        var secondGame = CreateGame("new", 2);
        using var library = new FederatedLibrary(Path.Combine(_root, "library"));
        var provider = new FixtureCatalogProvider(_root);
        var added = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Moving", firstGame), provider);
        var oldLocation = library.Locations().Single();
        var oldHash = library.ActiveDatPage(added.LocationId, 0, 10).Single().Sha256;
        var oldCatalog = library.PreviousCatalogImportPath(added.LocationId);
        provider.FailBuild = true;

        await Assert.ThrowsAsync<InvalidDataException>(() => library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(added.LocationId, "Moving", secondGame), provider));

        Assert.Equal(oldLocation, library.Locations().Single());
        Assert.Equal(oldHash, library.ActiveDatPage(added.LocationId, 0, 10).Single().Sha256);
        Assert.Equal(oldCatalog, library.PreviousCatalogImportPath(added.LocationId));
    }

    [Fact]
    public async Task CatalogPublicationSqlFailureRollsBackInventoryAndMembershipTogether()
    {
        var game = CreateGame("sql-failure", 1);
        using var library = new FederatedLibrary(Path.Combine(_root, "library"));
        var provider = new FixtureCatalogProvider(_root);
        var added = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Atomic", game), provider);
        var oldLocation = library.Locations().Single();
        var oldInventory = library.ActiveDatPage(added.LocationId, 0, 10).Single();
        var oldCatalog = library.PreviousCatalogImportPath(added.LocationId);
        using (var connection = Open(library.DatabasePath))
        using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = """
                CREATE TRIGGER reject_catalog_update BEFORE UPDATE ON catalog_imports
                BEGIN SELECT RAISE(ABORT,'fixture catalog publication failure'); END;
                """;
            trigger.ExecuteNonQuery();
        }
        File.AppendAllText(Path.Combine(game, "ROM", "1", "1.DAT"), "changed");

        await Assert.ThrowsAsync<SqliteException>(() => library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(added.LocationId, "Atomic", game), provider));

        Assert.Equal(oldLocation, library.Locations().Single());
        Assert.Equal(oldInventory, library.ActiveDatPage(added.LocationId, 0, 10).Single());
        Assert.Equal(oldCatalog, library.PreviousCatalogImportPath(added.LocationId));
        Assert.True(File.Exists(oldCatalog));
        Assert.True(Count(library.DatabasePath,
            "SELECT COUNT(*) FROM logical_location_path_membership WHERE location_id=$id;", added.LocationId) > 0);
    }

    [Fact]
    public async Task SharedNodeAndSelectionSurviveOneLocationsCatalogReplacement()
    {
        var firstGame = CreateGame("shared-first", 1);
        var secondGame = CreateGame("shared-second", 1);
        using var library = new FederatedLibrary(Path.Combine(_root, "library"));
        var provider = new FixtureCatalogProvider(_root);
        var first = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "First", firstGame), provider);
        _ = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Second", secondGame), provider);
        library.SetLogicalSelection("zone:test", true);
        provider.IncludeCollection = false;
        File.AppendAllText(Path.Combine(firstGame, "ROM", "1", "1.DAT"), "changed");

        await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(first.LocationId, "First", firstGame), provider);

        Assert.Equal(1, Count(library.DatabasePath,
            "SELECT COUNT(*) FROM selections WHERE node_id='zone:test' AND selected=1;", null));
        Assert.Equal(1, Count(library.DatabasePath,
            "SELECT COUNT(*) FROM logical_location_path_membership WHERE node_id='zone:test';", null));
    }

    [Fact]
    public void FinishedSelectContentRowsRemainVisibleButNonSelectableAcrossEveryProjection()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FFXITextureLab.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var source = File.ReadAllText(Path.Combine(directory!.FullName, "app", "FFXITextureLab", "LibraryWindow.xaml.cs"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        static string Method(string text, string start, string end)
        {
            var startAt = text.IndexOf(start, StringComparison.Ordinal);
            var endAt = text.IndexOf(end, startAt + start.Length, StringComparison.Ordinal);
            Assert.True(startAt >= 0 && endAt > startAt);
            return text[startAt..endAt];
        }
        var world = Method(source, "private IReadOnlyList<ChoiceTreeNode> BuildWorldChoices()",
            "private IReadOnlyList<ChoiceTreeNode> BuildNormalChoices(string parentId)");
        var normal = Method(source, "private ChoiceTreeNode BuildNormalChoice(LogicalNodeSummary node)",
            "private ChoiceTreeNode BuildFlatChoice(LogicalNodeSummary node)");
        var deferred = Method(source, "private ChoiceTreeNode BuildFlatChoice(LogicalNodeSummary node)",
            "private ChoiceTreeNode ParentChoice(");

        Assert.Contains("completion == \"Finished\" ? false : SelectionState(matches.Select(item => item.Selected))", world,
            StringComparison.Ordinal);
        Assert.Contains("completion == \"Finished\" ? [] : ids", world, StringComparison.Ordinal);
        Assert.Contains("completion == \"Finished\" ? false : node.Selected", normal, StringComparison.Ordinal);
        Assert.Contains("completion == \"Finished\" ? [] : [node.Id]", normal, StringComparison.Ordinal);
        Assert.Contains("completion == \"Finished\" ? false : node.Selected", deferred, StringComparison.Ordinal);
        Assert.Contains("completion == \"Finished\" ? [] : [node.Id]", deferred, StringComparison.Ordinal);
        Assert.Contains("var selectableChildren = children.Where(item => item.IsSelectable).ToArray();", source,
            StringComparison.Ordinal);
        Assert.Contains("public bool IsSelectable => SelectableLogicalNodeIds.Count > 0;", source,
            StringComparison.Ordinal);
        Assert.Contains("_allSupportedChoiceIds = supportedChoiceRows", source, StringComparison.Ordinal);
        Assert.Contains(".Where(item => item.IsSelectable)", source, StringComparison.Ordinal);
        Assert.Contains("AllSupportedCheckBox.IsEnabled = _completionSummaryReady && _allSupportedChoiceIds.Count > 0;",
            source, StringComparison.Ordinal);
        Assert.Contains("_selectableFamilyChoiceIds = selectableRows", source, StringComparison.Ordinal);
        Assert.Contains("_library.SetLogicalSelections(\n            _selectableFamilyChoiceIds", source,
            StringComparison.Ordinal);
        Assert.DoesNotContain("_library.SetLogicalSelection(\n            _selectedFamily.Id", source,
            StringComparison.Ordinal);
        Assert.Contains("completion == \"Finished\" ? [] : [node.Id]", normal, StringComparison.Ordinal);
        Assert.Contains("availableChildren.Select(BuildFlatChoice).SelectMany(item => item.SelectableLogicalNodeIds)",
            normal, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding IsSelectable}\"", File.ReadAllText(
            Path.Combine(directory.FullName, "app", "FFXITextureLab", "LibraryWindow.xaml")), StringComparison.Ordinal);
    }

    [Fact]
    public void PacksIsTheOnlyUserFacingActivationAuthority()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FFXITextureLab.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var source = File.ReadAllText(Path.Combine(directory!.FullName, "app", "FFXITextureLab", "LibraryWindow.xaml.cs"));
        var packs = File.ReadAllText(Path.Combine(directory.FullName, "app", "FFXITextureLab", "LibraryWindow.Packs.cs"));
        var xaml = File.ReadAllText(Path.Combine(directory.FullName, "app", "FFXITextureLab", "LibraryWindow.xaml"));

        // The pointer-based Use saved textures control is retired; the finished state points at Packs.
        Assert.DoesNotContain("Use saved textures", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Enhance and use saved textures", source, StringComparison.Ordinal);
        Assert.Contains("Choose which pack is active in game from Packs.", source, StringComparison.Ordinal);
        Assert.Contains("Content=\"Start enhancement\"", xaml, StringComparison.Ordinal);
        // Staging follows the active pack everywhere the window prepares XIPivot views.
        Assert.DoesNotContain("library.ImportedPackCandidates(", source, StringComparison.Ordinal);
        Assert.Equal(3, source.Split("library.StagingCandidates(location.Id)").Length - 1);
        // Enhance/Stop record and activate the run's pack before the shared synchronization.
        Assert.Contains("if (runRecipeId is not null) RecordRunTexturePack(runRecipeId);", source, StringComparison.Ordinal);
        Assert.Contains("synchronizeFinishedWork = _enhancementCompletedThisRun > 0;", source, StringComparison.Ordinal);
        Assert.Contains("_library.RecordTexturePackForRun(recipeId, _effectiveEnhanceRecipes.Identity", packs, StringComparison.Ordinal);
        // Packs is a top-level workspace and the decorative Libraries dot is gone.
        Assert.Contains("x:Name=\"PacksNav\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PacksPage\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"●\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Some FFXI files mix environment and effects textures", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"CreatePackEnvironmentCombo\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"CreatePackEverythingElseCombo\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Tag=\"4-double\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SizeSelectorSegments\" Columns=\"3\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Delete selected\"", xaml, StringComparison.Ordinal);
        // One stable action row targets the selected pack; rows carry no buttons and no Active text.
        foreach (var name in new[] { "ActivatePackButton", "RenamePackButton", "DeletePackButton" })
            Assert.Contains($"x:Name=\"{name}\"", xaml, StringComparison.Ordinal);
        var packRow = xaml[xaml.IndexOf("x:Name=\"PacksList\"", StringComparison.Ordinal)..xaml.IndexOf("x:Name=\"CreatePackEnvironmentCombo\"", StringComparison.Ordinal)];
        Assert.DoesNotContain("<Button", packRow, StringComparison.Ordinal);
        // Active is a compact badge in its own right-hand column; rows use the normal selection style.
        Assert.Contains("Text=\"Active\"", packRow, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"PackListItem\" TargetType=\"ListBoxItem\" BasedOn=\"{StaticResource SquareListItem}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ActiveRule", xaml, StringComparison.Ordinal);
        Assert.Contains("<Trigger Property=\"Content\" Value=\"{x:Null}\"><Setter Property=\"Visibility\" Value=\"Collapsed\"/></Trigger>", xaml, StringComparison.Ordinal);
        Assert.Contains("In active pack", packs, StringComparison.Ordinal);
        Assert.Contains("Already exists as", packs, StringComparison.Ordinal);
        Assert.Contains("!BuildVariants.IsDoublePassFourX", packs, StringComparison.Ordinal);
        Assert.Contains("ActivateTexturePack(row.Id, explicitChoice: true)", packs, StringComparison.Ordinal);
        // Detail + Color chips in the dropdown item, both pack sides and the set row: 8 uses of one template.
        Assert.Equal(8, xaml.Split("Style=\"{StaticResource PackTagHost}\"").Length - 1);
        var packsPage = xaml[xaml.IndexOf("x:Name=\"PacksPage\"", StringComparison.Ordinal)..xaml.IndexOf("x:Name=\"OptionsPage\"", StringComparison.Ordinal)];
        Assert.DoesNotContain("Duplicate", packsPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyEffectsFamilyMovesSafelyWhileAnotherInstallationStillOwnsTheSharedNode()
    {
        var firstGame = CreateGame("legacy-effects-first", 1);
        var secondGame = CreateGame("legacy-effects-second", 2);
        using var library = new FederatedLibrary(Path.Combine(_root, "legacy-effects-library"));
        var provider = new FixtureCatalogProvider(_root)
        {
            IncludeCollection = false,
            EntryCategory = "effect",
        };
        var first = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "First", firstGame), provider);
        var second = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Second", secondGame), provider);
        library.SetLogicalSelection("identity:effect", true);

        using (var connection = Open(library.DatabasePath))
        using (var legacy = connection.CreateCommand())
        {
            legacy.CommandText = """
                INSERT OR IGNORE INTO logical_nodes(id,parent_id,kind,label,sort_key)
                VALUES('family:other',NULL,'family','Other','Other');
                UPDATE logical_nodes SET parent_id='family:other' WHERE id='identity:effect';
                """;
            legacy.ExecuteNonQuery();
        }
        var firstFingerprint = library.Locations().Single(item => item.Id == first.LocationId).SourceFingerprint;
        var firstCatalog = library.PreviousCatalogImportPath(first.LocationId);
        var secondCatalog = library.PreviousCatalogImportPath(second.LocationId);
        File.AppendAllText(Path.Combine(firstGame, "ROM", "1", "1.DAT"), "changed");

        using (var connection = Open(library.DatabasePath))
        using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = """
                CREATE TRIGGER reject_legacy_effects_catalog_update BEFORE UPDATE ON catalog_imports
                BEGIN SELECT RAISE(ABORT,'fixture effects publication failure'); END;
                """;
            trigger.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<SqliteException>(() => library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(first.LocationId, "First", firstGame), provider));

        Assert.Equal("family:other", Scalar(library.DatabasePath,
            "SELECT parent_id FROM logical_nodes WHERE id='identity:effect';"));
        Assert.Equal(2, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='identity:effect';", null));
        Assert.Equal(firstFingerprint, library.Locations().Single(item => item.Id == first.LocationId).SourceFingerprint);
        Assert.Equal(firstCatalog, library.PreviousCatalogImportPath(first.LocationId));
        Assert.Equal(secondCatalog, library.PreviousCatalogImportPath(second.LocationId));

        using (var connection = Open(library.DatabasePath))
        using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = "DROP TRIGGER reject_legacy_effects_catalog_update;";
            trigger.ExecuteNonQuery();
        }
        await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(first.LocationId, "First", firstGame), provider);

        Assert.Equal("family:effects", Scalar(library.DatabasePath,
            "SELECT parent_id FROM logical_nodes WHERE id='identity:effect';"));
        Assert.Equal(2, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='identity:effect';", null));
        Assert.True(Assert.Single(library.LogicalNodes("family:effects"),
            node => node.Id == "identity:effect").Selected);
        Assert.NotEqual(firstCatalog, library.PreviousCatalogImportPath(first.LocationId));
        Assert.Equal(secondCatalog, library.PreviousCatalogImportPath(second.LocationId));

        File.AppendAllText(Path.Combine(secondGame, "ROM", "1", "1.DAT"), "changed");
        await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(second.LocationId, "Second", secondGame), provider);

        Assert.Equal("family:effects", Scalar(library.DatabasePath,
            "SELECT parent_id FROM logical_nodes WHERE id='identity:effect';"));
        Assert.Equal(2, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='identity:effect';", null));
        Assert.NotEqual(secondCatalog, library.PreviousCatalogImportPath(second.LocationId));
    }

    [Fact]
    public async Task PreVersionedCompositionMigratesEffectsAndPlayableHierarchyOneInstallationAtATime()
    {
        var firstGame = CreateGameWithFiles("composition-first", 1, 2, 3, 4);
        var secondGame = CreateGameWithFiles("composition-second", 5, 6, 7, 8);
        using var library = new FederatedLibrary(Path.Combine(_root, "composition-library"));
        var provider = new CompositionV3CatalogProvider(_root);
        var first = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "First", firstGame), provider);
        var second = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Second", secondGame), provider);

        using (var connection = Open(library.DatabasePath))
        using (var legacy = connection.CreateCommand())
        {
            legacy.CommandText = """
                INSERT OR IGNORE INTO logical_nodes(id,parent_id,kind,label,sort_key)
                VALUES('family:other',NULL,'family','Other','Other');
                INSERT OR IGNORE INTO logical_nodes(id,parent_id,kind,label,sort_key)
                VALUES('family:equipment',NULL,'family','Equipment','Equipment');
                UPDATE logical_nodes SET parent_id='family:other' WHERE id='identity:effect';
                UPDATE logical_nodes SET label='Elvaan characters',sort_key='Elvaan characters'
                WHERE id='race:elvaan';

                DELETE FROM logical_location_path_membership
                WHERE node_id IN('race:elvaan:base','race:elvaan:body');
                DELETE FROM logical_nodes WHERE id IN('race:elvaan:base','race:elvaan:body');

                INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key)
                VALUES('identity:animation','family:other','identity','Animations','Animations');
                INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key)
                VALUES('identity:character-model','family:playable-characters','identity',
                       'All character models','All character models');
                INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key)
                VALUES('equipment:body','family:equipment','equipment-slot',
                       'Body equipment appearances','Body equipment appearances');

                DELETE FROM logical_location_path_membership
                WHERE node_id='identity:effect' AND relative_path='ROM/1/2.DAT';
                INSERT INTO logical_location_path_membership(node_id,location_id,relative_path,policy_mode)
                SELECT 'identity:animation',id,'ROM/1/2.DAT',$other FROM locations;
                INSERT INTO logical_location_path_membership(node_id,location_id,relative_path,policy_mode)
                SELECT 'identity:character-model',id,'ROM/1/3.DAT',$default FROM locations
                UNION ALL
                SELECT 'identity:character-model',id,'ROM/1/4.DAT',$default FROM locations;
                INSERT INTO logical_location_path_membership(node_id,location_id,relative_path,policy_mode)
                SELECT 'equipment:body',id,'ROM/1/4.DAT',$default FROM locations;
                INSERT INTO logical_location_path_membership(node_id,location_id,relative_path,policy_mode)
                SELECT 'race:elvaan',id,'ROM/1/3.DAT',$default FROM locations
                UNION ALL
                SELECT 'race:elvaan',id,'ROM/1/4.DAT',$default FROM locations;
                """;
            legacy.Parameters.AddWithValue("$default", EnhancementPolicies.Default);
            legacy.Parameters.AddWithValue("$other", EnhancementPolicies.Other);
            legacy.ExecuteNonQuery();
        }
        library.SetLogicalSelection("identity:effect", true);
        library.SetLogicalSelection("race:elvaan", true);
        var secondCatalog = library.PreviousCatalogImportPath(second.LocationId);

        File.AppendAllText(Path.Combine(firstGame, "ROM", "1", "1.DAT"), "changed");
        await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(first.LocationId, "First", firstGame), provider);

        Assert.Equal("family:effects", Scalar(library.DatabasePath,
            "SELECT parent_id FROM logical_nodes WHERE id='identity:effect';"));
        Assert.Equal("Elvaan", Scalar(library.DatabasePath,
            "SELECT label FROM logical_nodes WHERE id='race:elvaan';"));
        Assert.Equal(1, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='identity:animation';", null));
        Assert.Equal(1, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='identity:character-model';", null));
        Assert.Equal(1, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='equipment:body';", null));
        Assert.Equal(1, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='race:elvaan';", null));
        Assert.Equal(1, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='race:elvaan:base';", null));
        Assert.Equal(1, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='race:elvaan:body';", null));
        Assert.True(Assert.Single(library.LogicalNodes("race:elvaan"),
            node => node.Id == "race:elvaan:base").Selected);
        Assert.True(Assert.Single(library.LogicalNodes("race:elvaan"),
            node => node.Id == "race:elvaan:body").Selected);
        Assert.Equal(secondCatalog, library.PreviousCatalogImportPath(second.LocationId));

        File.AppendAllText(Path.Combine(secondGame, "ROM", "1", "1.DAT"), "changed");
        await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(second.LocationId, "Second", secondGame), provider);

        Assert.Equal(0, Count(library.DatabasePath,
            "SELECT COUNT(*) FROM logical_nodes WHERE id IN('identity:animation','identity:character-model','equipment:body');", null));
        Assert.Equal(0, Count(library.DatabasePath,
            "SELECT COUNT(*) FROM logical_location_path_membership WHERE node_id='race:elvaan';", null));
        Assert.Equal(2, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='identity:effect';", null));
        Assert.Equal(2, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='race:elvaan:base';", null));
        Assert.Equal(2, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='race:elvaan:body';", null));
        Assert.NotEqual(secondCatalog, library.PreviousCatalogImportPath(second.LocationId));
    }

    [Fact]
    public async Task LocationScopedCatalogSelectionFeedsAvailabilitySummaryAndReopen()
    {
        var game = CreateGame("scoped-selection", 1);
        var libraryRoot = Path.Combine(_root, "scoped-selection-library");
        using (var library = new FederatedLibrary(libraryRoot))
        {
            var provider = new FixtureCatalogProvider(_root);
            _ = await library.ReconcileInstallationAsync(
                new InstallationReconciliationTarget(null, "Scoped", game), provider);

            Assert.Equal(0, Count(library.DatabasePath,
                "SELECT COUNT(*) FROM logical_path_membership;", null));
            var family = Assert.Single(library.LogicalNodes(), node => node.Id == "family:environment");
            var zone = Assert.Single(library.LogicalNodes(family.Id), node => node.Id == "zone:test");
            Assert.Equal(1, zone.MemberPathCount);
            Assert.Equal(1, library.LogicalPathCountForNodes([family.Id]));

            // An individual row, the World areas parent, and the all-supported family set all
            // resolve through the same location-scoped schema-7 membership.
            library.SetLogicalSelection(zone.Id, true);
            Assert.Equal(1, library.SelectionSummary().SelectedPathCount);
            library.SetLogicalSelection(zone.Id, false);
            Assert.Equal(0, library.SelectionSummary().SelectedPathCount);
            library.SetLogicalSelection(family.Id, true);
            Assert.True(Assert.Single(library.LogicalNodes(family.Id), node => node.Id == zone.Id).Selected);
            Assert.Equal(1, library.SelectionSummary().SelectedPathCount);
            library.SetLogicalSelection(family.Id, false);
            Assert.Equal(0, library.SelectionSummary().SelectedPathCount);
            library.SetLogicalSelections(
                library.LogicalNodes().Where(node => node.Id != "family:other").Select(node => node.Id).ToArray(),
                true);
            Assert.Equal(1, library.SelectionSummary().SelectedPathCount);
            library.ActiveRecipe = BuildVariants.Standard3X;
            Assert.Equal(1, library.SelectionSummary().SelectedPathCount);
        }

        using (var reopened = new FederatedLibrary(libraryRoot))
        {
            Assert.True(Assert.Single(reopened.LogicalNodes("family:environment"),
                node => node.Id == "zone:test").Selected);
            Assert.Equal(1, reopened.SelectionSummary().SelectedPathCount);
            reopened.SetLogicalSelection("zone:test", false);
            Assert.Equal(0, reopened.SelectionSummary().SelectedPathCount);
        }
    }

    [Fact]
    public async Task LocationScopedSelectionsRemainNodeSpecificAcrossInstallations()
    {
        var firstGame = CreateGame("selection-first", 1);
        var secondGame = CreateGame("selection-second", 2);
        using var library = new FederatedLibrary(Path.Combine(_root, "selection-isolation-library"));
        var provider = new FixtureCatalogProvider(_root)
        {
            CollectionId = "zone:first",
            CollectionLabel = "First zone",
        };
        _ = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "First", firstGame), provider);
        provider.CollectionId = "zone:second";
        provider.CollectionLabel = "Second zone";
        _ = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Second", secondGame), provider);

        library.SetLogicalSelection("zone:first", true);

        var choices = library.LogicalNodes("family:environment").ToDictionary(node => node.Id);
        Assert.True(choices["zone:first"].Selected);
        Assert.False(choices["zone:second"].Selected);
        Assert.Equal(1, library.SelectionSummary().SelectedPathCount);
        Assert.Equal(0, Count(library.DatabasePath,
            "SELECT COUNT(*) FROM selections WHERE node_id='zone:second' AND selected=1;", null));
    }

    [Fact]
    public async Task EffectiveSelectionTracksEnabledInventoryWithoutErasingIntent()
    {
        using var library = new FederatedLibrary(Path.Combine(_root, "effective-selection"));
        var provider = new FixtureCatalogProvider(_root) { CollectionId = "zone:first", CollectionLabel = "First" };
        var first = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "First", CreateGame("effective-first", 1)), provider);
        provider.CollectionId = "zone:second";
        provider.CollectionLabel = "Second";
        var second = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Second", CreateGame("effective-second", 2)), provider);
        // Deliberately database-only availability: selection must not inspect filesystem or outputs.
        using var connection = Open(library.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE installation_inventory SET relative_path='ROM/1/2.DAT' WHERE location_id=$second;
            UPDATE logical_location_path_membership SET relative_path='ROM/1/2.DAT' WHERE location_id=$second;
            """;
        command.Parameters.AddWithValue("$second", second.LocationId);
        command.ExecuteNonQuery();
        library.SetLocationEnabled(second.LocationId, false);
        library.SetLogicalSelection("zone:first", true);
        Assert.True(Assert.Single(library.LogicalNodes()).Selected);
        Assert.Equal(1, library.LogicalPathCountForNodes(["family:environment"]));
        Assert.Equal(1, library.SelectionSummary().SelectedPathCount);
        Assert.Equal(0, library.LogicalDescendants("family:environment").Single(n => n.Id == "zone:second").MemberPathCount);
        library.SetLocationEnabled(second.LocationId, true);
        Assert.Null(Assert.Single(library.LogicalNodes()).Selected);
        Assert.Equal(2, library.LogicalPathCountForNodes(["family:environment"]));
        Assert.Equal(1, library.SelectionSummary().SelectedPathCount);
        library.SetLocationEnabled(second.LocationId, false);
        library.SetLogicalSelection("family:environment", true);
        string Intent()
        {
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT node_id || ':' || selected || ':' || updated_at_utc FROM selections ORDER BY node_id";
            using var rows = read.ExecuteReader();
            var values = new List<string>();
            while (rows.Read()) values.Add(rows.GetString(0));
            return string.Join("|", values);
        }
        var intent = Intent();
        library.SetLocationEnabled(second.LocationId, true);
        Assert.Equal(2, library.SelectionSummary().SelectedPathCount);
        Assert.True(Assert.Single(library.LogicalNodes()).Selected);
        Assert.Equal(2, library.EnhancementQueuePreview().SelectedSourceCount);
        library.SetLocationEnabled(first.LocationId, false);
        Assert.Equal(1, library.SelectionSummary().SelectedPathCount);
        library.SetLocationEnabled(second.LocationId, false);
        Assert.Equal(0, library.SelectionSummary().SelectedPathCount);
        Assert.False(Assert.Single(library.LogicalNodes()).Selected);
        Assert.Equal(intent, Intent());
        library.SetLocationEnabled(first.LocationId, true);
        library.SetLocationEnabled(second.LocationId, true);
        Assert.Equal(2, library.SelectionSummary().SelectedPathCount);
        command.CommandText = "UPDATE installation_inventory SET exists_on_disk=0 WHERE location_id=$second";
        command.ExecuteNonQuery();
        Assert.Equal(1, library.LogicalPathCountForNodes(["family:environment"]));
        Assert.Equal(1, library.SelectionSummary().SelectedPathCount);
        Assert.Equal(intent, Intent());
    }

    [Fact]
    public async Task ConflictingSharedLogicalDefinitionIsRejectedWithoutPublication()
    {
        var firstGame = CreateGame("conflict-first", 1);
        var secondGame = CreateGame("conflict-second", 1);
        using var library = new FederatedLibrary(Path.Combine(_root, "library"));
        var provider = new FixtureCatalogProvider(_root);
        var first = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "First", firstGame), provider);
        _ = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Second", secondGame), provider);
        var oldFingerprint = library.Locations().Single(item => item.Id == first.LocationId).SourceFingerprint;
        provider.CollectionLabel = "Conflicting zone";
        File.AppendAllText(Path.Combine(firstGame, "ROM", "1", "1.DAT"), "changed");

        await Assert.ThrowsAsync<InvalidDataException>(() => library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(first.LocationId, "First", firstGame), provider));

        Assert.Equal(oldFingerprint, library.Locations().Single(item => item.Id == first.LocationId).SourceFingerprint);
        Assert.Equal(2, Count(library.DatabasePath,
            "SELECT COUNT(*) FROM logical_location_path_membership WHERE node_id='zone:test';", null));
    }

    [Fact]
    public async Task LegacyEffectsTransitionDoesNotPermitAnyOtherSharedDefinitionChange()
    {
        var firstGame = CreateGame("effects-conflict-first", 1);
        var secondGame = CreateGame("effects-conflict-second", 2);
        using var library = new FederatedLibrary(Path.Combine(_root, "effects-conflict-library"));
        var provider = new FixtureCatalogProvider(_root)
        {
            IncludeCollection = false,
            EntryCategory = "effect",
            EntryCategoryDisplay = "Effects",
        };
        var first = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "First", firstGame), provider);
        _ = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(null, "Second", secondGame), provider);
        using (var connection = Open(library.DatabasePath))
        using (var legacy = connection.CreateCommand())
        {
            legacy.CommandText = """
                INSERT OR IGNORE INTO logical_nodes(id,parent_id,kind,label,sort_key)
                VALUES('family:other',NULL,'family','Other','Other');
                UPDATE logical_nodes
                SET parent_id='family:other',label='Legacy effects',sort_key='Legacy effects'
                WHERE id='identity:effect';
                """;
            legacy.ExecuteNonQuery();
        }
        var oldFingerprint = library.Locations().Single(item => item.Id == first.LocationId).SourceFingerprint;
        File.AppendAllText(Path.Combine(firstGame, "ROM", "1", "1.DAT"), "changed");

        await Assert.ThrowsAsync<InvalidDataException>(() => library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(first.LocationId, "First", firstGame), provider));

        Assert.Equal("family:other", Scalar(library.DatabasePath,
            "SELECT parent_id FROM logical_nodes WHERE id='identity:effect';"));
        Assert.Equal("Legacy effects", Scalar(library.DatabasePath,
            "SELECT label FROM logical_nodes WHERE id='identity:effect';"));
        Assert.Equal(oldFingerprint, library.Locations().Single(item => item.Id == first.LocationId).SourceFingerprint);
        Assert.Equal(2, Count(library.DatabasePath,
            "SELECT COUNT(DISTINCT location_id) FROM logical_location_path_membership WHERE node_id='identity:effect';", null));
    }

    private string CreateGame(string name, int fileValue)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(root, "ROM", "1"));
        var ftable = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(ftable, (ushort)((1 << 7) | 1));
        File.WriteAllBytes(Path.Combine(root, "FTABLE.DAT"), ftable);
        File.WriteAllBytes(Path.Combine(root, "VTABLE.DAT"), [1]);
        File.WriteAllBytes(Path.Combine(root, "ROM", "1", "1.DAT"), [(byte)fileValue]);
        return root;
    }

    private string CreateGameWithFiles(string name, params int[] fileValues)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(root, "ROM", "1"));
        var ftable = new byte[fileValues.Length * 2];
        var vtable = new byte[fileValues.Length];
        for (var index = 0; index < fileValues.Length; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(
                ftable.AsSpan(index * 2, 2),
                (ushort)((1 << 7) | (index + 1)));
            vtable[index] = 1;
            File.WriteAllBytes(Path.Combine(root, "ROM", "1", $"{index + 1}.DAT"),
                [(byte)fileValues[index]]);
        }
        File.WriteAllBytes(Path.Combine(root, "FTABLE.DAT"), ftable);
        File.WriteAllBytes(Path.Combine(root, "VTABLE.DAT"), vtable);
        return root;
    }

    private static SqliteConnection Open(string databasePath)
    {
        var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        connection.Open();
        return connection;
    }

    private static int Count(string databasePath, string sql, string? locationId)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (locationId is not null) command.Parameters.AddWithValue("$id", locationId);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static string Scalar(string databasePath, string sql)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar())!;
    }

    private static int CountOccurrences(string value, string search)
    {
        var count = 0;
        for (var offset = 0; (offset = value.IndexOf(search, offset, StringComparison.Ordinal)) >= 0; offset += search.Length)
            count++;
        return count;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    private sealed class FixtureCatalogProvider(string root) : IInstallationCatalogProvider
    {
        public int BuildCount { get; private set; }
        public bool FailBuild { get; set; }
        public bool IncludeCollection { get; set; } = true;
        public string CollectionId { get; set; } = "zone:test";
        public string CollectionLabel { get; set; } = "Test zone";
        public string EntryCategory { get; set; } = "zone-scenery";
        public string EntryCategoryDisplay { get; set; } = "Zone scenery";
        public bool IsCurrent(string catalogPath, string tableFingerprint) => File.Exists(catalogPath);
        public string CreateCandidatePath(string gameRoot) => Path.Combine(root, $"catalog-{Guid.NewGuid():N}.json");
        public Task<DatCatalog> BuildAsync(DiscoveryInventorySnapshot inventory, string outputPath,
            string? previousCatalogPath, IProgress<string>? progress, CancellationToken cancellationToken)
        {
            BuildCount++;
            if (FailBuild) throw new InvalidDataException("fixture catalog failure");
            var entries = inventory.Files.Keys.Select(path => new
            {
                relative_path = path, workflow_status = "analyzable", category = EntryCategory,
                identity_status = "known", category_display = EntryCategoryDisplay, eligible_texture_count = 1,
            }).ToArray();
            var collections = IncludeCollection
                ? new object[] { new { id = CollectionId, family = "world", kind = "world-area", label = CollectionLabel,
                    diagnostic = false, dat_count = entries.Length, dat_paths = inventory.Files.Keys.ToArray() } }
                : [];
            File.WriteAllText(outputPath, JsonSerializer.Serialize(new
            {
                schema_version = 1, generated_at_utc = DateTimeOffset.UtcNow, game_root = inventory.GameRoot,
                summary = new { texture_bearing_dat_files = entries.Length }, entries,
                collections_schema_version = 1, collections,
            }));
            return Task.FromResult(DatCatalog.Load(outputPath, inventory.GameRoot));
        }
    }

    private sealed class CompositionV3CatalogProvider(string root) : IInstallationCatalogProvider
    {
        public bool IsCurrent(string catalogPath, string tableFingerprint) => File.Exists(catalogPath);
        public string CreateCandidatePath(string gameRoot) => Path.Combine(root, $"composition-{Guid.NewGuid():N}.json");
        public Task<DatCatalog> BuildAsync(
            DiscoveryInventorySnapshot inventory,
            string outputPath,
            string? previousCatalogPath,
            IProgress<string>? progress,
            CancellationToken cancellationToken)
        {
            var paths = inventory.Files.Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
            Assert.Equal(4, paths.Length);
            var entries = paths.Select((path, index) => new
            {
                relative_path = path,
                workflow_status = "analyzable",
                category = index < 2 ? "effect" : "character-model",
                identity_status = "known",
                category_display = index < 2 ? "Effects" : "Character models",
                eligible_texture_count = 1,
            }).ToArray();
            var collections = new object[]
            {
                new { id = "identity:effect", family = "effects", kind = "identity", label = "Effects",
                    diagnostic = false, dat_count = 2, dat_paths = paths[..2] },
                new { id = "identity:character-model", family = "playable-characters", kind = "identity",
                    label = "All character models", diagnostic = false, dat_count = 2, dat_paths = paths[2..] },
                new { id = "race:elvaan", family = "playable-characters", kind = "playable-race",
                    label = "Elvaan characters", diagnostic = false, dat_count = 2, dat_paths = paths[2..] },
                new { id = "equipment:body", family = "equipment", kind = "equipment-slot",
                    label = "Body equipment appearances", diagnostic = false, dat_count = 1, dat_paths = paths[3..] },
            };
            File.WriteAllText(outputPath, JsonSerializer.Serialize(new
            {
                schema_version = 1,
                generated_at_utc = DateTimeOffset.UtcNow,
                game_root = inventory.GameRoot,
                summary = new { texture_bearing_dat_files = entries.Length },
                entries,
                collections_schema_version = 1,
                collections,
            }));
            return Task.FromResult(DatCatalog.Load(outputPath, inventory.GameRoot));
        }
    }
}
