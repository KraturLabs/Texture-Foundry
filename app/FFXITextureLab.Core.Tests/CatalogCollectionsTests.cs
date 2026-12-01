using System.Text.Json;
using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

/// <summary>
/// Contracts for catalog-first collection selection: normalization, deterministic union and
/// deduplication, removal semantics, project migration, batch atomicity, and client-matched
/// catalog lookup. Selecting a collection must never widen enhancement eligibility.
/// </summary>
public sealed class CatalogCollectionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-collections-{Guid.NewGuid():N}");
    private readonly string _gameRoot;

    public CatalogCollectionsTests()
    {
        _gameRoot = Path.Combine(_root, "game");
        Directory.CreateDirectory(Path.Combine(_gameRoot, "ROM", "1"));
        Directory.CreateDirectory(Path.Combine(_gameRoot, "ROM", "28"));
        Directory.CreateDirectory(Path.Combine(_root, "work", "dat-catalog"));
        foreach (var (path, length) in SourceFiles)
        {
            var full = Path.Combine(_gameRoot, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, Enumerable.Range(0, length).Select(value => (byte)(value % 251)).ToArray());
        }
    }

    private static readonly (string Path, int Length)[] SourceFiles =
    [
        ("ROM/1/34.DAT", 512),
        ("ROM/1/35.DAT", 640),
        ("ROM/1/36.DAT", 768),
        ("ROM/1/37.DAT", 896),
        ("ROM/1/38.DAT", 960),
        ("ROM/1/75.DAT", 128),
        ("ROM/28/8.DAT", 256),
        ("ROM/28/9.DAT", 320),
        ("ROM/28/10.DAT", 384),
        ("ROM/1/99.DAT", 64),
    ];

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private object CatalogEntry(
        string relativePath,
        string category,
        string[] collections,
        string workflowStatus = "analyzable",
        int textures = 10,
        int eligible = 4,
        int protectedCount = 5,
        int unsupported = 1,
        string clientUsageStatus = "unknown") => new
        {
            relative_path = relativePath,
            identity_status = "known",
            display_name = $"{relativePath} asset",
            category,
            confidence = "metadata-exact",
            identity_evidence = Array.Empty<object>(),
            byte_count = new FileInfo(Path.Combine(
                _gameRoot,
                relativePath.Replace('/', Path.DirectorySeparatorChar))).Length,
            layout = "block-container",
            workflow_status = workflowStatus,
            client_usage_status = clientUsageStatus,
            active_file_ids = Array.Empty<int>(),
            texture_count = textures,
            eligible_texture_count = eligible,
            protected_texture_count = protectedCount,
            unsupported_processing_texture_count = unsupported,
            format_counts = new Dictionary<string, int> { ["DXT3"] = textures },
            dimensions = new[] { "256x256" },
            texture_names = new[] { "surface" },
            collections = collections.Select(id => new { id, kind = "test", sources = new[] { "test" } }).ToArray(),
        };

    private object Collection(string id, string family, string kind, string label, string[] paths, int blocked = 0) => new
    {
        id,
        family,
        kind,
        label,
        description = $"{label} description.",
        diagnostic = family == "diagnostic",
        dat_count = paths.Length,
        blocked_dat_count = blocked,
        texture_count = paths.Length * 10,
        eligible_texture_count = paths.Length * 4,
        protected_texture_count = paths.Length * 5,
        unsupported_processing_texture_count = paths.Length,
        evidence_sources = new[] { "test evidence" },
        dat_paths = paths,
    };

    private string WriteCatalog(string fileName, string gameRoot, bool withCollections = true)
    {
        var bastok = new[] { "ROM/1/34.DAT", "ROM/1/35.DAT", "ROM/1/36.DAT", "ROM/1/37.DAT" };
        var hume = new[] { "ROM/28/8.DAT", "ROM/28/10.DAT" };
        var elvaan = new[] { "ROM/28/9.DAT" };
        var entries = new List<object>
        {
            CatalogEntry("ROM/1/34.DAT", "zone-scenery", ["region:bastok-city", "zone:bastok-mines"]),
            CatalogEntry("ROM/1/35.DAT", "zone-scenery", ["region:bastok-city", "zone:bastok-markets"]),
            CatalogEntry("ROM/1/36.DAT", "zone-scenery", ["region:bastok-city", "zone:port-bastok"]),
            CatalogEntry("ROM/1/37.DAT", "zone-scenery", ["region:bastok-city", "zone:metalworks"]),
            CatalogEntry("ROM/1/75.DAT", "zone-scenery", ["zone-interior:metalworks"]),
            CatalogEntry("ROM/28/8.DAT", "character-model", ["race:hume"], eligible: 0, protectedCount: 10, unsupported: 0),
            CatalogEntry("ROM/28/9.DAT", "character-model", ["race:elvaan"], eligible: 0, protectedCount: 10, unsupported: 0),
            CatalogEntry("ROM/28/10.DAT", "character-model", ["race:hume"], eligible: 0, protectedCount: 10, unsupported: 0),
            CatalogEntry("ROM/1/99.DAT", "unknown", ["identity:unknown"], workflowStatus: "needs-format-support", textures: 0, eligible: 0, protectedCount: 0, unsupported: 0),
        };

        object document = withCollections
            ? new
            {
                schema_version = 1,
                generated_at_utc = DateTimeOffset.UtcNow,
                game_root = gameRoot,
                collections_schema_version = 1,
                summary = new
                {
                    dat_files_scanned = entries.Count,
                    texture_bearing_dat_files = entries.Count,
                    known_dat_files = entries.Count - 1,
                    unknown_dat_files = 1,
                },
                collection_families = new[] { new { id = "environment", label = "Zones and regions" } },
                collections = new[]
                {
                    Collection("region:bastok-city", "environment", "region", "Bastok city scenery", bastok),
                    Collection("zone:metalworks", "environment", "zone-scenery", "Metalworks scenery", ["ROM/1/37.DAT"]),
                    Collection("zone-interior:metalworks", "environment", "zone-interior", "Metalworks interiors", ["ROM/1/75.DAT"]),
                    Collection("race:hume", "playable-characters", "playable-race", "Hume characters", hume),
                    Collection("race:elvaan", "playable-characters", "playable-race", "Elvaan characters", elvaan),
                    Collection("identity:unknown", "diagnostic", "identity", "Unknown DATs", ["ROM/1/99.DAT"], blocked: 1),
                },
                entries,
            }
            : new
            {
                schema_version = 1,
                generated_at_utc = DateTimeOffset.UtcNow,
                game_root = gameRoot,
                summary = new
                {
                    dat_files_scanned = entries.Count,
                    texture_bearing_dat_files = entries.Count,
                    known_dat_files = entries.Count - 1,
                    unknown_dat_files = 1,
                },
                entries,
            };

        var path = Path.Combine(_root, "work", "dat-catalog", fileName);
        File.WriteAllText(path, JsonSerializer.Serialize(document));
        return path;
    }

    private (PackProjectStore Store, PackProject Project, DatCatalog Catalog) Fixture()
    {
        var catalogPath = WriteCatalog("catalog.json", _gameRoot);
        var store = new PackProjectStore(_root);
        var project = store.Create("Collections test", _gameRoot);
        return (store, project, DatCatalog.Load(catalogPath, _gameRoot));
    }

    [Fact]
    public void BastokCitySceneryResolvesExactlyItsFourZoneDats()
    {
        var (store, project, catalog) = Fixture();

        var result = store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]);

        Assert.Equal(4, result.Added);
        Assert.Equal(
            new[] { "ROM/1/34.DAT", "ROM/1/35.DAT", "ROM/1/36.DAT", "ROM/1/37.DAT" },
            project.Entries.Select(entry => entry.SourceRelativePath).OrderBy(path => path, StringComparer.Ordinal));
        Assert.DoesNotContain(project.Entries, entry => entry.SourceRelativePath == "ROM/1/75.DAT");
        Assert.DoesNotContain(project.Entries, entry => entry.SourceRelativePath.StartsWith("ROM/28/"));
        Assert.All(project.Entries, entry => Assert.False(entry.AddedManually));
    }

    [Fact]
    public void CollectionCountsDescribeOnlyTexturesThatCanEnterEnhancement()
    {
        var (_, _, catalog) = Fixture();
        var collection = Assert.Single(catalog.Collections, item => item.Id == "region:bastok-city");

        Assert.Equal(40, collection.TextureCount);
        Assert.Equal(16, collection.EffectiveSelectableTextureCount);
        Assert.Contains("16 textures to enhance", collection.CountsSummary);
        Assert.DoesNotContain("40 texture blocks", collection.CountsSummary);
    }

    [Fact]
    public void HumeCollectionCoversItsOwnModelsAndNoOtherRace()
    {
        var (store, project, catalog) = Fixture();

        store.ApplyCollectionSelection(project, catalog, ["race:hume"]);

        Assert.Equal(
            new[] { "ROM/28/10.DAT", "ROM/28/8.DAT" },
            project.Entries.Select(entry => entry.SourceRelativePath).OrderBy(path => path, StringComparer.Ordinal));
        Assert.DoesNotContain(project.Entries, entry => entry.SourceRelativePath == "ROM/28/9.DAT");
    }

    [Fact]
    public void UnionIsDeterministicDeduplicatedAndMatchesThePreviewedCounts()
    {
        var (store, project, catalog) = Fixture();

        var plan = store.PlanCollectionSelection(project, catalog, ["race:hume", "region:bastok-city", "race:hume"]);
        var result = store.ApplyCollectionSelection(project, catalog, ["region:bastok-city", "race:hume"]);

        Assert.Equal(["race:hume", "region:bastok-city"], plan.CollectionIds);
        Assert.Equal(6, plan.EffectivePaths.Count);
        Assert.Equal(plan.EffectivePaths.Count, project.Entries.Count);
        Assert.Equal(plan.EffectivePaths.Count, result.EffectiveDatCount);
        Assert.Equal(
            project.Entries.Select(entry => entry.SourceRelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            project.Entries.Count);
        Assert.Equal(
            plan.EffectivePaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase),
            project.Entries.Select(entry => entry.SourceRelativePath).OrderBy(path => path, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void EverythingRestorableUsesCompactRollupsAndCoversEveryReadyDat()
    {
        var (store, project, catalog) = Fixture();

        var ids = DatCollectionResolver.RestorableRollupIds(catalog);
        var plan = store.PlanCollectionSelection(project, catalog, ids);
        var readyPaths = catalog.Entries
            .Where(entry => entry.CanAnalyze && entry.EligibleTextureCount > 0)
            .Select(entry => DatCatalog.NormalizeRelativePath(entry.RelativePath))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(["region:bastok-city", "zone-interior:metalworks"], ids);
        Assert.Equal(readyPaths, plan.EffectivePaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase));
        Assert.DoesNotContain("race:hume", ids);
        Assert.DoesNotContain("identity:unknown", ids);
    }

    [Fact]
    public void TableUnreferencedDatsStayBrowsableButNeverEnterProjectsOrEverything()
    {
        var path = Path.Combine(_root, "work", "dat-catalog", "reachability.json");
        var active = "ROM/1/34.DAT";
        var legacy = "ROM/1/75.DAT";
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = _gameRoot,
            collections_schema_version = 1,
            summary = new
            {
                dat_files_scanned = 2,
                texture_bearing_dat_files = 2,
                known_dat_files = 2,
                unknown_dat_files = 0,
                file_table_status = "available",
                table_referenced_texture_bearing_dat_files = 1,
                not_table_referenced_texture_bearing_dat_files = 1,
                table_referenced_texture_resources = 10,
                not_table_referenced_texture_resources = 10,
            },
            collection_families = new[] { new { id = "environment", label = "Zones" } },
            collections = new[]
            {
                Collection("identity:zone-scenery", "environment", "identity", "Scenery", [active, legacy], blocked: 1),
                Collection("preset:everything-restorable", "diagnostic", "preset", "Everything currently restorable", [active]),
            },
            entries = new[]
            {
                CatalogEntry(active, "zone-scenery", ["identity:zone-scenery"]),
                CatalogEntry(legacy, "zone-scenery", ["identity:zone-scenery"], clientUsageStatus: "not-table-referenced"),
            },
        }));
        var catalog = DatCatalog.Load(path, _gameRoot);
        var project = new PackProjectStore(_root).Create("Reachability", _gameRoot);

        Assert.True(catalog.TryGetEntry(legacy, out var legacyEntry));
        Assert.True(legacyEntry.CanAnalyze);
        Assert.False(legacyEntry.CanUseInProject);
        Assert.Equal(["preset:everything-restorable"], DatCollectionResolver.RestorableRollupIds(catalog));

        var plan = new PackProjectStore(_root).PlanCollectionSelection(
            project,
            catalog,
            ["identity:zone-scenery"]);

        Assert.Equal([active], plan.EffectivePaths);
        Assert.Equal(1, plan.BlockedDatCount);
        Assert.DoesNotContain(legacy, plan.EffectivePaths);
    }

    [Fact]
    public void UiAndMapsStayDeferredWhileUnifiedEffectsUseNormalProjectSelection()
    {
        var scenery = "ROM/1/34.DAT";
        var map = "ROM/1/35.DAT";
        var mixedUi = "ROM/1/36.DAT";
        var effect = "ROM/1/37.DAT";
        var animation = "ROM/1/38.DAT";
        var path = Path.Combine(_root, "work", "dat-catalog", "deferred-content.json");
        var entries = new[]
        {
            CatalogEntry(scenery, "zone-scenery", ["identity:zone-scenery"]),
            CatalogEntry(map, "map", ["identity:map"]),
            CatalogEntry(mixedUi, "effect", ["identity:effect", "identity:ui"]),
            CatalogEntry(effect, "effect", ["identity:effect"]),
            CatalogEntry(animation, "animation", ["identity:animation"]),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = _gameRoot,
            collections_schema_version = 1,
            summary = new
            {
                dat_files_scanned = entries.Length,
                texture_bearing_dat_files = entries.Length,
                known_dat_files = entries.Length,
                unknown_dat_files = 0,
            },
            collection_families = new[] { new { id = "identity", label = "Identity" } },
            collections = new[]
            {
                Collection("identity:zone-scenery", "identity", "identity", "Scenery", [scenery]),
                Collection("identity:map", "identity", "identity", "Maps", [map]),
                Collection("identity:ui", "identity", "identity", "Interface", [mixedUi]),
                Collection("identity:effect", "effects", "identity", "Effects", [mixedUi, effect, animation]),
                Collection("preset:everything-restorable", "identity", "preset", "Everything",
                    [scenery, map, mixedUi, effect, animation]),
            },
            entries,
        }));
        var catalog = DatCatalog.Load(path, _gameRoot);
        var store = new PackProjectStore(_root);
        var project = store.Create("Deferred UI and maps", _gameRoot);

        Assert.True(catalog.TryGetEntry(map, out var mapEntry));
        Assert.True(catalog.TryGetEntry(mixedUi, out var mixedUiEntry));
        Assert.True(catalog.TryGetEntry(effect, out var effectEntry));
        Assert.True(catalog.TryGetEntry(animation, out var animationEntry));
        Assert.True(mapEntry.CanAnalyze);
        Assert.True(mixedUiEntry.CanAnalyze);
        Assert.True(mapEntry.IsDeferredFromPack);
        Assert.True(mixedUiEntry.IsDeferredFromPack);
        Assert.False(effectEntry.IsDeferredFromPack);
        Assert.False(animationEntry.IsDeferredFromPack);
        Assert.False(mapEntry.CanUseInProject);
        Assert.False(mixedUiEntry.CanUseInProject);
        Assert.True(effectEntry.CanUseInProject);
        Assert.True(animationEntry.CanUseInProject);
        Assert.StartsWith("Ready to analyze", effectEntry.StatusDisplay);
        Assert.StartsWith("Ready to analyze", animationEntry.StatusDisplay);
        Assert.DoesNotContain("kept original", effectEntry.StatusExplanation);
        Assert.DoesNotContain("kept original", animationEntry.StatusExplanation);

        var everything = DatCollectionResolver.RestorableRollupIds(catalog);
        var plan = store.PlanCollectionSelection(project, catalog, everything);
        Assert.Equal(["preset:everything-restorable"], everything);
        Assert.Equal([scenery, effect, animation], plan.EffectivePaths);

        var uiPlan = store.PlanCollectionSelection(project, catalog, ["identity:ui"]);
        Assert.Empty(uiPlan.EffectivePaths);
        Assert.Equal(1, uiPlan.BlockedDatCount);
        Assert.False(DatCollectionResolver.CanChoose(
            catalog,
            catalog.Collections.Single(collection => collection.Id == "identity:ui")));
        var effectsPlan = store.PlanCollectionSelection(project, catalog, ["identity:effect"]);
        Assert.Equal([effect, animation], effectsPlan.EffectivePaths);
        Assert.Equal(1, effectsPlan.BlockedDatCount);
        Assert.DoesNotContain(catalog.Collections, collection => collection.Id == "identity:animation");
    }

    [Fact]
    public void EverythingPresetExcludesDatsWithNoEnhanceableBlocks()
    {
        var ready = "ROM/1/34.DAT";
        var protectedOnly = "ROM/28/8.DAT";
        var path = Path.Combine(_root, "work", "dat-catalog", "everything-filter.json");
        var entries = new[]
        {
            CatalogEntry(ready, "zone-scenery", ["preset:everything-restorable"]),
            CatalogEntry(protectedOnly, "character-model", ["preset:everything-restorable"],
                eligible: 0, protectedCount: 10, unsupported: 0),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = _gameRoot,
            collections_schema_version = 1,
            summary = new
            {
                dat_files_scanned = entries.Length,
                texture_bearing_dat_files = entries.Length,
                known_dat_files = entries.Length,
                unknown_dat_files = 0,
            },
            collections = new[]
            {
                Collection("preset:everything-restorable", "identity", "preset", "Everything",
                    [ready, protectedOnly]),
            },
            entries,
        }));
        var catalog = DatCatalog.Load(path, _gameRoot);

        var paths = DatCollectionResolver.ResolveUnion(
            catalog,
            ["preset:everything-restorable"],
            out var unknown,
            out var blocked);

        Assert.Equal([ready], paths);
        Assert.Empty(unknown);
        Assert.Equal(1, blocked);
    }

    [Fact]
    public void ImpactSummaryExplainsManualAndCollectionOverlap()
    {
        var (store, project, catalog) = Fixture();
        store.AddEntry(project, Path.Combine(_gameRoot, "ROM", "1", "35.DAT"));

        var plan = store.PlanCollectionSelection(project, catalog, ["region:bastok-city"]);

        Assert.Equal(4, plan.SelectedDatCount);
        Assert.Equal(1, plan.ManualDatCount);
        Assert.Equal(4, plan.EffectivePaths.Count);
        Assert.Contains("1 belongs to both", plan.Summary());
    }

    [Fact]
    public void DeselectingOneCollectionKeepsPathsStillSuppliedElsewhere()
    {
        var (store, project, catalog) = Fixture();
        store.ApplyCollectionSelection(project, catalog, ["region:bastok-city", "zone:metalworks"]);
        var manual = store.AddEntry(project, Path.Combine(_gameRoot, "ROM", "1", "75.DAT"));

        store.ApplyCollectionSelection(project, catalog, ["zone:metalworks"]);

        var paths = project.Entries.Select(entry => entry.SourceRelativePath).OrderBy(path => path, StringComparer.Ordinal);
        Assert.Equal(new[] { "ROM/1/37.DAT", "ROM/1/75.DAT" }, paths);
        Assert.True(project.Entries.Single(entry => entry.EntryId == manual.EntryId).AddedManually);
        Assert.Equal(["zone:metalworks"], project.Collections.Select(selection => selection.CollectionId));
    }

    [Fact]
    public void RepeatedApplicationsKeepEveryEntryIdUnique()
    {
        var (store, project, catalog) = Fixture();

        store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]);
        store.ApplyCollectionSelection(project, catalog, ["region:bastok-city", "race:hume"]);
        store.ApplyCollectionSelection(project, catalog, ["region:bastok-city", "race:hume", "race:elvaan"]);

        Assert.Equal(7, project.Entries.Count);
        Assert.Equal(
            project.Entries.Count,
            project.Entries.Select(entry => entry.EntryId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            project.Entries.Count,
            project.Entries.Select(entry => entry.WorkspacePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void ReapplyingACollectionRepairsByteIdenticalUnstartedDuplicateEntries()
    {
        var (store, project, catalog) = Fixture();
        store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]);
        var original = project.Entries[0];
        project.Entries.Add(new PackEntry
        {
            EntryId = "duplicate-entry",
            SourceDatPath = original.SourceDatPath,
            SourceRelativePath = original.SourceRelativePath,
            SourceBytes = original.SourceBytes,
            SourceSha256 = original.SourceSha256,
            WorkspacePath = Path.Combine(project.WorkspacePath, "entries", "duplicate-entry"),
            AddedAtUtc = original.AddedAtUtc.AddSeconds(1),
            AddedManually = false,
            Stages = original.Stages.Select(stage => new JobStageState
            {
                Name = stage.Name,
                Status = stage.Status,
                Summary = stage.Summary,
            }).ToList(),
        });

        var result = store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]);

        Assert.Equal(1, result.Removed);
        Assert.Equal(4, project.Entries.Count);
        Assert.Equal(4, project.Entries.Select(entry => entry.SourceRelativePath)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void ReapplyingACollectionPreservesTheOnlyProgressedDuplicate()
    {
        var (store, project, catalog) = Fixture();
        store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]);
        var progressed = project.Entries[0];
        var analyze = progressed.Stages.Single(stage => stage.Name == "Analyze");
        analyze.Status = JobStageStatus.Completed;
        progressed.AnalysisReportPath = Path.Combine(progressed.WorkspacePath, "artifacts", "analysis-report.json");
        var duplicate = new PackEntry
        {
            EntryId = "untouched-duplicate",
            SourceDatPath = progressed.SourceDatPath,
            SourceRelativePath = progressed.SourceRelativePath,
            SourceBytes = progressed.SourceBytes,
            SourceSha256 = progressed.SourceSha256,
            WorkspacePath = Path.Combine(project.WorkspacePath, "entries", "untouched-duplicate"),
            AddedAtUtc = progressed.AddedAtUtc.AddSeconds(1),
            AddedManually = false,
            Stages =
            [
                new JobStageState { Name = "Setup", Status = JobStageStatus.Completed },
                new JobStageState { Name = "Analyze", Status = JobStageStatus.Ready },
                new JobStageState { Name = "Process", Status = JobStageStatus.NotStarted },
                new JobStageState { Name = "Review", Status = JobStageStatus.NotStarted },
                new JobStageState { Name = "Build", Status = JobStageStatus.NotStarted },
            ],
        };
        project.Entries.Add(duplicate);

        var result = store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]);

        Assert.Equal(1, result.Removed);
        Assert.Contains(project.Entries, entry => entry.EntryId == progressed.EntryId);
        Assert.DoesNotContain(project.Entries, entry => entry.EntryId == duplicate.EntryId);
    }

    [Fact]
    public void CollectionSelectionNeverWidensEligibilityAndExcludesUnavailableDats()
    {
        var (store, project, catalog) = Fixture();

        var plan = store.PlanCollectionSelection(project, catalog, ["race:hume", "identity:unknown"]);
        store.ApplyCollectionSelection(project, catalog, ["race:hume", "identity:unknown"]);

        // The unavailable DAT is reported and excluded, and no protected block becomes eligible.
        Assert.Equal(1, plan.BlockedDatCount);
        Assert.Equal(0, plan.EligibleTextureCount);
        Assert.Equal(20, plan.ProtectedTextureCount);
        Assert.Equal(2, plan.SelectedDatCount);
        Assert.Contains("excluded", plan.Summary());
        Assert.DoesNotContain(project.Entries, entry => entry.SourceRelativePath == "ROM/1/99.DAT");
        Assert.Equal(2, project.Entries.Count);
        Assert.Equal(2, project.Collections.Count);
    }

    [Fact]
    public void DatSuppliedByASelectedCollectionCannotBeRemovedIndividually()
    {
        var (store, project, catalog) = Fixture();
        var manual = store.AddEntry(project, Path.Combine(_gameRoot, "ROM", "1", "35.DAT"));
        store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]);

        var error = Assert.Throws<InvalidOperationException>(() => store.RemoveEntry(project, manual.EntryId));

        Assert.Contains("Change the collection selection", error.Message);
        Assert.Equal(4, project.Entries.Count);
        Assert.Equal(["region:bastok-city"], project.Collections.Select(selection => selection.CollectionId));
    }

    [Fact]
    public void MismatchedClientCatalogLeavesTheProjectUnchanged()
    {
        var (store, project, catalog) = Fixture();
        store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]);
        var otherRoot = Path.Combine(_root, "other-client");
        Directory.CreateDirectory(otherRoot);
        var otherProject = store.Create("Other client", otherRoot);

        var error = Assert.Throws<InvalidDataException>(() =>
            store.ApplyCollectionSelection(otherProject, catalog, ["region:bastok-city"]));

        Assert.Contains("never used", error.Message);
        Assert.Empty(otherProject.Entries);
        Assert.Equal(4, project.Entries.Count);
    }

    [Fact]
    public void UnknownCollectionOrChangedSourceFailsClosedWithoutPartialAddition()
    {
        var (store, project, catalog) = Fixture();

        var unknown = Assert.Throws<InvalidDataException>(() =>
            store.ApplyCollectionSelection(project, catalog, ["region:invented-city"]));
        Assert.Contains("region:invented-city", unknown.Message);
        Assert.Empty(project.Entries);

        File.AppendAllText(Path.Combine(_gameRoot, "ROM", "1", "36.DAT"), "changed after the scan");
        Assert.Throws<InvalidDataException>(() =>
            store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]));
        Assert.Empty(project.Entries);
        Assert.Empty(project.Collections);
        Assert.False(Directory.Exists(Path.Combine(project.WorkspacePath, "entries", "c-")));
    }

    [Fact]
    public void SameSizeChangeToAnExistingEntryFailsCollectionPreflight()
    {
        var (store, project, catalog) = Fixture();
        var source = Path.Combine(_gameRoot, "ROM", "1", "35.DAT");
        store.AddEntry(project, source);
        var changed = File.ReadAllBytes(source);
        changed[0] ^= 0xff;
        File.WriteAllBytes(source, changed);

        var error = Assert.Throws<InvalidDataException>(() =>
            store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]));

        Assert.Contains("source hash", error.Message);
        Assert.Single(project.Entries);
        Assert.True(project.Entries[0].AddedManually);
        Assert.Empty(project.Collections);
    }

    [Fact]
    public void ProjectsWrittenBeforeCollectionsLoadWithIdenticalMembership()
    {
        var catalogPath = WriteCatalog("catalog.json", _gameRoot);
        var store = new PackProjectStore(_root);
        var project = store.Create("Legacy", _gameRoot);
        store.AddEntry(project, Path.Combine(_gameRoot, "ROM", "1", "35.DAT"));
        var manifest = Path.Combine(project.WorkspacePath, "project.json");
        var legacy = File.ReadAllText(manifest)
            .Replace("\"schemaVersion\": 2", "\"schemaVersion\": 1")
            .Replace("\"addedManually\": true,", string.Empty);
        File.WriteAllText(manifest, legacy);

        var reloaded = new PackProjectStore(_root).LoadAll().Single(item => item.Id == project.Id);

        Assert.Equal(PackProject.CurrentSchemaVersion, reloaded.SchemaVersion);
        Assert.Empty(reloaded.Collections);
        Assert.Equal(["ROM/1/35.DAT"], reloaded.Entries.Select(entry => entry.SourceRelativePath));
        Assert.All(reloaded.Entries, entry => Assert.True(entry.AddedManually));

        // A legacy manual entry survives a later collection choice that does not include it.
        var catalog = DatCatalog.Load(catalogPath, _gameRoot);
        new PackProjectStore(_root).ApplyCollectionSelection(reloaded, catalog, ["race:hume"]);
        Assert.Contains(reloaded.Entries, entry => entry.SourceRelativePath == "ROM/1/35.DAT");
    }

    [Fact]
    public void PortableTransferFlattensToIndividualAdditionsInsteadOfCollectionIntent()
    {
        var catalogPath = WriteCatalog("catalog.json", _gameRoot);
        var store = new PackProjectStore(_root);
        var project = store.Create("Exported", _gameRoot);
        store.ApplyCollectionSelection(project, DatCatalog.Load(catalogPath, _gameRoot), ["region:bastok-city"]);
        var transfer = new PortableProjectTransfer();
        var portablePath = Path.Combine(_root, "portable.json");
        transfer.Export(project, portablePath);

        var imported = transfer.Import(store, portablePath, _gameRoot);

        Assert.Empty(imported.Project.Collections);
        Assert.All(imported.Project.Entries, entry => Assert.True(entry.AddedManually));
        Assert.Equal(
            project.Entries.Select(entry => entry.SourceRelativePath).OrderBy(path => path, StringComparer.Ordinal),
            imported.Project.Entries.Select(entry => entry.SourceRelativePath).OrderBy(path => path, StringComparer.Ordinal));
        Assert.Contains(PortableProjectTransfer.CollectionCompatibilityNote, imported.Summary);

        // Imported DATs are individual additions, so a later collection choice cannot drop them.
        store.ApplyCollectionSelection(imported.Project, DatCatalog.Load(catalogPath, _gameRoot), ["race:hume"]);
        Assert.Equal(6, imported.Project.Entries.Count);
    }

    [Fact]
    public void UnsupportedProjectSchemaStillFailsClosed()
    {
        var project = new PackProject
        {
            SchemaVersion = 99,
            Id = "x",
            Name = "x",
            GameRootPath = _gameRoot,
            WorkspacePath = _root,
        };

        Assert.Throws<InvalidDataException>(() => PackProjectStore.MigrateProjectSchema(project));
    }

    [Fact]
    public void CatalogLookupPicksTheCatalogScannedFromTheSelectedClient()
    {
        var otherRoot = Path.Combine(_root, "other-client");
        Directory.CreateDirectory(otherRoot);
        WriteCatalog("catalog.json", otherRoot, withCollections: false);
        WriteCatalog("altanaxi-catalog.json", _gameRoot);

        var found = DatCatalogLocator.FindCatalogPath(_root, _gameRoot);

        Assert.Equal("altanaxi-catalog.json", Path.GetFileName(found));
        Assert.Equal(otherRoot, DatCatalogLocator.Candidates(_root)
            .Single(candidate => Path.GetFileName(candidate.CatalogPath) == "catalog.json").GameRoot);
        var loaded = DatCatalogLocator.Load(_root, _gameRoot);
        Assert.True(loaded.HasCollections);
        Assert.True(loaded.TryGetCollection("region:bastok-city", out var collection));
        Assert.Equal(4, collection.SelectableDatCount);
    }

    [Fact]
    public void SuccessfulAnalysisBatchResultsUpdateProjectWithoutCheckpointImport()
    {
        var (store, project, catalog) = Fixture();
        store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]);
        var results = project.Entries.Select(entry => new AnalysisBatchWorkerResult(
            store.ToJobManifest(project, entry),
            true,
            Path.Combine(entry.WorkspacePath, "artifacts", "analysis-report.json"),
            "Synthetic scan completed.",
            true,
            null)).ToArray();

        store.ApplyAnalysisBatchResults(project, results);

        Assert.All(project.Entries, entry =>
        {
            Assert.Equal(JobStageStatus.Completed, entry.Stages.Single(stage => stage.Name == "Analyze").Status);
            Assert.Equal(JobStageStatus.Ready, entry.Stages.Single(stage => stage.Name == "Process").Status);
            Assert.Equal("Process", entry.CurrentStage);
            Assert.EndsWith("analysis-report.json", entry.AnalysisReportPath, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void SuccessfulProcessBatchResultsUpdateProjectWithoutCheckpointImport()
    {
        var (store, project, catalog) = Fixture();
        store.ApplyCollectionSelection(project, catalog, ["region:bastok-city"]);
        var analysis = project.Entries.Select(entry => new AnalysisBatchWorkerResult(
            store.ToJobManifest(project, entry),
            true,
            Path.Combine(entry.WorkspacePath, "artifacts", "analysis-report.json"),
            "Synthetic scan completed.",
            true,
            null)).ToArray();
        store.ApplyAnalysisBatchResults(project, analysis);
        var results = project.Entries.Select(entry => new ProcessBatchWorkerResult(
            store.ToJobManifest(project, entry),
            true,
            Path.Combine(entry.WorkspacePath, "artifacts", "process", "process-report.json"),
            Path.Combine(entry.WorkspacePath, "artifacts", "review"),
            "Synthetic enhancement completed.",
            null,
            BuildVariants.Enhanced4X)).ToArray();

        store.ApplyProcessBatchResults(project, results, new Dictionary<string, bool>());

        Assert.All(project.Entries, entry =>
        {
            Assert.Equal(JobStageStatus.Completed, entry.Stages.Single(stage => stage.Name == "Process").Status);
            Assert.Equal(JobStageStatus.Ready, entry.Stages.Single(stage => stage.Name == "Review").Status);
            Assert.Equal("Review", entry.CurrentStage);
            Assert.EndsWith("process-report.json", entry.ProcessReportPath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(BuildVariants.Enhanced4X, entry.ProcessedVariant);
        });
    }

    [Fact]
    public void RebuiltCollectionCatalogSupersedesLegacyCatalogForTheSameClient()
    {
        WriteCatalog("legacy-catalog.json", _gameRoot, withCollections: false);
        var rebuiltPath = DatCatalogLocator.StarterCatalogPath(_root, _gameRoot);
        WriteCatalog(Path.GetFileName(rebuiltPath), _gameRoot);

        var found = DatCatalogLocator.FindCatalogPath(_root, _gameRoot);
        var loaded = DatCatalogLocator.Load(_root, _gameRoot);

        Assert.Equal(rebuiltPath, found);
        Assert.True(loaded.HasCollections);
        Assert.Equal(
            rebuiltPath,
            DatCatalogLocator.StarterCatalogPath(_root, _gameRoot + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void SparseStarterDoesNotSupersedeRicherExactClientCatalog()
    {
        var directory = Path.Combine(_root, "work", "dat-catalog");
        var rich = Path.Combine(directory, "rich.json");
        var sparse = Path.Combine(directory, "sparse-newer.json");
        File.WriteAllText(rich, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow.AddHours(-1),
            game_root = _gameRoot,
            collections_schema_version = 1,
            summary = new { known_dat_files = 35_177, collection_count = 378 },
            collections = Array.Empty<object>(),
            entries = Array.Empty<object>(),
        }));
        File.WriteAllText(sparse, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = _gameRoot,
            collections_schema_version = 1,
            summary = new { known_dat_files = 4, collection_count = 12 },
            collections = Array.Empty<object>(),
            entries = Array.Empty<object>(),
        }));

        Assert.Equal(rich, DatCatalogLocator.FindCatalogPath(_root, _gameRoot));
    }

    [Fact]
    public void CatalogLookupRefusesToFallBackToAnotherClient()
    {
        WriteCatalog("catalog.json", Path.Combine(_root, "other-client"), withCollections: false);

        var error = Assert.Throws<FileNotFoundException>(() =>
            DatCatalogLocator.FindCatalogPath(_root, _gameRoot));

        Assert.Contains("never used", error.Message);
    }

    [Fact]
    public void CatalogRejectsCollectionsThatNameUnknownOrUnsafePaths()
    {
        var directory = Path.Combine(_root, "work", "dat-catalog");
        var path = Path.Combine(directory, "broken.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.UtcNow,
            game_root = _gameRoot,
            collections_schema_version = 1,
            summary = new { dat_files_scanned = 1, texture_bearing_dat_files = 1, known_dat_files = 1, unknown_dat_files = 0 },
            collections = new[] { Collection("zone:ghost", "environment", "zone-scenery", "Ghost", ["ROM/1/404.DAT"]) },
            entries = new[] { CatalogEntry("ROM/1/34.DAT", "zone-scenery", ["zone:bastok-mines"]) },
        }));

        var error = Assert.Throws<InvalidDataException>(() => DatCatalog.Load(path, _gameRoot));

        Assert.Contains("not in this catalog", error.Message);
    }

    [Fact]
    public void CollectionIdsAreNormalizedBeforeUse()
    {
        Assert.Equal(
            ["race:hume", "region:bastok-city"],
            DatCollectionResolver.NormalizeIds(["  region:bastok-city ", "race:hume", "RACE:HUME", string.Empty]));
        Assert.Empty(DatCollectionResolver.NormalizeIds(null));
        Assert.Equal("ROM/1/35.DAT", DatCatalog.NormalizeRelativePath("ROM\\1\\35.DAT"));
    }

    [Fact]
    public void PortableRelativePathsAcceptEveryShippedRomVolume()
    {
        Assert.Equal("ROM5/0/7.DAT", PortableProjectTransfer.NormalizePortableRelativePath("ROM5\\0\\7.DAT"));
        Assert.Equal("ROM2/12/117.DAT", PortableProjectTransfer.NormalizePortableRelativePath("ROM2/12/117.DAT"));
        Assert.Throws<InvalidDataException>(() =>
            PortableProjectTransfer.NormalizePortableRelativePath("ROM10/0/7.DAT"));
        Assert.Throws<InvalidDataException>(() =>
            PortableProjectTransfer.NormalizePortableRelativePath("SOUND/0/7.DAT"));
    }
}
