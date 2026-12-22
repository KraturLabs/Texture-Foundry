using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace FFXITextureLab.Core;

public sealed record DiscoveryInventoryFile(string Sha256, long ByteCount, long MtimeUtcTicks);
public sealed record DiscoveryInventorySnapshot(
    string GameRoot, string TableFingerprint, IReadOnlyDictionary<string, DiscoveryInventoryFile> Files);

public sealed record LegacyProjectImportReport(
    string ProjectId,
    string ProjectName,
    int EntryCount,
    int ExactSourceCount,
    int ImportedCheckpointCount,
    int ImportedBuiltDatCount,
    int LegacyCustomCount,
    int UnmatchedCount,
    IReadOnlyList<string> Explanations);

public sealed record LegacyCorpusImportReport(
    DateTimeOffset ImportedAtUtc,
    int ProjectCount,
    int ExactSourceCount,
    int ImportedCheckpointCount,
    int ImportedBuiltDatCount,
    int LegacyCustomCount,
    int UnmatchedCount,
    IReadOnlyList<LegacyProjectImportReport> Projects);

public sealed record LogicalNodeSummary(
    string Id,
    string? ParentId,
    string Kind,
    string Label,
    int MemberPathCount,
    bool? Selected);

public sealed record LogicalNodeProgress(
    string NodeId,
    int PathCount,
    int FinishedPathCount)
{
    public bool IsFinished => PathCount > 0 && FinishedPathCount == PathCount;
}

public sealed record LogicalPathProgress(
    int PathCount,
    int FinishedPathCount)
{
    public bool IsFinished => PathCount > 0 && FinishedPathCount == PathCount;
}

public sealed record StartupLibraryFacts(
    int ConfiguredLocationCount,
    int UsableLocationCount)
{
    public bool HasUsableLibrary => UsableLocationCount > 0;
}

public sealed record LogicalSelectionSummary(
    int SelectedNodeCount,
    int SelectedPathCount,
    IReadOnlyList<string> CollapsedLabels,
    string RecipeId);

public sealed record RepresentativeSource(
    string LocationId,
    string LocationName,
    string RelativePath,
    string SourcePath,
    bool IsWorldArea,
    bool IsFurnitureOrWorldObject)
{
    /// <summary>The Select-page group the sample was drawn from, such as "Hume · Base character".</summary>
    public string SampleCategory { get; init; } = string.Empty;
}

public sealed record EnhancementQueueSummary(
    string RecipeId,
    int SelectedSourceCount,
    int ReusableSourceCount,
    int QueuedSourceCount,
    int CompletedSourceCount,
    int FailedSourceCount,
    int ActivationRequiredSourceCount = 0);

public static class LogicalSelectionToggle
{
    public static bool TargetState(bool? currentState) => currentState != true;
}

public static class EnhancementPolicies
{
    public const string Default = "default";
    public const string Other = "other";

    public static bool IsKnown(string? value) => value is Default or Other;

    public static string RequireKnown(string? value) => IsKnown(value)
        ? value!
        : throw new ArgumentException($"Unknown enhancement policy: {value}", nameof(value));

    public static bool Satisfies(string completed, string requested) =>
        RequireKnown(completed) == RequireKnown(requested) ||
        completed == Other && requested == Default;
}

public sealed record EnhancementFailureDetail(
    string RelativePath,
    string Error);

public sealed record EnhancementQueueItem(
    string SourceDatSha256,
    string RecipeId,
    string RelativePath,
    string LocationId,
    string SourcePath,
    EnhancementScanPolicy? ScanPolicy = null,
    string PolicyMode = EnhancementPolicies.Default,
    bool IsWorldArea = false,
    bool IsFurnitureOrWorldObject = false);

public sealed record EnhancementScanPolicy(
    int SchemaVersion,
    string SourceDatSha256,
    string ProfileSetId,
    int ProfileSetVersion,
    string ProfileSetSha256,
    int RecognizedTextureCount,
    int EnhanceTextureCount,
    int IgnoredOriginalTextureCount,
    int UnsupportedTextureCount,
    string SelectionPolicy,
    IReadOnlyList<PendingTextureIntent> KeepOriginalIntents);

public sealed record PackViewCandidate(
    string LocationId,
    string RelativePath,
    string ObjectSha256);

public sealed record PackViewMaterializationReport(
    string GenerationId,
    string GenerationRoot,
    int SharedPathCount,
    int DeltaPathCount,
    int HardLinkCount,
    int CopiedFileCount,
    DateTimeOffset PromotedAtUtc,
    int DamagedTextureCount = 0);

public sealed record OfflinePackSafetyReport(
    string GenerationId,
    int VerifiedViewFiles,
    int VerifiedOfficialSources,
    IReadOnlyList<string> OverlayOrder,
    bool OfficialFilesUnchanged,
    bool ViewHashesValid);

public sealed partial class FederatedLibrary
{
    internal const string CleanupStaleEnhancementQueueSql = """
        DELETE FROM enhancement_queue AS q
        WHERE q.state<>'complete'
          AND NOT EXISTS(
            SELECT 1
            FROM locations l
            JOIN installation_inventory d
              ON d.location_id=q.location_id
             AND d.relative_path=q.relative_path
             AND d.sha256=q.source_dat_sha256
            JOIN logical_location_path_membership m
              ON m.location_id=q.location_id AND m.relative_path=q.relative_path
            WHERE l.id=q.location_id AND l.table_fingerprint IS NOT NULL);
        """;

    private sealed record LogicalImportNode(
        string Id,
        string? ParentId,
        string Kind,
        string Label,
        string SortKey,
        int Depth);

    private sealed record LogicalCollectionProjection(
        DatCollection Collection,
        string? Family,
        string[] Paths);

    private static readonly (string Id, string Label)[] WearablePresentationSlots =
    [
        ("equipment:head", "Head"),
        ("equipment:body", "Body"),
        ("equipment:hands", "Hands"),
        ("equipment:legs", "Legs"),
        ("equipment:feet", "Feet"),
    ];

    private static bool IsPrimaryPresentedCollection(LogicalCollectionProjection row)
    {
        if (row.Collection.Kind.Equals("playable-race", StringComparison.OrdinalIgnoreCase) ||
            row.Collection.Id.Equals("identity:character-model", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return !WearablePresentationSlots.Any(slot =>
            row.Collection.Id.Equals(slot.Id, StringComparison.OrdinalIgnoreCase));
    }

    private static void AddPlayableCharacterPresentation(
        IReadOnlyCollection<LogicalCollectionProjection> collections,
        Action<string> ensureFamily,
        Action<string, string?, string, string, int> addNode,
        Action<string, string, string> addMembership)
    {
        var races = collections.Where(row =>
                row.Collection.Kind.Equals("playable-race", StringComparison.OrdinalIgnoreCase) &&
                row.Family?.Equals("playable-characters", StringComparison.OrdinalIgnoreCase) == true)
            .ToArray();
        var wearable = WearablePresentationSlots
            .Select(slot => new
            {
                slot.Id,
                slot.Label,
                Paths = collections.FirstOrDefault(row =>
                    row.Collection.Id.Equals(slot.Id, StringComparison.OrdinalIgnoreCase))?.Paths ?? [],
            })
            .ToArray();
        var allWearablePaths = wearable.SelectMany(row => row.Paths)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (races.Length > 0)
        {
            ensureFamily("playable-characters");
        }
        foreach (var race in races)
        {
            var raceId = race.Collection.Id;
            var racePaths = race.Paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var raceLabel = race.Collection.Label.EndsWith(" characters", StringComparison.OrdinalIgnoreCase)
                ? race.Collection.Label[..^" characters".Length]
                : race.Collection.Label;
            addNode(raceId, "family:playable-characters", "playable-race", raceLabel, 1);

            void AddChild(string suffix, string label, IEnumerable<string> paths)
            {
                var childPaths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (childPaths.Length == 0)
                {
                    return;
                }
                var childId = $"{raceId}:{suffix}";
                addNode(childId, raceId, "playable-race-section", label, 2);
                foreach (var path in childPaths)
                {
                    addMembership(childId, path, EnhancementPolicies.Default);
                }
            }

            AddChild("base", "Base character", racePaths.Except(allWearablePaths, StringComparer.OrdinalIgnoreCase));
            foreach (var slot in wearable)
            {
                AddChild(slot.Id.Split(':')[1], slot.Label,
                    racePaths.Intersect(slot.Paths, StringComparer.OrdinalIgnoreCase));
            }
        }
    }

    private static readonly JsonSerializerOptions WorkflowJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public async Task<LegacyCorpusImportReport> ImportLegacyProjectsAsync(
        PackProjectStore store,
        IProgress<LibraryProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var projects = store.LoadAll(includeArchived: true);
        var reports = new List<LegacyProjectImportReport>(projects.Count);
        for (var index = 0; index < projects.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var project = projects[index];
            var report = await ImportLegacyProjectAsync(project, cancellationToken);
            reports.Add(report);
            progress?.Report(new LibraryProgress(
                "legacy-import", index + 1, projects.Count,
                $"Imported legacy evidence from {project.Name}."));
        }

        return new LegacyCorpusImportReport(
            DateTimeOffset.UtcNow,
            reports.Count,
            reports.Sum(item => item.ExactSourceCount),
            reports.Sum(item => item.ImportedCheckpointCount),
            reports.Sum(item => item.ImportedBuiltDatCount),
            reports.Sum(item => item.LegacyCustomCount),
            reports.Sum(item => item.UnmatchedCount),
            reports);
    }

    public IReadOnlyList<LegacyProjectImportReport> LegacyImportReports()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT report_json FROM legacy_imports ORDER BY imported_at_utc, project_id;";
        using var reader = command.ExecuteReader();
        var reports = new List<LegacyProjectImportReport>();
        while (reader.Read())
        {
            var report = JsonSerializer.Deserialize<LegacyProjectImportReport>(reader.GetString(0), WorkflowJson);
            if (report is not null)
            {
                reports.Add(report);
            }
        }
        return reports;
    }

    private async Task<LegacyProjectImportReport> ImportLegacyProjectAsync(
        PackProject project,
        CancellationToken cancellationToken)
    {
        var explanations = new List<string>();
        var exactSources = 0;
        var checkpoints = 0;
        var builtDats = 0;
        var custom = 0;
        var unmatched = 0;
        var checkpointRows = new List<(PackEntry Entry, string ReportSha)>();
        var builtRows = new List<(PackEntry Entry, BuildReport Report, LibraryObject Object, string ReportSha)>();

        foreach (var entry in project.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceMatches = ActiveSourceMatches(entry.SourceRelativePath, entry.SourceSha256);
            if (!sourceMatches)
            {
                unmatched++;
                explanations.Add($"{entry.SourceRelativePath}: no registered active source has the recorded SHA-256.");
                continue;
            }
            exactSources++;

            if (entry.AddedManually)
            {
                custom++;
            }

            if (!string.IsNullOrWhiteSpace(entry.ProcessReportPath) &&
                IsRegularFileInside(entry.ProcessReportPath, entry.WorkspacePath) &&
                IsCompletedJsonReport(entry.ProcessReportPath))
            {
                var reportObject = await PutObjectAsync(entry.ProcessReportPath, cancellationToken);
                checkpointRows.Add((entry, reportObject.Sha256));
                checkpoints++;
            }

            if (!string.IsNullOrWhiteSpace(entry.BuildReportPath) &&
                IsRegularFileInside(entry.BuildReportPath, entry.WorkspacePath))
            {
                var build = ReadBuildReport(entry.BuildReportPath);
                if (build is not null && ValidateLegacyBuild(entry, build))
                {
                    var reportObject = await PutObjectAsync(entry.BuildReportPath, cancellationToken);
                    var outputObject = await PutObjectAsync(build.OutputDat, cancellationToken);
                    builtRows.Add((entry, build, outputObject, reportObject.Sha256));
                    builtDats++;
                }
                else
                {
                    explanations.Add($"{entry.SourceRelativePath}: build evidence was present but did not pass exact validation.");
                }
            }
        }

        var importedAt = DateTimeOffset.UtcNow;
        var report = new LegacyProjectImportReport(
            project.Id, project.Name, project.Entries.Count, exactSources, checkpoints, builtDats,
            custom, unmatched, explanations);
        using var writeLease = AcquireSerializedWrite(cancellationToken);
        using var transaction = BeginSerializedWrite(cancellationToken);
        try
        {
            ExecuteInTransaction(transaction,
                "DELETE FROM legacy_checkpoints WHERE project_id=$project; " +
                "DELETE FROM legacy_custom_membership WHERE project_id=$project;",
                ("$project", project.Id));

            foreach (var row in checkpointRows)
            {
                ExecuteInTransaction(transaction, """
                    INSERT INTO legacy_checkpoints(
                      project_id, entry_id, relative_path, source_dat_sha256, recipe_id,
                      report_sha256, imported_at_utc)
                    VALUES($project,$entry,$path,$source,$recipe,$report,$imported);
                    """,
                    ("$project", project.Id), ("$entry", row.Entry.EntryId),
                    ("$path", DatCatalog.NormalizeRelativePath(row.Entry.SourceRelativePath)),
                    ("$source", row.Entry.SourceSha256.ToLowerInvariant()),
                    ("$recipe", row.Entry.ProcessedVariant ?? row.Entry.RequestedVariant),
                    ("$report", row.ReportSha), ("$imported", importedAt.ToString("O")));
            }

            foreach (var row in builtRows)
            {
                var provenance = JsonSerializer.Serialize(new
                {
                    source = "legacy-project",
                    projectId = project.Id,
                    entryId = row.Entry.EntryId,
                    sourceDatSha256 = row.Entry.SourceSha256.ToLowerInvariant(),
                    outputSha256 = row.Object.Sha256,
                    reportSha256 = row.ReportSha,
                    recipeId = row.Entry.BuiltVariant ?? row.Report.Variant,
                }, WorkflowJson);
                var variantKey = Sha256Text(provenance);
                ExecuteInTransaction(transaction, """
                    INSERT OR REPLACE INTO built_dat_variants(
                      variant_key, source_dat_sha256, provenance_json, object_sha256, validation_schema)
                    VALUES($key,$source,$provenance,$object,1);
                    INSERT OR REPLACE INTO preferred_built_variants(source_dat_sha256,variant_key)
                    VALUES($source,$key);
                    INSERT OR REPLACE INTO active_built_recipes(source_dat_sha256,recipe_id,variant_key)
                    VALUES($source,$recipe,$key);
                    """,
                    ("$key", variantKey), ("$source", row.Entry.SourceSha256.ToLowerInvariant()),
                    ("$provenance", provenance), ("$object", row.Object.Sha256),
                    ("$recipe", row.Entry.BuiltVariant ?? row.Report.Variant));
            }

            foreach (var entry in project.Entries.Where(item => item.AddedManually &&
                         ActiveSourceMatches(item.SourceRelativePath, item.SourceSha256)))
            {
                ExecuteInTransaction(transaction, """
                    INSERT INTO legacy_custom_membership(
                      project_id, relative_path, source_dat_sha256, label)
                    VALUES($project,$path,$source,$label);
                    """,
                    ("$project", project.Id),
                    ("$path", DatCatalog.NormalizeRelativePath(entry.SourceRelativePath)),
                    ("$source", entry.SourceSha256.ToLowerInvariant()),
                    ("$label", $"Legacy custom content — {project.Name}"));
            }

            ExecuteInTransaction(transaction, """
                INSERT OR REPLACE INTO legacy_imports(project_id,imported_at_utc,report_json)
                VALUES($project,$imported,$report);
                """,
                ("$project", project.Id), ("$imported", importedAt.ToString("O")),
                ("$report", JsonSerializer.Serialize(report, WorkflowJson)));
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
        return report;
    }

    public void ImportLogicalCatalog(DatCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var location = Locations().SingleOrDefault(item =>
            item.GameRoot.Equals(catalog.GameRoot, StringComparison.OrdinalIgnoreCase));
        ImportLogicalCatalogs(
            location is null
                ? new Dictionary<string, DatCatalog>(StringComparer.Ordinal)
                : new Dictionary<string, DatCatalog>(StringComparer.Ordinal) { [location.Id] = catalog },
            location is null ? [catalog] : []);
    }

    public void ImportLogicalCatalogs(
        IReadOnlyDictionary<string, DatCatalog> catalogsByLocation,
        IReadOnlyCollection<DatCatalog>? catalogsWithoutLocations = null,
        IReadOnlyDictionary<string, string>? sourceFingerprints = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalogsByLocation);
        cancellationToken.ThrowIfCancellationRequested();
        var locations = Locations().ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var (locationId, catalog) in catalogsByLocation)
        {
            if (!locations.TryGetValue(locationId, out var location) ||
                !location.GameRoot.Equals(catalog.GameRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("A logical catalog was assigned to the wrong game installation.");
            }
        }
        var activePathsByLocation = catalogsByLocation.Keys.ToDictionary(
            locationId => locationId,
            ActiveCatalogPaths,
            StringComparer.Ordinal);
        var imports = catalogsByLocation.Select(pair => (LocationId: (string?)pair.Key, pair.Value))
            .Concat((catalogsWithoutLocations ?? []).Select(catalog => (LocationId: (string?)null, catalog)))
            .ToArray();
        var nodes = new Dictionary<string, LogicalImportNode>(StringComparer.OrdinalIgnoreCase);
        var memberships = new HashSet<(string NodeId, string? LocationId, string Path, string PolicyMode)>();
        var preservedSelections = new List<(string NodeId, bool Selected, string UpdatedAt)>();

        void AddNode(string id, string? parentId, string kind, string label, int depth)
        {
            nodes.TryAdd(id, new LogicalImportNode(id, parentId, kind, label, label, depth));
        }

        void AddMembership(string nodeId, string? locationId, string path, string policyMode)
        {
            path = DatCatalog.NormalizeRelativePath(path);
            if (locationId is not null && !activePathsByLocation[locationId].Contains(path))
            {
                return;
            }
            memberships.Add((nodeId, locationId, path, EnhancementPolicies.RequireKnown(policyMode)));
        }

        var familyLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["environment"] = "World areas",
            ["playable-characters"] = "Playable characters",
            ["equipment"] = "Equipment",
            ["npcs-and-monsters"] = "NPCs and monsters",
            ["furniture-and-objects"] = "Furniture and world objects",
            ["effects"] = "Effects",
            ["images"] = "Images and cutscenes",
            ["unclassified"] = "Unclassified",
            ["other"] = "Other",
        };

        void EnsureFamily(string family)
        {
            if (!familyLabels.TryGetValue(family, out var label))
            {
                throw new InvalidDataException($"Unknown logical content family: {family}");
            }
            AddNode($"family:{family}", null, "family", label, 0);
        }

        foreach (var (locationId, catalog) in imports)
        {
            var usableEntries = catalog.Entries
                .Where(entry => entry.CanAnalyze && entry.EligibleTextureCount > 0)
                .ToDictionary(entry => DatCatalog.NormalizeRelativePath(entry.RelativePath),
                    StringComparer.OrdinalIgnoreCase);
            var collections = catalog.Collections
                .Where(collection => !collection.Diagnostic &&
                                     !collection.Kind.Equals("client-usage", StringComparison.OrdinalIgnoreCase))
                .Select(collection => new LogicalCollectionProjection(
                    collection,
                    LogicalFamily(collection),
                    collection.DatPaths
                        .Select(DatCatalog.NormalizeRelativePath)
                        .Where(usableEntries.ContainsKey)
                        .ToArray()))
                .Where(row => row.Family is not null && row.Paths.Length > 0)
                .ToArray();
            var regions = collections.Where(row =>
                row.Collection.Kind.Equals("region", StringComparison.OrdinalIgnoreCase)).ToArray();
            var classifiedPaths = collections
                .SelectMany(row => row.Paths)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            AddPlayableCharacterPresentation(
                collections,
                EnsureFamily,
                AddNode,
                (nodeId, path, policy) => AddMembership(nodeId, locationId, path, policy));
            foreach (var row in collections.Where(IsPrimaryPresentedCollection).OrderBy(row =>
                         row.Collection.Kind.Equals("region", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
            {
                var collection = row.Collection;
                var family = row.Family!;
                var parentId = $"family:{family}";
                var depth = 1;
                if (collection.Kind.StartsWith("zone", StringComparison.OrdinalIgnoreCase))
                {
                    var bestRegion = regions
                        .Select(region => new
                        {
                            Region = region,
                            Overlap = region.Paths.Intersect(row.Paths, StringComparer.OrdinalIgnoreCase).Count(),
                        })
                        .Where(candidate => candidate.Overlap > 0)
                        .OrderByDescending(candidate => candidate.Overlap)
                        .ThenBy(candidate => candidate.Region.Paths.Length)
                        .FirstOrDefault();
                    if (bestRegion is not null)
                    {
                        parentId = bestRegion.Region.Collection.Id;
                        depth = 2;
                    }
                }
                var label = CanonicalLogicalLabel(collection.Id, collection.Label);
                EnsureFamily(family);
                AddNode(collection.Id, parentId, collection.Kind, label, depth);
                var policy = family.Equals("other", StringComparison.OrdinalIgnoreCase)
                    ? EnhancementPolicies.Other
                    : EnhancementPolicies.Default;
                foreach (var path in row.Paths)
                {
                    AddMembership(collection.Id, locationId, path, policy);
                }
            }

            foreach (var (path, entry) in usableEntries.Where(pair => !classifiedPaths.Contains(pair.Key)))
            {
                var fallbackFamily = LogicalFamilyForCategory(entry.Category);
                if (fallbackFamily is null)
                {
                    continue;
                }
                EnsureFamily(fallbackFamily);
                var presentedCategory = entry.Category.Equals("animation", StringComparison.OrdinalIgnoreCase)
                    ? "effect"
                    : entry.Category.ToLowerInvariant();
                var nodeId = $"identity:{presentedCategory}";
                var label = presentedCategory == "effect" ? "Effects" : entry.CategoryDisplay;
                AddNode(nodeId, $"family:{fallbackFamily}", "identity", label, 1);
                AddMembership(nodeId, locationId, path,
                    fallbackFamily == "other"
                        ? EnhancementPolicies.Other
                        : EnhancementPolicies.Default);
                classifiedPaths.Add(path);
            }

            foreach (var (path, entry) in usableEntries)
            {
                var isUnclassified = (!entry.IdentityStatus.Equals("known", StringComparison.OrdinalIgnoreCase) ||
                                      entry.Category is "unknown" or "named-asset") &&
                                     !classifiedPaths.Contains(path);
                if (isUnclassified)
                {
                    EnsureFamily("unclassified");
                    var pieces = path.Split('/');
                    var bank = pieces[0];
                    var bankId = $"unclassified-bank:{bank.ToLowerInvariant()}";
                    var datId = $"unclassified-dat:{path.ToLowerInvariant()}";
                    AddNode(bankId, "family:unclassified", "unclassified-bank", bank.ToUpperInvariant(), 1);
                    AddNode(datId, bankId, "unclassified-dat", string.Join('/', pieces.Skip(1)), 2);
                    AddMembership(bankId, locationId, path, EnhancementPolicies.Default);
                    AddMembership(datId, locationId, path, EnhancementPolicies.Default);
                }
                if (entry.ProtectedTextureCount > 0)
                {
                    EnsureFamily("other");
                    const string nodeId = "other:optional-protected";
                    AddNode(nodeId, "family:other", "other-policy",
                        "Optional effects and special textures", 1);
                    AddMembership(nodeId, locationId, path, EnhancementPolicies.Other);
                }
            }
        }

        ExecuteSerializedWrite(() =>
        {
            preservedSelections.Clear();
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = "SELECT node_id,selected,updated_at_utc FROM selections;";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    preservedSelections.Add((reader.GetString(0), reader.GetInt32(1) == 1, reader.GetString(2)));
                }
            }
            using var transaction = _connection.BeginTransaction();
            try
            {
                ExecuteInTransaction(transaction,
                    "DELETE FROM selections; DELETE FROM logical_location_path_membership; " +
                    "DELETE FROM logical_path_membership; DELETE FROM logical_nodes; DELETE FROM pack_excluded_paths;");
                foreach (var node in nodes.Values.OrderBy(node => node.Depth).ThenBy(node => node.SortKey,
                             StringComparer.OrdinalIgnoreCase))
                {
                    ExecuteInTransaction(transaction, """
                        INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key)
                        VALUES($id,$parent,$kind,$label,$sort);
                        """,
                        ("$id", node.Id), ("$parent", (object?)node.ParentId ?? DBNull.Value), ("$kind", node.Kind),
                        ("$label", node.Label), ("$sort", node.SortKey));
                }
                foreach (var selection in preservedSelections.Where(selection => nodes.ContainsKey(selection.NodeId)))
                {
                    ExecuteInTransaction(transaction, """
                        INSERT INTO selections(node_id,selected,updated_at_utc)
                        VALUES($node,$selected,$updated);
                        """,
                        ("$node", selection.NodeId), ("$selected", selection.Selected ? 1 : 0),
                        ("$updated", selection.UpdatedAt));
                }
                SeedSelectedDescendants(transaction);
                foreach (var membership in memberships)
                {
                    ExecuteInTransaction(transaction, """
                        INSERT OR IGNORE INTO logical_path_membership(node_id,relative_path)
                        VALUES($node,$path);
                        """,
                        ("$node", membership.NodeId), ("$path", membership.Path));
                    if (membership.LocationId is not null)
                    {
                        ExecuteInTransaction(transaction, """
                            INSERT INTO logical_location_path_membership(
                              node_id,location_id,relative_path,policy_mode)
                            VALUES($node,$location,$path,$policy);
                            """,
                            ("$node", membership.NodeId), ("$location", membership.LocationId),
                            ("$path", membership.Path), ("$policy", membership.PolicyMode));
                    }
                }
                if (sourceFingerprints is not null)
                {
                    foreach (var (locationId, fingerprint) in sourceFingerprints)
                    {
                        ExecuteInTransaction(transaction, """
                            INSERT OR REPLACE INTO catalog_imports(
                              location_id,source_fingerprint,catalog_path,imported_at_utc)
                            VALUES($location,$fingerprint,$path,$updated);
                            """,
                            ("$location", locationId), ("$fingerprint", fingerprint),
                            ("$path", catalogsByLocation[locationId].CatalogPath),
                            ("$updated", DateTimeOffset.UtcNow.ToString("O")));
                    }
                }
                ExecuteInTransaction(transaction, CleanupStaleEnhancementQueueSql);
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        });
    }

    private HashSet<string> ActiveCatalogPaths(string locationId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.relative_path FROM installation_inventory d
            JOIN locations l ON l.id=d.location_id AND l.table_fingerprint IS NOT NULL
            WHERE d.location_id=$location AND d.exists_on_disk=1 AND d.sha256 IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$location", locationId);
        using var reader = command.ExecuteReader();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            paths.Add(DatCatalog.NormalizeRelativePath(reader.GetString(0)));
        }
        return paths;
    }

    public string ActiveSourceFingerprint(string locationId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.relative_path,d.sha256 FROM installation_inventory d
            JOIN locations l ON l.id=d.location_id AND l.table_fingerprint IS NOT NULL
            WHERE d.location_id=$location AND d.exists_on_disk=1 AND d.sha256 IS NOT NULL
            ORDER BY d.relative_path COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$location", locationId);
        using var reader = command.ExecuteReader();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes("texture-foundry-catalog-discovery-v3"));
        hash.AppendData([0]);
        var count = 0;
        while (reader.Read())
        {
            hash.AppendData(Encoding.UTF8.GetBytes(
                DatCatalog.NormalizeRelativePath(reader.GetString(0)).ToUpperInvariant()));
            hash.AppendData([0]);
            hash.AppendData(Encoding.ASCII.GetBytes(reader.GetString(1).ToLowerInvariant()));
            hash.AppendData([0x0A]);
            count++;
        }
        if (count == 0)
        {
            throw new InvalidOperationException("Check this installation before refreshing its texture catalog.");
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public DiscoveryInventorySnapshot DiscoveryInventory(string locationId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT l.game_root,l.table_fingerprint,d.relative_path,d.sha256,d.byte_count,d.mtime_utc_ticks
            FROM locations l
            JOIN installation_inventory d ON d.location_id=l.id
            WHERE l.id=$location AND d.exists_on_disk=1 AND d.sha256 IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$location", locationId);
        using var reader = command.ExecuteReader();
        string? root = null;
        string? table = null;
        var files = new Dictionary<string, DiscoveryInventoryFile>(StringComparer.Ordinal);
        while (reader.Read())
        {
            root = reader.GetString(0);
            table = reader.GetString(1);
            if (!reader.IsDBNull(4) && !reader.IsDBNull(5))
            {
                files.Add(DatCatalog.NormalizeRelativePath(reader.GetString(2)).ToLowerInvariant(),
                    new DiscoveryInventoryFile(reader.GetString(3).ToLowerInvariant(), reader.GetInt64(4), reader.GetInt64(5)));
            }
        }
        return root is not null && table is not null
            ? new DiscoveryInventorySnapshot(root, table, files)
            : throw new InvalidOperationException("Check this installation before preparing discovery.");
    }

    public string? PreviousCatalogImportPath(string locationId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT catalog_path FROM catalog_imports WHERE location_id=$location;";
        command.Parameters.AddWithValue("$location", locationId);
        return command.ExecuteScalar() as string;
    }

    public bool HasCatalogImport(string locationId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM catalog_imports WHERE location_id=$location);";
        command.Parameters.AddWithValue("$location", locationId);
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    public bool CatalogImportIsCurrent(string locationId, string sourceFingerprint, string catalogPath)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM catalog_imports
              WHERE location_id=$location AND source_fingerprint=$fingerprint
                AND catalog_path=$path COLLATE NOCASE);
            """;
        command.Parameters.AddWithValue("$location", locationId);
        command.Parameters.AddWithValue("$fingerprint", sourceFingerprint);
        command.Parameters.AddWithValue("$path", Path.GetFullPath(catalogPath));
        return File.Exists(catalogPath) &&
               Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    public string? CurrentCatalogImportPath(string locationId, string sourceFingerprint)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT catalog_path FROM catalog_imports
            WHERE location_id=$location AND source_fingerprint=$fingerprint;
            """;
        command.Parameters.AddWithValue("$location", locationId);
        command.Parameters.AddWithValue("$fingerprint", sourceFingerprint);
        var path = command.ExecuteScalar() as string;
        return path is not null && File.Exists(path) ? Path.GetFullPath(path) : null;
    }

    private static string? LogicalFamily(DatCollection collection)
    {
        var id = collection.Id.ToLowerInvariant();
        if (id is "identity:unknown" or "identity:named-asset" ||
            collection.Kind is "unclassified-bank" or "unclassified-dat")
        {
            return null;
        }
        if (id is "identity:effect" or "identity:animation")
        {
            return "effects";
        }
        if (id is "identity:map" or "identity:ui" ||
            collection.Kind.Equals("other-policy", StringComparison.OrdinalIgnoreCase))
        {
            return "other";
        }
        if (id is "identity:image" or "identity:cutscene-artwork")
        {
            return "images";
        }
        if (collection.Family.Equals("effects-and-animations", StringComparison.OrdinalIgnoreCase))
        {
            return "effects";
        }
        if (collection.Family.Equals("maps-and-interface", StringComparison.OrdinalIgnoreCase) &&
            (id is "identity:map" or "identity:ui"))
        {
            return "other";
        }
        return collection.Family.ToLowerInvariant() switch
        {
            "world" => "environment",
            "characters" => "playable-characters",
            "environment" or "playable-characters" or "equipment" or "npcs-and-monsters" or
            "effects" or
            "furniture-and-objects" or "images" or "other" => collection.Family.ToLowerInvariant(),
            _ => "other",
        };
    }

    private static string? LogicalFamilyForCategory(string category)
    {
        return category.ToLowerInvariant() switch
        {
            "zone-scenery" => "environment",
            "character-model" => "playable-characters",
            "entity-model" => "npcs-and-monsters",
            "furniture" or "object" => "furniture-and-objects",
            "image" or "cutscene-artwork" => "images",
            "effect" or "animation" => "effects",
            "map" or "ui" => "other",
            _ => null,
        };
    }

    // Availability is current scoped inventory, never retained-output compatibility.
    private const string EffectivePathMembershipSql = """
        SELECT DISTINCT m.node_id,m.relative_path COLLATE NOCASE AS relative_path
        FROM logical_location_path_membership m
        JOIN locations l ON l.id=m.location_id AND l.enabled=1 AND l.table_fingerprint IS NOT NULL
        JOIN installation_inventory d ON d.location_id=m.location_id AND d.relative_path=m.relative_path
          AND d.exists_on_disk=1 AND d.sha256 IS NOT NULL
        """;

    // Both Compare Samples and normal Enhance consume these exact Library-owned family
    // memberships. The block router remains the sole authority for treatment decisions.
    private const string RoutingContextCtes = """
        , routing_membership_ancestors(location_id,relative_path,id,parent_id) AS (
          SELECT s.location_id,s.relative_path,n.id,n.parent_id
          FROM requested_routing_sources s
          JOIN logical_location_path_membership m
            ON m.location_id=s.location_id AND m.relative_path=s.relative_path
          JOIN logical_nodes n ON n.id=m.node_id
          UNION
          SELECT a.location_id,a.relative_path,n.id,n.parent_id
          FROM routing_membership_ancestors a
          JOIN logical_nodes n ON n.id=a.parent_id
        ), routing_contexts AS (
          SELECT location_id,relative_path,
            MAX(CASE WHEN id='family:environment' THEN 1 ELSE 0 END) AS is_world_area,
            MAX(CASE WHEN id='family:furniture-and-objects' THEN 1 ELSE 0 END) AS is_furniture
          FROM routing_membership_ancestors
          GROUP BY location_id,relative_path
        )
        """;

    public IReadOnlyList<LogicalNodeSummary> LogicalNodes(string? parentId = null) =>
        ReadEffectiveLogicalNodes(parentId, descendants: false);

    private IReadOnlyList<LogicalNodeSummary> ReadEffectiveLogicalNodes(string? parentId, bool descendants)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE requested(id) AS (
              SELECT id FROM logical_nodes
              WHERE (($parent IS NULL AND parent_id IS NULL) OR parent_id=$parent)
            """ + (descendants ? " UNION ALL SELECT n.id FROM logical_nodes n JOIN requested r ON n.parent_id=r.id " : "") + """
            ), included(root,id) AS MATERIALIZED (
              SELECT id,id FROM requested
              UNION ALL SELECT i.root,n.id FROM logical_nodes n JOIN included i ON n.parent_id=i.id
            ), effective(node_id,relative_path) AS (
            """ + EffectivePathMembershipSql + """
            ), counts AS MATERIALIZED (
              SELECT i.root,COUNT(DISTINCT m.relative_path) AS paths,COUNT(*) AS memberships,
                SUM(CASE WHEN s.selected=1 THEN 1 ELSE 0 END) AS selected
              FROM included i JOIN effective m ON m.node_id=i.id
              LEFT JOIN selections s ON s.node_id=m.node_id GROUP BY i.root
            )
            SELECT n.id,n.parent_id,n.kind,n.label,COALESCE(c.paths,0),
              CASE WHEN c.memberships IS NULL OR c.selected=0 THEN 0
                   WHEN c.selected=c.memberships THEN 1 ELSE NULL END
            FROM requested r JOIN logical_nodes n ON n.id=r.id LEFT JOIN counts c ON c.root=n.id
            ORDER BY n.sort_key COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$parent", parentId is null ? DBNull.Value : parentId);
        using var reader = command.ExecuteReader();
        var rows = new List<LogicalNodeSummary>();
        while (reader.Read()) rows.Add(new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetBoolean(5)));
        return rows;
    }

    public StartupLibraryFacts GetStartupLibraryFacts()
    {
        var locations = Locations();
        var usableLocationCount = 0;
        foreach (var location in locations.Where(item => item.Enabled && item.TableFingerprint is not null))
        {
            using var supportedSource = _connection.CreateCommand();
            supportedSource.CommandText = """
                SELECT EXISTS(
                  SELECT 1
                  FROM installation_inventory d
                  JOIN logical_location_path_membership m
                    ON m.location_id=d.location_id AND m.relative_path=d.relative_path
                  WHERE d.location_id=$location
                    AND d.exists_on_disk=1 AND d.sha256 IS NOT NULL
                    AND m.policy_mode='default');
                """;
            supportedSource.Parameters.AddWithValue("$location", location.Id);
            if (Convert.ToInt32(supportedSource.ExecuteScalar()) != 1)
            {
                continue;
            }

            var fingerprint = ActiveSourceFingerprint(location.Id);
            if (CurrentCatalogImportPath(location.Id, fingerprint) is not null)
            {
                usableLocationCount++;
            }
        }
        return new StartupLibraryFacts(locations.Count, usableLocationCount);
    }

    public IReadOnlyList<LogicalNodeSummary> LogicalDescendants(string parentId) =>
        ReadEffectiveLogicalNodes(parentId, descendants: true);

    public void SetLogicalSelection(string nodeId, bool selected)
    {
        SetLogicalSelections([nodeId], selected);
    }

    public void SetLogicalSelections(IReadOnlyCollection<string> nodeIds, bool selected)
    {
        if (nodeIds.Count == 0)
        {
            return;
        }
        using var writeLease = AcquireSerializedWrite();
        using var transaction = BeginSerializedWrite();
        var updated = DateTimeOffset.UtcNow.ToString("O");
        foreach (var nodeId in nodeIds.Distinct(StringComparer.Ordinal))
        {
            ExecuteInTransaction(transaction, """
                INSERT OR REPLACE INTO selections(node_id,selected,updated_at_utc)
                VALUES($node,$selected,$updated);
                WITH RECURSIVE descendants(id) AS (
                  SELECT id FROM logical_nodes WHERE parent_id=$node
                  UNION ALL
                  SELECT n.id FROM logical_nodes n JOIN descendants d ON n.parent_id=d.id
                )
                INSERT OR REPLACE INTO selections(node_id,selected,updated_at_utc)
                SELECT id,$selected,$updated FROM descendants;
                """,
                ("$node", nodeId), ("$selected", selected ? 1 : 0), ("$updated", updated));
        }
        foreach (var nodeId in nodeIds.Distinct(StringComparer.Ordinal))
        {
            RecalculateParentSelection(transaction, nodeId);
        }
        transaction.Commit();
    }

    public void ClearLogicalSelections()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "DELETE FROM selections;";
        ExecuteSerializedWrite(command.ExecuteNonQuery);
    }

    public string ActiveRecipe
    {
        get
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT value FROM library_settings WHERE key='active_recipe';";
            return command.ExecuteScalar() as string ?? BuildVariants.Enhanced4XSinglePass;
        }
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("Choose a quality recipe.", nameof(value));
            }
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT OR REPLACE INTO library_settings(key,value,updated_at_utc)
                VALUES('active_recipe',$value,$updated);
                """;
            command.Parameters.AddWithValue("$value", value.Trim());
            command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
            ExecuteSerializedWrite(command.ExecuteNonQuery);
        }
    }

    public string GpuWorkloadMode
    {
        get
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT value FROM library_settings WHERE key='gpu_workload_mode';";
            var stored = command.ExecuteScalar() as string;
            return GpuWorkloadModes.IsKnown(stored) ? stored! : GpuWorkloadModes.FullSpeed;
        }
        set
        {
            var mode = GpuWorkloadModes.RequireKnown(value);
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT OR REPLACE INTO library_settings(key,value,updated_at_utc)
                VALUES('gpu_workload_mode',$value,$updated);
                """;
            command.Parameters.AddWithValue("$value", mode);
            command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
            ExecuteSerializedWrite(command.ExecuteNonQuery);
        }
    }

    public LogicalSelectionSummary SelectionSummary()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            WITH all_path_membership(node_id,relative_path) AS (
            """ + EffectivePathMembershipSql + """
            ), selected_nodes AS (
              SELECT n.id,n.parent_id,n.label FROM logical_nodes n
              JOIN selections s ON s.node_id=n.id WHERE s.selected=1
            ), selected_paths AS (
              SELECT DISTINCT m.relative_path FROM all_path_membership m
              JOIN selected_nodes n ON n.id=m.node_id
            )
            SELECT (SELECT COUNT(*) FROM selected_nodes),(SELECT COUNT(*) FROM selected_paths);
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        var selectedCount = reader.GetInt32(0);
        var pathCount = reader.GetInt32(1);
        var labels = new List<string>();
        using var labelsCommand = _connection.CreateCommand();
        labelsCommand.CommandText = """
            SELECT n.label FROM logical_nodes n JOIN selections s ON s.node_id=n.id
            WHERE s.selected=1 AND n.kind<>'family' AND NOT EXISTS(
              SELECT 1 FROM logical_nodes p JOIN selections ps ON ps.node_id=p.id
              WHERE p.id=n.parent_id AND ps.selected=1 AND p.kind<>'family')
            ORDER BY n.sort_key COLLATE NOCASE LIMIT 12;
            """;
        using var labelsReader = labelsCommand.ExecuteReader();
        while (labelsReader.Read())
        {
            labels.Add(labelsReader.GetString(0));
        }
        return new LogicalSelectionSummary(selectedCount, pathCount, labels, ActiveRecipe);
    }

    public int LogicalPathCountForNodes(IReadOnlyCollection<string> nodeIds)
    {
        var ids = nodeIds.Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
        {
            return 0;
        }
        using var command = _connection.CreateCommand();
        var parameters = ids.Select((_, index) => $"$node{index}").ToArray();
        command.CommandText = """
            WITH RECURSIVE requested_nodes(id) AS (
              VALUES
            """ + string.Join(',', parameters.Select(parameter => $"({parameter})")) + """
            ), included_nodes(id) AS (
              SELECT id FROM requested_nodes
              UNION
              SELECT n.id FROM logical_nodes n JOIN included_nodes p ON n.parent_id=p.id
            ), all_path_membership(node_id,relative_path) AS (
            """ + EffectivePathMembershipSql + """
            )
            SELECT COUNT(DISTINCT m.relative_path)
            FROM all_path_membership m JOIN included_nodes n ON n.id=m.node_id;
            """;
        for (var index = 0; index < ids.Length; index++)
        {
            command.Parameters.AddWithValue(parameters[index], ids[index]);
        }
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public LogicalPathProgress LogicalPathProgressForNodes(IReadOnlyCollection<string> nodeIds)
    {
        return CompatiblePathProgress(nodeIds);
    }

    public LogicalPathProgress LogicalPathLibraryProgressForNodes(IReadOnlyCollection<string> nodeIds)
    {
        return CompatiblePathProgress(nodeIds);
    }

    public LogicalPathProgress LogicalPathLibraryProgressForNodes(IReadOnlyCollection<string> nodeIds,
        EnhancementCompatibilitySession session)
    {
        return CompatiblePathProgress(nodeIds, session);
    }

    public IReadOnlyList<RepresentativeSource> RepresentativeSources(string nodeId, int limit = 6)
        => RepresentativeSources([nodeId], limit);

    /// <summary>Exact Custom Models corpus paths, with the normal Library routing authority.</summary>
    public IReadOnlyList<RepresentativeSource> CustomModelSampleSources(IEnumerable<string> paths)
    {
        var requested = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (requested.Length == 0 || requested.Length > 20) throw new ArgumentException("Invalid sample paths.");
        using var command = _connection.CreateCommand();
        var parameters = requested.Select((_, i) => "$sample" + i).ToArray();
        command.CommandText = """
            WITH RECURSIVE requested_routing_sources(location_id,relative_path) AS (
              SELECT d.location_id,d.relative_path FROM installation_inventory d
              JOIN locations l ON l.id=d.location_id
              WHERE l.enabled=1 AND l.table_fingerprint IS NOT NULL AND d.exists_on_disk=1
                AND d.sha256 IS NOT NULL AND d.relative_path IN (
            """ + string.Join(',', parameters) + ")) " + RoutingContextCtes + """
            SELECT s.location_id,l.display_name,s.relative_path,l.game_root,
                   COALESCE(c.is_world_area,0),COALESCE(c.is_furniture,0)
            FROM requested_routing_sources s JOIN locations l ON l.id=s.location_id
            LEFT JOIN routing_contexts c ON c.location_id=s.location_id AND c.relative_path=s.relative_path;
            """;
        for (var i = 0; i < requested.Length; i++) command.Parameters.AddWithValue(parameters[i], requested[i]);
        using var reader = command.ExecuteReader();
        var rows = new List<RepresentativeSource>();
        while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            Path.Combine(reader.GetString(3), reader.GetString(2).Replace('/', Path.DirectorySeparatorChar)),
            reader.GetBoolean(4), reader.GetBoolean(5)));
        return rows.GroupBy(row => row.LocationId).Where(group => group.Count() == requested.Length)
            .OrderBy(group => group.Key, StringComparer.Ordinal).FirstOrDefault()?.ToArray() ?? [];
    }

    public IReadOnlyList<RepresentativeSource> RepresentativeSources(
        IEnumerable<string> nodeIds,
        int limit = 10)
    {
        if (limit is < 1 or > 12)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Use a representative sample of 1 to 12 DATs.");
        }
        var ids = nodeIds.Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
        {
            return [];
        }
        using var command = _connection.CreateCommand();
        var nodeParameters = ids.Select((_, index) => $"$node{index}").ToArray();
        command.CommandText = """
            WITH RECURSIVE candidate_sources AS (
              SELECT m.node_id,d.sha256,d.location_id,l.display_name,d.relative_path,l.game_root
              FROM logical_location_path_membership m
              JOIN installation_inventory d ON d.location_id=m.location_id AND d.relative_path=m.relative_path
                AND d.exists_on_disk=1
              JOIN locations l ON l.id=d.location_id AND l.enabled=1 AND l.table_fingerprint IS NOT NULL
              WHERE m.node_id IN (
            """ + string.Join(',', nodeParameters) + """
              ) AND d.sha256 IS NOT NULL
              GROUP BY m.node_id,d.sha256,d.location_id
            ), requested_routing_sources(location_id,relative_path) AS (
              SELECT DISTINCT location_id,relative_path FROM candidate_sources
            )
            """ + RoutingContextCtes + """
            SELECT s.node_id,s.sha256,s.location_id,s.display_name,s.relative_path,s.game_root,
                   COALESCE(c.is_world_area,0),COALESCE(c.is_furniture,0),
                   n.kind,n.label,p.kind,p.label
            FROM candidate_sources s
            LEFT JOIN routing_contexts c
              ON c.location_id=s.location_id AND c.relative_path=s.relative_path
            LEFT JOIN logical_nodes n ON n.id=s.node_id
            LEFT JOIN logical_nodes p ON p.id=n.parent_id
            ORDER BY s.node_id,s.sha256;
            """;
        for (var index = 0; index < ids.Length; index++)
        {
            command.Parameters.AddWithValue(nodeParameters[index], ids[index]);
        }
        using var reader = command.ExecuteReader();
        var candidates = new List<(string NodeId, string Hash, RepresentativeSource Source)>();
        while (reader.Read())
        {
            candidates.Add((
                reader.GetString(0),
                reader.GetString(1),
                new RepresentativeSource(
                    reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    Path.Combine(reader.GetString(5), reader.GetString(4).Replace('/', Path.DirectorySeparatorChar)),
                    reader.GetBoolean(6), reader.GetBoolean(7))
                {
                    SampleCategory = SampleCategoryLabel(
                        reader.IsDBNull(8) ? null : reader.GetString(8),
                        reader.IsDBNull(9) ? null : reader.GetString(9),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        reader.IsDBNull(11) ? null : reader.GetString(11)),
                }));
        }
        if (candidates.Count == 0)
        {
            return [];
        }

        // Build one coherent comparison from the enabled installation with the broadest coverage.
        // Hash ordering is stable but avoids repeatedly selecting a run of adjacent, near-identical
        // model DATs. Round-robin across logical nodes keeps mixed sections represented.
        var locationId = candidates
            .GroupBy(candidate => candidate.Source.LocationId, StringComparer.Ordinal)
            .OrderByDescending(group => group.Select(candidate => candidate.Hash).Distinct(StringComparer.Ordinal).Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .First().Key;
        var groups = candidates
            .Where(candidate => candidate.Source.LocationId.Equals(locationId, StringComparison.Ordinal))
            .GroupBy(candidate => candidate.NodeId, StringComparer.Ordinal)
            .OrderBy(group => Array.IndexOf(ids, group.Key))
            .Select(group => group
                .GroupBy(candidate => candidate.Hash, StringComparer.Ordinal)
                .Select(hashGroup => hashGroup.First())
                .OrderBy(candidate => candidate.Hash, StringComparer.Ordinal)
                .ToArray())
            .Where(group => group.Length > 0)
            .ToArray();
        var selected = new List<RepresentativeSource>(limit);
        var seenHashes = new HashSet<string>(StringComparer.Ordinal);
        for (var position = 0; selected.Count < limit; position++)
        {
            var advanced = false;
            foreach (var group in groups)
            {
                if (position >= group.Length)
                {
                    continue;
                }
                advanced = true;
                if (seenHashes.Add(group[position].Hash))
                {
                    selected.Add(group[position].Source);
                    if (selected.Count == limit)
                    {
                        break;
                    }
                }
            }
            if (!advanced)
            {
                break;
            }
        }
        return selected;
    }

    /// <summary>
    /// Names a comparison sample after the Select-page group it came from. A group directly under a
    /// category reads on its own ("Hume", "Range equipment appearances"); a nested group also names
    /// its parent ("Hume · Base character", "Republic of Bastok · Metalworks").
    /// </summary>
    public static string SampleCategoryLabel(
        string? nodeKind,
        string? nodeLabel,
        string? parentKind,
        string? parentLabel)
    {
        if (string.IsNullOrWhiteSpace(nodeLabel))
        {
            return string.Empty;
        }
        if (nodeKind?.StartsWith("unclassified", StringComparison.Ordinal) == true)
        {
            return "Unclassified";
        }
        return string.IsNullOrWhiteSpace(parentLabel) || parentKind is null or "family"
            ? nodeLabel
            : $"{parentLabel} · {nodeLabel}";
    }

    public IReadOnlyList<PackViewCandidate> ImportedPackCandidates()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.location_id,d.relative_path,v.object_sha256
            FROM installation_inventory d
            JOIN locations l ON l.id=d.location_id AND l.enabled=1 AND l.table_fingerprint IS NOT NULL
            JOIN preferred_built_variants p ON p.source_dat_sha256=d.sha256
            JOIN built_dat_variants v ON v.variant_key=p.variant_key
            JOIN active_built_recipes b ON b.source_dat_sha256=d.sha256 AND b.variant_key=p.variant_key
            WHERE NOT EXISTS(SELECT 1 FROM logical_location_path_membership any_m
                             WHERE any_m.location_id=d.location_id AND any_m.relative_path=d.relative_path)
               OR EXISTS(SELECT 1 FROM logical_location_path_membership normal_m
                         WHERE normal_m.location_id=d.location_id AND normal_m.relative_path=d.relative_path
                           AND normal_m.policy_mode='default')
               OR b.policy_mode='other'
            ORDER BY d.location_id,d.relative_path COLLATE NOCASE;
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<PackViewCandidate>();
        while (reader.Read())
        {
            rows.Add(new PackViewCandidate(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        return rows;
    }

    public IReadOnlyList<PackViewCandidate> ImportedPackCandidates(string locationId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.location_id,d.relative_path,v.object_sha256
            FROM installation_inventory d
            JOIN locations l ON l.id=d.location_id AND l.table_fingerprint IS NOT NULL
            JOIN preferred_built_variants p ON p.source_dat_sha256=d.sha256
            JOIN built_dat_variants v ON v.variant_key=p.variant_key
            JOIN active_built_recipes b ON b.source_dat_sha256=d.sha256 AND b.variant_key=p.variant_key
            WHERE d.location_id=$location
              AND (NOT EXISTS(SELECT 1 FROM logical_location_path_membership any_m
                              WHERE any_m.location_id=d.location_id AND any_m.relative_path=d.relative_path)
                   OR EXISTS(SELECT 1 FROM logical_location_path_membership normal_m
                             WHERE normal_m.location_id=d.location_id AND normal_m.relative_path=d.relative_path
                               AND normal_m.policy_mode='default')
                   OR b.policy_mode='other')
            ORDER BY d.relative_path COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$location", locationId);
        using var reader = command.ExecuteReader();
        var rows = new List<PackViewCandidate>();
        while (reader.Read())
        {
            rows.Add(new PackViewCandidate(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        return rows;
    }

    public IReadOnlyDictionary<string, int> CompatibleSavedTextureCounts()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.location_id,COUNT(DISTINCT d.relative_path)
            FROM locations l
            JOIN installation_inventory d ON d.location_id=l.id
            JOIN preferred_built_variants p ON p.source_dat_sha256=d.sha256
            JOIN built_dat_variants v ON v.variant_key=p.variant_key
            JOIN active_built_recipes b ON b.source_dat_sha256=d.sha256 AND b.variant_key=p.variant_key
            WHERE l.table_fingerprint IS NOT NULL AND
              (NOT EXISTS(SELECT 1 FROM logical_location_path_membership any_m
                             WHERE any_m.location_id=d.location_id AND any_m.relative_path=d.relative_path)
               OR EXISTS(SELECT 1 FROM logical_location_path_membership normal_m
                         WHERE normal_m.location_id=d.location_id AND normal_m.relative_path=d.relative_path
                           AND normal_m.policy_mode='default')
               OR b.policy_mode='other')
            GROUP BY d.location_id;
            """;
        using var reader = command.ExecuteReader();
        var rows = new Dictionary<string, int>(StringComparer.Ordinal);
        while (reader.Read())
        {
            rows[reader.GetString(0)] = reader.GetInt32(1);
        }
        return rows;
    }

    public IReadOnlyDictionary<string, LogicalNodeProgress> LogicalNodeProgressById()
    {
        return CompatibleNodeProgress();
    }

    public EnhancementQueueSummary QueueSelectedEnhancements()
    {
        return QueueCompatibleSelection();
    }

    public EnhancementQueueSummary QueueSelectedEnhancements(EnhancementCompatibilitySession session)
    {
        return QueueCompatibleSelection(session);
    }

    /// <summary>
    /// Reports the same counts as <see cref="EnhancementQueueStatus"/> without writing anything.
    /// Remaining work is derived from the live selection instead of the stored queue, so ordinary
    /// screen refreshes never rebuild the queue table.
    /// </summary>
    public EnhancementQueueSummary EnhancementQueuePreview()
    {
        return SelectionSummary().SelectedPathCount == 0 ? PendingEnhancementQueue() : CompatibleSelectionPreview();
    }

    /// <summary>
    /// Reads the durable queue independently of the current Choose-page selection. This is the
    /// recovery source after the app or process closes between enhancement batches.
    /// </summary>
    public EnhancementQueueSummary PendingEnhancementQueue()
    {
        var recipe = ActiveRecipe;
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*),
              SUM(CASE WHEN state='queued' THEN 1 ELSE 0 END),
              SUM(CASE WHEN state='failed' THEN 1 ELSE 0 END)
            FROM enhancement_queue
            WHERE recipe_id=$recipe AND state IN ('queued','failed');
            """;
        command.Parameters.AddWithValue("$recipe", recipe);
        using var reader = command.ExecuteReader();
        reader.Read();
        return new EnhancementQueueSummary(
            recipe,
            reader.GetInt32(0),
            0,
            reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
            0,
            reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
            0);
    }

    public bool SelectionMatchesPendingEnhancementQueue()
    {
        return CompatibleSelectionMatchesPending();
    }

    public bool SelectionMatchesPendingEnhancementQueue(EnhancementCompatibilitySession session)
    {
        return CompatibleSelectionMatchesPending(session);
    }

    public EnhancementQueueSummary ResumePendingEnhancements()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            DELETE FROM enhancement_queue
            WHERE recipe_id=$recipe AND state='complete';
            UPDATE enhancement_queue
            SET state='queued',updated_at_utc=$updated
            WHERE recipe_id=$recipe AND state='failed';
            """;
        command.Parameters.AddWithValue("$recipe", ActiveRecipe);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        ExecuteSerializedWrite(command.ExecuteNonQuery);
        return PendingEnhancementQueue();
    }

    public int DiscardPendingEnhancements()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "DELETE FROM enhancement_queue WHERE recipe_id=$recipe;";
        command.Parameters.AddWithValue("$recipe", ActiveRecipe);
        return ExecuteSerializedWrite(command.ExecuteNonQuery);
    }

    public EnhancementFailureDetail? LatestEnhancementFailure()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            WITH selected_sources AS (
              SELECT DISTINCT d.sha256 AS sha FROM logical_location_path_membership m
              JOIN selections s ON s.node_id=m.node_id AND s.selected=1
              JOIN installation_inventory d ON d.location_id=m.location_id AND d.relative_path=m.relative_path
                AND d.sha256 IS NOT NULL
              JOIN locations l ON l.id=d.location_id AND l.enabled=1 AND l.table_fingerprint IS NOT NULL
            )
            SELECT q.relative_path,q.error
            FROM enhancement_queue q
            WHERE q.recipe_id=$recipe AND q.state='failed'
              AND (NOT EXISTS(SELECT 1 FROM selected_sources)
                   OR q.source_dat_sha256 IN(SELECT sha FROM selected_sources))
            ORDER BY q.updated_at_utc DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$recipe", ActiveRecipe);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new EnhancementFailureDetail(
                reader.GetString(0),
                reader.IsDBNull(1) ? "The restoration step did not complete." : reader.GetString(1))
            : null;
    }

    public EnhancementQueueSummary EnhancementQueueStatus()
    {
        return EnhancementQueueStatus(null);
    }

    public EnhancementQueueSummary EnhancementQueueStatus(EnhancementCompatibilitySession? session)
    {
        var recipe = ActiveRecipe;
        var preview = CompatibleSelectionPreview(session);
        using var command = _connection.CreateCommand();
        command.CommandText = """
            WITH selected_sources AS (
              SELECT d.sha256,
                CASE WHEN MAX(CASE WHEN m.policy_mode='other' THEN 1 ELSE 0 END)=1
                     THEN 'other' ELSE 'default' END AS requested_policy
              FROM logical_location_path_membership m
              JOIN selections s ON s.node_id=m.node_id AND s.selected=1
              JOIN installation_inventory d ON d.location_id=m.location_id AND d.relative_path=m.relative_path
                AND d.sha256 IS NOT NULL
              JOIN locations l ON l.id=d.location_id AND l.enabled=1 AND l.table_fingerprint IS NOT NULL
              GROUP BY d.sha256
            )
            SELECT
              (SELECT COUNT(*) FROM selected_sources),
              0,
              (SELECT COUNT(*) FROM enhancement_queue WHERE recipe_id=$recipe AND state='queued'),
              (SELECT COUNT(*) FROM enhancement_queue WHERE recipe_id=$recipe AND state='complete'),
              (SELECT COUNT(*) FROM enhancement_queue WHERE recipe_id=$recipe AND state='failed');
            """;
        command.Parameters.AddWithValue("$recipe", recipe);
        using var reader = command.ExecuteReader();
        reader.Read();
        return new EnhancementQueueSummary(
            recipe, preview.SelectedSourceCount, preview.ReusableSourceCount, reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4),
            preview.ActivationRequiredSourceCount);
    }

    /// <summary>The next DATs to enhance. One that failed before keeps its error when resumed: those come last and
    /// alone, so a DAT that crashes the worker takes no others with it.</summary>
    public IReadOnlyList<EnhancementQueueItem> NextEnhancementBatch(int limit = 16)
    {
        if (limit is < 1 or > 256)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Use an enhancement batch of 1 to 256 DATs.");
        }
        using var command = _connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE queued AS (
              SELECT * FROM enhancement_queue
              WHERE recipe_id=$recipe AND state='queued'
              ORDER BY error IS NOT NULL,location_id,relative_path COLLATE NOCASE LIMIT $limit
            ), requested_routing_sources(location_id,relative_path) AS (
              SELECT location_id,relative_path FROM queued
            )
            """ + RoutingContextCtes + """
            SELECT q.source_dat_sha256,q.recipe_id,q.relative_path,q.location_id,q.source_path,
                   q.policy_mode,q.scan_policy_json,q.scan_policy_sha256,
                   COALESCE(c.is_world_area,0),COALESCE(c.is_furniture,0),q.error IS NOT NULL
            FROM queued q
            LEFT JOIN routing_contexts c ON c.location_id=q.location_id AND c.relative_path=q.relative_path
            ORDER BY q.error IS NOT NULL,q.location_id,q.relative_path COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$recipe", ActiveRecipe);
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var rows = new List<EnhancementQueueItem>();
        while (reader.Read())
        {
            var retry = reader.GetBoolean(10);
            if (retry && rows.Count > 0)
            {
                break;
            }
            EnhancementScanPolicy? policy = null;
            if (!reader.IsDBNull(6))
            {
                var policyJson = reader.GetString(6);
                var expectedSha = reader.IsDBNull(7) ? string.Empty : reader.GetString(7);
                if (!Sha256Text(policyJson).Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The queued Scan policy checksum did not match its stored content.");
                }
                policy = JsonSerializer.Deserialize<EnhancementScanPolicy>(policyJson, WorkflowJson)
                    ?? throw new InvalidDataException("The queued Scan policy was empty.");
            }
            rows.Add(new EnhancementQueueItem(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                policy, EnhancementPolicies.RequireKnown(reader.GetString(5)), reader.GetBoolean(8), reader.GetBoolean(9)));
            if (retry)
            {
                break;
            }
        }
        return rows;
    }

    public EnhancementScanPolicy PersistEnhancementScanPolicy(
        EnhancementQueueItem item,
        string analysisReportPath)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!File.Exists(analysisReportPath))
        {
            throw new FileNotFoundException("The completed Scan report was not found.", analysisReportPath);
        }

        using var document = JsonDocument.Parse(File.ReadAllText(analysisReportPath));
        var root = document.RootElement;
        if (!ReadRequiredBoolean(root, "analysis_succeeded") ||
            !ReadRequiredBoolean(root, "source_hash_matches") ||
            !ReadRequiredString(root, "source_sha256_actual").Equals(
                item.SourceDatSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The Scan policy does not belong to the queued source DAT.");
        }

        var counts = root.GetProperty("counts");
        var recognized = counts.GetProperty("recognized_textures").GetInt32();
        var ignoredOriginalCount = counts.TryGetProperty("ignored_original", out var ignoredOriginalValue)
            ? ignoredOriginalValue.GetInt32()
            : 0;
        if (ignoredOriginalCount < 0)
        {
            throw new InvalidDataException("The Scan policy contained an invalid ignored-original count.");
        }
        var routing = root.GetProperty("policy_routing");
        var selectionPolicy = routing.TryGetProperty("selection_policy", out var selectionPolicyValue)
            ? selectionPolicyValue.GetString() ?? EnhancementPolicies.Default
            : EnhancementPolicies.Default;
        if (!selectionPolicy.Equals(item.PolicyMode, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The Scan policy does not match the queued content treatment.");
        }
        var actionCounts = routing.GetProperty("action_counts");
        var enhanceCount = ReadActionCount(actionCounts, "enhance");
        var keepOriginalCount = ReadActionCount(actionCounts, "keep-original");
        var unsupportedCount = ReadActionCount(actionCounts, "unsupported");
        if (recognized < 1)
        {
            throw new InvalidDataException("The Scan policy did not recognize any textures.");
        }
        if (enhanceCount + keepOriginalCount + unsupportedCount != recognized)
        {
            throw new InvalidDataException("The Scan policy action counts did not cover every recognized texture.");
        }
        if (enhanceCount < 1)
        {
            throw new InvalidDataException("The DAT contains no textures eligible for enhancement.");
        }

        var intents = new List<PendingTextureIntent>(keepOriginalCount + unsupportedCount);
        var categories = root.GetProperty("categories");
        AddKeepOriginalIntents(categories, "protected", "keep-original", intents);
        if (ignoredOriginalCount > 0)
        {
            AddKeepOriginalIntents(categories, "ignored_original", "keep-original", intents);
        }
        AddKeepOriginalIntents(categories, "unsupported_processing", "unsupported", intents);
        if (intents.Count != keepOriginalCount + unsupportedCount ||
            intents.Select(intent => intent.BlockIndex).Distinct().Count() != intents.Count)
        {
            throw new InvalidDataException("The Scan policy did not identify every Keep-original block exactly once.");
        }

        var policy = new EnhancementScanPolicy(
            SchemaVersion: 1,
            SourceDatSha256: item.SourceDatSha256.ToLowerInvariant(),
            ProfileSetId: ReadRequiredString(routing, "profile_set_id"),
            ProfileSetVersion: routing.GetProperty("profile_set_version").GetInt32(),
            ProfileSetSha256: ReadRequiredString(routing, "profile_set_sha256").ToLowerInvariant(),
            RecognizedTextureCount: recognized,
            EnhanceTextureCount: enhanceCount,
            IgnoredOriginalTextureCount: ignoredOriginalCount,
            UnsupportedTextureCount: unsupportedCount,
            SelectionPolicy: EnhancementPolicies.RequireKnown(selectionPolicy),
            KeepOriginalIntents: intents.OrderBy(intent => intent.BlockIndex).ToArray());
        if (string.IsNullOrWhiteSpace(policy.ProfileSetId) || policy.ProfileSetVersion < 1 ||
            policy.ProfileSetSha256.Length != 64)
        {
            throw new InvalidDataException("The Scan policy profile identity was incomplete.");
        }

        var json = JsonSerializer.Serialize(policy, WorkflowJson);
        using var command = _connection.CreateCommand();
        command.CommandText = """
            UPDATE enhancement_queue
            SET scan_policy_json=$policy,scan_policy_sha256=$sha,updated_at_utc=$updated
            WHERE source_dat_sha256=$source AND recipe_id=$recipe;
            """;
        command.Parameters.AddWithValue("$policy", json);
        command.Parameters.AddWithValue("$sha", Sha256Text(json));
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$source", item.SourceDatSha256);
        command.Parameters.AddWithValue("$recipe", item.RecipeId);
        if (ExecuteSerializedWrite(command.ExecuteNonQuery) != 1)
        {
            throw new InvalidOperationException("The completed Scan policy had no matching enhancement queue item.");
        }
        return policy;
    }

    public async Task RegisterBuiltDatAsync(
        EnhancementQueueItem item,
        BuildReport report,
        string reportPath,
        string entryId,
        CancellationToken cancellationToken = default)
    {
        var (key, provenance, output) = await StoreBuildAsync(item, reportPath, entryId, cancellationToken);
        using var writeLease = AcquireSerializedWrite(cancellationToken);
        using var transaction = BeginSerializedWrite(cancellationToken);
        try
        {
            ExecuteInTransaction(transaction, """
                INSERT OR REPLACE INTO built_dat_variants(
                  variant_key,source_dat_sha256,provenance_json,object_sha256,validation_schema)
                VALUES($key,$source,$provenance,$object,1);
                INSERT OR REPLACE INTO preferred_built_variants(source_dat_sha256,variant_key)
                VALUES($source,$key);
                INSERT OR REPLACE INTO active_built_recipes(
                  source_dat_sha256,recipe_id,policy_mode,variant_key)
                VALUES($source,$recipe,$policy,$key);
                DELETE FROM enhancement_queue
                WHERE source_dat_sha256=$source AND recipe_id=$recipe;
                """,
                ("$key", key), ("$source", item.SourceDatSha256), ("$provenance", provenance),
                 ("$object", output), ("$recipe", item.RecipeId),
                ("$policy", EnhancementPolicies.RequireKnown(item.PolicyMode)));
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    /// <summary>Checks a finished build against its report and puts both in the object store. The caller records it.</summary>
    private async Task<(string Key, string Provenance, string OutputSha256)> StoreBuildAsync(
        EnhancementQueueItem item, string reportPath, string entryId, CancellationToken cancellationToken)
    {
        // Bind extraction to the exact retained bytes, not the caller's independently supplied object.
        var reportObject = await PutObjectAsync(reportPath, cancellationToken);
        var reportBytes = await File.ReadAllBytesAsync(reportObject.Path, cancellationToken);
        if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(reportBytes))
                .Equals(reportObject.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The retained build report does not match its object hash.");
        var report = JsonSerializer.Deserialize<BuildReport>(reportBytes, WorkflowJson)
            ?? throw new InvalidDataException("The retained build report is empty.");
        if (QueueBuildValidationFailure(item, report) is { } validationFailure)
        {
            throw new InvalidDataException(
                $"Exact validation failed for {item.RelativePath}: {validationFailure}");
        }
        var outputObject = await PutObjectAsync(report.OutputDat, report.OutputSha256, cancellationToken);
        if (outputObject.Object.Sha256 != report.OutputSha256 ||
            outputObject.Object.ByteCount != report.OutputBytes ||
            outputObject.Verification.ByteCount != report.OutputBytes)
            throw new InvalidDataException("The retained output does not match the validated build report.");
        var provenance = JsonSerializer.Serialize(new
        {
            source = "cumulative-enhance",
            entryId,
            sourceDatSha256 = item.SourceDatSha256,
            outputSha256 = outputObject.Object.Sha256,
            reportSha256 = reportObject.Sha256,
            recipeId = item.RecipeId,
            restorationRecipe = report.RestorationRecipe,
            alphaRecipe = report.AlphaRecipe,
            modelRecipeId = report.ModelRecipeId ?? EnhanceRecipes.DefaultIdentity,
            policyMode = EnhancementPolicies.RequireKnown(item.PolicyMode),
            policyProfileSha256 = item.ScanPolicy?.ProfileSetSha256,
            compatibilityEvidence = VariantCompatibilityEvidence.FromReport(report, reportObject.Sha256),
        }, WorkflowJson);
        return (Sha256Text(provenance), provenance, outputObject.Object.Sha256);
    }

    public void MarkEnhancementFailed(EnhancementQueueItem item, string error)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            UPDATE enhancement_queue SET state='failed',error=$error,updated_at_utc=$updated
            WHERE source_dat_sha256=$source AND recipe_id=$recipe AND state<>'complete';
            """;
        command.Parameters.AddWithValue("$error", error);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$source", item.SourceDatSha256);
        command.Parameters.AddWithValue("$recipe", item.RecipeId);
        ExecuteSerializedWrite(command.ExecuteNonQuery);
    }

    public async Task<PackViewMaterializationReport> MaterializePackViewsAsync(
        IReadOnlyList<PackViewCandidate> candidates,
        IProgress<LibraryProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var enabled = Locations().Where(item => item.Enabled).ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (enabled.Count == 0)
        {
            throw new InvalidOperationException("Register at least one enabled game location first.");
        }
        if (candidates.Any(item => !enabled.ContainsKey(item.LocationId)))
        {
            throw new InvalidDataException("Pack candidates include an unknown or disabled game location.");
        }

        var membership = BuildPackMembership(candidates, enabled);
        return await MaterializePackMembershipAsync(
            membership,
            Path.Combine(ViewRoot, "generations"),
            Path.Combine(ViewRoot, "current.json"),
            progress,
            cancellationToken);
    }

    public async Task<PackViewMaterializationReport> MaterializeLocationPackViewAsync(
        string locationId,
        IReadOnlyList<PackViewCandidate> candidates,
        IProgress<LibraryProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var location = Locations().SingleOrDefault(item => item.Id == locationId) ??
            throw new KeyNotFoundException($"Unknown game location: {locationId}");
        if (!location.Enabled)
        {
            throw new InvalidOperationException("Enable this game location before applying saved textures.");
        }
        if (candidates.Any(item => !item.LocationId.Equals(locationId, StringComparison.Ordinal)))
        {
            throw new InvalidDataException("A game-specific pack contained textures for another installation.");
        }

        var membership = BuildLocationPackMembership(candidates, location);
        var generationsRoot = Path.Combine(ViewRoot, "generations", locationId);
        return await MaterializePackMembershipAsync(
            membership,
            generationsRoot,
            Path.Combine(ViewRoot, "locations", locationId, "current.json"),
            progress,
            cancellationToken);
    }

    /// <summary>
    /// Removes this installation's superseded pack generations after XIPivot has successfully attached
    /// to <paramref name="attachedGenerationRoot"/>. The attached generation and the most recent
    /// previous generation are retained so a later attachment can still roll back safely, unless saved
    /// textures of that previous one were deleted since: its links would keep their disk space in use.
    /// </summary>
    public void PruneSupersededLocationGenerations(string locationId, string attachedGenerationRoot)
    {
        _ = Locations().SingleOrDefault(item => item.Id == locationId) ??
            throw new KeyNotFoundException($"Unknown game location: {locationId}");
        var generationsRoot = Path.GetFullPath(Path.Combine(ViewRoot, "generations", locationId));
        var attachedRoot = Path.GetFullPath(attachedGenerationRoot);
        if (!Path.GetDirectoryName(attachedRoot)!.Equals(
                generationsRoot, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(attachedRoot))
        {
            throw new InvalidDataException("The attached pack generation is outside this installation's managed view.");
        }
        if (!Directory.Exists(generationsRoot))
        {
            return;
        }
        var attachedGenerationId = Path.GetFileName(attachedRoot);
        try
        {
            var candidates = new DirectoryInfo(generationsRoot).GetDirectories()
                .Where(item => !item.Name.Equals(attachedGenerationId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            // An abandoned staging directory is a failed build that never promoted. Give a build that
            // may still be running a wide berth before reclaiming one.
            var stale = DateTime.UtcNow - TimeSpan.FromHours(6);
            foreach (var staging in candidates.Where(item =>
                         item.Name.StartsWith('.') && item.Name.EndsWith(".staging", StringComparison.OrdinalIgnoreCase)))
            {
                if (staging.CreationTimeUtc < stale)
                {
                    TryDeleteDirectory(staging);
                }
            }
            var superseded = candidates
                .Where(item => !item.Name.StartsWith('.'))
                .OrderByDescending(item => item.CreationTimeUtc)
                .Where((item, index) => index > 0 || HasDeletedTextures(item))
                .ToArray();
            foreach (var directory in superseded)
            {
                TryDeleteDirectory(directory);
            }
            ForgetDeletedGenerations();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Reclaiming old generations is housekeeping. The verified attached generation stays live.
        }
    }

    /// <summary>Whether saved textures of this pack generation were deleted: deleting one drops its membership rows,
    /// so fewer are left than the generation was made with.</summary>
    private bool HasDeletedTextures(DirectoryInfo generation)
    {
        try
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(generation.FullName, "manifest.json")));
            var made = manifest.RootElement.GetProperty("sharedPathCount").GetInt32() +
                       manifest.RootElement.GetProperty("deltaPathCount").GetInt32();
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM pack_membership WHERE generation_id=$id;";
            command.Parameters.AddWithValue("$id", generation.Name);
            return (long)command.ExecuteScalar()! < made;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                                          KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return false;   // (kept, as before)
        }
    }

    /// <summary>Drops the database rows of every pack generation whose folder is gone.</summary>
    private void ForgetDeletedGenerations()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in new DirectoryInfo(Path.Combine(ViewRoot, "generations")).GetDirectories())
        {
            existing.Add(directory.Name);
            existing.UnionWith(directory.GetDirectories().Select(child => child.Name));
        }
        var gone = new List<string>();
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM pack_generations;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!existing.Contains(reader.GetString(0))) gone.Add(reader.GetString(0));
            }
        }
        foreach (var id in gone)
        {
            using var lease = AcquireSerializedWrite();
            using var transaction = BeginSerializedWrite();
            ExecuteInTransaction(transaction, """
                DELETE FROM pack_membership WHERE generation_id=$id;
                DELETE FROM pack_generations WHERE id=$id;
                """, ("$id", id));
            transaction.Commit();
        }
    }

    /// <summary>
    /// Renames a directory in place, retrying while another process still has an open handle to
    /// a child. This is common on Windows immediately after creating thousands of hardlinks:
    /// Defender, Search Indexer, or a backup agent will hold each new file briefly.
    /// </summary>
    private static void MoveDirectoryWithRetry(
        string source,
        string destination,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        var delay = TimeSpan.FromMilliseconds(100);
        while (true)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception error) when (
                (error is IOException || error is UnauthorizedAccessException) &&
                DateTime.UtcNow < deadline)
            {
                cancellationToken.WaitHandle.WaitOne(delay);
                cancellationToken.ThrowIfCancellationRequested();
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 2000));
            }
        }
    }

    /// <summary>
    /// Runs parallel work but surfaces the original failure. Callers distinguish a corrupt library
    /// object from an attachment problem by exception type, so the aggregate wrapper is unwrapped.
    /// </summary>
    private static void RunParallel(Action work)
    {
        try
        {
            work();
        }
        catch (AggregateException error) when (error.InnerExceptions.Count > 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(error.InnerExceptions[0]).Throw();
            throw;
        }
    }

    private static void TryDeleteDirectory(DirectoryInfo directory)
    {
        try
        {
            directory.Delete(recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A generation still being read stays put and is reclaimed on a later build.
        }
    }

    private async Task<PackViewMaterializationReport> MaterializePackMembershipAsync(
        IReadOnlyList<PackMembershipRow> membership,
        string generationsRoot,
        string pointerPath,
        IProgress<LibraryProgress>? progress,
        CancellationToken cancellationToken)
    {
        var generationId = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(generationsRoot);
        var stagingRoot = Path.Combine(generationsRoot, $".{generationId}.staging");
        var finalRoot = Path.Combine(generationsRoot, generationId);
        Directory.CreateDirectory(stagingRoot);
        var hardLinks = 0;
        var copies = 0;
        try
        {
            var damaged = DamagedLibraryObjects(membership, progress, cancellationToken);
            if (damaged.Count > 0)
            {
                membership = membership.Where(row => !damaged.Contains(row.ObjectSha256)).ToArray();
                if (membership.Count == 0)
                {
                    throw new InvalidDataException(
                        "None of the saved textures for this pack could be read. Enhance them again to remake them.");
                }
            }

            // Every destination directory is created once up front rather than once per row.
            foreach (var directory in membership
                         .Select(row => Path.GetDirectoryName(SafeViewDestination(stagingRoot, row.ViewName, row.RelativePath))!)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(directory);
            }

            var linked = 0;
            var copied = 0;
            var done = 0;
            RunParallel(() => Parallel.For(0, membership.Count,
                new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8),
                },
                index =>
                {
                    var row = membership[index];
                    var source = ObjectPath(row.ObjectSha256);
                    var destination = SafeViewDestination(stagingRoot, row.ViewName, row.RelativePath);
                    if (TryCreateHardLink(destination, source))
                    {
                        Interlocked.Increment(ref linked);
                    }
                    else
                    {
                        // A copy is a fresh byte stream rather than another name for a verified
                        // object, so it is the one case that still earns a read-back check.
                        File.Copy(source, destination, overwrite: false);
                        if (!FileHash.Sha256(destination).Equals(row.ObjectSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new IOException($"Pack-view verification failed for {row.RelativePath}.");
                        }
                        Interlocked.Increment(ref copied);
                    }
                    var completed = Interlocked.Increment(ref done);
                    if (completed % 250 == 0 || completed == membership.Count)
                    {
                        progress?.Report(new LibraryProgress(
                            "pack-view", completed, membership.Count,
                            $"Materialized {completed:N0} of {membership.Count:N0} DAT views."));
                    }
                }));
            hardLinks = linked;
            copies = copied;

            AtomicJsonFile.Write(Path.Combine(stagingRoot, "manifest.json"), new
            {
                schemaVersion = 1,
                generationId,
                createdAtUtc = DateTimeOffset.UtcNow,
                sharedPathCount = membership.Count(item => item.LocationId is null),
                deltaPathCount = membership.Count(item => item.LocationId is not null),
                views = membership.GroupBy(item => item.ViewName).Select(group => new
                {
                    name = group.Key,
                    locationId = group.First().LocationId,
                    pathCount = group.Count(),
                }).ToArray(),
            }, WorkflowJson);
            cancellationToken.ThrowIfCancellationRequested();
            // Windows Defender briefly opens handles on newly-linked files, and a directory rename
            // fails with "access denied" while any of them is still open. Wait a short window and
            // retry rather than throwing away the whole staged pack.
            MoveDirectoryWithRetry(stagingRoot, finalRoot, cancellationToken);

            var promotedAt = DateTimeOffset.UtcNow;
            using (var writeLease = AcquireSerializedWrite(cancellationToken))
            using (var transaction = BeginSerializedWrite(cancellationToken))
            {
                ExecuteInTransaction(transaction, """
                    INSERT INTO pack_generations(id,status,created_at_utc,promoted_at_utc)
                    VALUES($id,'complete',$created,$promoted);
                    """,
                    ("$id", generationId), ("$created", promotedAt.ToString("O")),
                    ("$promoted", promotedAt.ToString("O")));
                foreach (var row in membership)
                {
                    ExecuteInTransaction(transaction, """
                        INSERT INTO pack_membership(
                          generation_id,view_name,location_id,relative_path,object_sha256)
                        VALUES($generation,$view,$location,$path,$object);
                        """,
                        ("$generation", generationId), ("$view", row.ViewName),
                        ("$location", row.LocationId is null ? DBNull.Value : row.LocationId),
                        ("$path", row.RelativePath), ("$object", row.ObjectSha256));
                }
                transaction.Commit();
            }

            Directory.CreateDirectory(Path.GetDirectoryName(pointerPath)!);
            AtomicJsonFile.Write(pointerPath, new
            {
                schemaVersion = 1,
                generationId,
                generationRoot = finalRoot,
                promotedAtUtc = promotedAt,
            }, WorkflowJson);
            return new PackViewMaterializationReport(
                generationId, finalRoot,
                membership.Count(item => item.LocationId is null),
                membership.Count(item => item.LocationId is not null),
                hardLinks, copies, promotedAt, damaged.Count);
        }
        catch
        {
            // Best-effort cleanup. If it fails (same Defender/indexer handles that likely caused
            // the outer error), a later prune reclaims the staging directory when it ages out —
            // the important thing is that the caller sees the ORIGINAL exception, not this one.
            if (Directory.Exists(stagingRoot))
            {
                try
                {
                    Directory.Delete(stagingRoot, recursive: true);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                }
            }
            throw;
        }
    }

    /// <summary>
    /// The library objects this pack needs that are missing or damaged. The pack leaves them out, and their DATs
    /// count as unfinished, so Enhance makes them again.
    /// <para>
    /// Objects are content-addressed and written by <see cref="PutObjectAsync"/>, which already hashes
    /// the copy before publishing it. An object that is still the same size and modification time as
    /// when it was verified cannot have changed under us, so it is not read again. Anything new,
    /// resized, or re-stamped is hashed in full before it is allowed into a pack.
    /// </para>
    /// </summary>
    private HashSet<string> DamagedLibraryObjects(
        IReadOnlyList<PackMembershipRow> membership,
        IProgress<LibraryProgress>? progress,
        CancellationToken cancellationToken)
    {
        var required = membership
            .Select(row => row.ObjectSha256)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var known = ReadVerifiedObjects();
        var pending = new List<string>();
        var damaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sha in required)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(ObjectPath(sha));
            if (!info.Exists)
            {
                damaged.Add(sha);
                continue;
            }
            if (!known.TryGetValue(sha, out var stamp) ||
                stamp.Bytes != info.Length ||
                stamp.Mtime != info.LastWriteTimeUtc.Ticks)
            {
                pending.Add(sha);
            }
        }
        if (pending.Count == 0)
        {
            return damaged;
        }

        progress?.Report(new LibraryProgress(
            "verify-objects", 0, pending.Count,
            $"Checking {pending.Count:N0} new saved texture{(pending.Count == 1 ? string.Empty : "s")}."));
        var verified = new System.Collections.Concurrent.ConcurrentBag<(string Sha, long Bytes, long Mtime)>();
        var checkedCount = 0;
        RunParallel(() => Parallel.ForEach(pending,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8),
            },
            sha =>
            {
                if (IntactObject(sha, known) is { } stamp)
                {
                    verified.Add((sha, stamp.Bytes, stamp.Mtime));
                }
                var done = Interlocked.Increment(ref checkedCount);
                if (done % 50 == 0 || done == pending.Count)
                {
                    progress?.Report(new LibraryProgress(
                        "verify-objects", done, pending.Count,
                        $"Checked {done:N0} of {pending.Count:N0} new saved textures."));
                }
            }));
        RecordVerifiedObjects(verified);
        damaged.UnionWith(pending.Except(verified.Select(item => item.Sha), StringComparer.OrdinalIgnoreCase));
        return damaged;
    }

    /// <summary>The object's file stamp when its content matches its name; null when it is missing, damaged or
    /// unreadable. An unchanged stamp from an earlier check is trusted.</summary>
    private (long Bytes, long Mtime)? IntactObject(
        string sha, IReadOnlyDictionary<string, (long Bytes, long Mtime)> known)
    {
        var path = ObjectPath(sha);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }
            var stamp = (info.Length, info.LastWriteTimeUtc.Ticks);
            return (known.TryGetValue(sha, out var verified) && verified == stamp) ||
                   FileHash.Sha256(path).Equals(sha, StringComparison.OrdinalIgnoreCase)
                ? stamp
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private Dictionary<string, (long Bytes, long Mtime)> ReadVerifiedObjects()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT object_sha256,byte_count,mtime_utc_ticks FROM verified_objects;";
        using var reader = command.ExecuteReader();
        var rows = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            rows[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
        }
        return rows;
    }

    private void RecordVerifiedObjects(IEnumerable<(string Sha, long Bytes, long Mtime)> verified)
    {
        using var writeLease = AcquireSerializedWrite();
        using var transaction = BeginSerializedWrite();
        try
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO verified_objects(object_sha256,byte_count,mtime_utc_ticks,verified_at_utc)
                VALUES($sha,$bytes,$mtime,$verified)
                ON CONFLICT(object_sha256) DO UPDATE SET
                  byte_count=excluded.byte_count,mtime_utc_ticks=excluded.mtime_utc_ticks,
                  verified_at_utc=excluded.verified_at_utc;
                """;
            foreach (var name in new[] { "$sha", "$bytes", "$mtime", "$verified" })
            {
                command.Parameters.Add(new Microsoft.Data.Sqlite.SqliteParameter(name, null));
            }
            var now = DateTimeOffset.UtcNow.ToString("O");
            foreach (var (sha, bytes, mtime) in verified)
            {
                command.Parameters["$sha"].Value = sha;
                command.Parameters["$bytes"].Value = bytes;
                command.Parameters["$mtime"].Value = mtime;
                command.Parameters["$verified"].Value = now;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    /// <summary>
    /// Forgets every cached object verification so the next pack build re-reads each object in full.
    /// </summary>
    public void ForgetObjectVerifications()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "DELETE FROM verified_objects;";
        ExecuteSerializedWrite(command.ExecuteNonQuery);
        SavedVariantCompatibility.ForgetVerificationMemory(ObjectRoot);
    }

    /// <summary>
    /// Re-reads every object referenced by saved texture or pack records and confirms that its bytes
    /// still match its content-addressed filename. This is an explicit maintenance operation; normal
    /// pack preparation continues to use the fast size-and-timestamp verification cache.
    /// </summary>
    public async Task<LibraryObjectVerificationSummary> DeepVerifyLibraryObjectsAsync(
        IProgress<LibraryProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.UtcNow;
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT object_sha256 FROM enhanced_objects
            UNION SELECT object_sha256 FROM built_dat_variants
            UNION SELECT object_sha256 FROM pack_membership
            ORDER BY object_sha256;
            """;
        using var reader = command.ExecuteReader();
        var required = new List<string>();
        while (reader.Read())
        {
            required.Add(reader.GetString(0));
        }
        reader.Close();

        // If this run fails, leave the fast verification cache empty. The next ordinary pack build
        // will then re-check every object it needs instead of trusting an older stamp.
        ForgetObjectVerifications();
        if (required.Count == 0)
        {
            return new LibraryObjectVerificationSummary(0, 0, DateTimeOffset.UtcNow - started);
        }

        progress?.Report(new LibraryProgress(
            "deep-verify", 0, required.Count,
            $"Deep-checking {required.Count:N0} saved objects."));
        var verified = new System.Collections.Concurrent.ConcurrentBag<(string Sha, long Bytes, long Mtime)>();
        var damaged = new System.Collections.Concurrent.ConcurrentBag<string>();
        var completed = 0;
        long byteCount = 0;
        await Task.Run(() => RunParallel(() => Parallel.ForEach(required,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8),
            },
            sha =>
            {
                var path = ObjectPath(sha);
                var info = new FileInfo(path);
                bool intact;
                try
                {
                    intact = info.Exists && FileHash.Sha256(path).Equals(sha, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    intact = false;
                }
                if (intact)
                {
                    info.Refresh();
                    verified.Add((sha, info.Length, info.LastWriteTimeUtc.Ticks));
                    Interlocked.Add(ref byteCount, info.Length);
                }
                else
                {
                    damaged.Add(sha);
                }
                var done = Interlocked.Increment(ref completed);
                if (done % 25 == 0 || done == required.Count)
                {
                    progress?.Report(new LibraryProgress(
                        "deep-verify", done, required.Count,
                        $"Deep-checked {done:N0} of {required.Count:N0} saved objects."));
                }
            })), cancellationToken);
        RecordVerifiedObjects(verified);
        if (!damaged.IsEmpty)
        {
            var names = damaged.SelectMany(SavedObjectNames).Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            const int shown = 20;
            throw new InvalidDataException(
                $"{damaged.Count:N0} of {required.Count:N0} saved textures are missing, damaged, or unreadable. Enhance the " +
                "listed content again using the same Detail and Color settings to repair them.\n\n" +
                string.Join("\n", names.Take(shown)) +
                (names.Length > shown ? $"\n…and {names.Length - shown:N0} more" : ""));
        }
        return new LibraryObjectVerificationSummary(
            required.Count, byteCount, DateTimeOffset.UtcNow - started);
    }

    /// <summary>What a saved object is to the user: the game files it stands in for, with Detail and Color.</summary>
    private IEnumerable<string> SavedObjectNames(string sha)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT i.relative_path, json_extract(b.provenance_json,'$.recipeId')
            FROM built_dat_variants b JOIN installation_inventory i ON i.sha256=b.source_dat_sha256
            WHERE b.object_sha256=$sha
            UNION SELECT relative_path, NULL FROM pack_membership
            WHERE object_sha256=$sha AND NOT EXISTS(SELECT 1 FROM built_dat_variants WHERE object_sha256=$sha);
            """;
        command.Parameters.AddWithValue("$sha", sha);
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.IsDBNull(1)
                ? reader.GetString(0)
                : $"{reader.GetString(0)} ({BuildVariants.FriendlyName(reader.GetString(1))})");
        }
        return names.Count > 0 ? names : [$"Saved file {sha[..12]}"];
    }

    public string? CurrentPackGenerationRoot()
    {
        return ReadPackGenerationRoot(Path.Combine(ViewRoot, "current.json"));
    }

    public string? CurrentPackGenerationRoot(string locationId)
    {
        var locationPointer = Path.Combine(ViewRoot, "locations", locationId, "current.json");
        return ReadPackGenerationRoot(locationPointer) ?? CurrentPackGenerationRoot();
    }

    private string? ReadPackGenerationRoot(string pointer) => ReadPackPointer(pointer)?.Root;

    /// <summary>The generation a pointer names; null when there is none or the pointer is damaged, so the pack is
    /// built again.</summary>
    private (string Id, string Root)? ReadPackPointer(string pointer)
    {
        if (!File.Exists(pointer))
        {
            return null;
        }
        string? id;
        string? root;
        try
        {
            var document = JsonNode.Parse(File.ReadAllText(pointer));
            id = document?["generationId"]?.GetValue<string>();
            root = document?["generationRoot"]?.GetValue<string>();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(root))
        {
            return null;
        }
        // A copied Texture Foundry folder still names the original's pack; use this folder's own copy of it.
        var generations = Path.Combine(ViewRoot, "generations");
        if (!IsPathInside(ManagedJunctionService.FinalPath(root), ManagedJunctionService.FinalPath(generations)))
        {
            var marker = Path.Combine(Path.DirectorySeparatorChar + "views", "generations") + Path.DirectorySeparatorChar;
            root = Path.GetFullPath(root);
            var index = root.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return null;
            }
            root = Path.Combine(generations, root[(index + marker.Length)..]);
        }
        return Directory.Exists(root) ? (id, root) : null;
    }

    public bool CurrentLocationPackMatchesCandidates(
        string locationId,
        IReadOnlyList<PackViewCandidate> candidates)
    {
        if (ReadPackPointer(Path.Combine(ViewRoot, "locations", locationId, "current.json")) is not { } pack)
        {
            return false;
        }
        var location = Locations().SingleOrDefault(item => item.Id == locationId);
        if (location is null || !location.Enabled ||
            candidates.Any(item => !item.LocationId.Equals(locationId, StringComparison.Ordinal)))
        {
            return false;
        }
        return PackHolds(pack.Id, BuildLocationPackMembership(candidates, location));
    }

    public bool CurrentPackMatchesCandidates(IReadOnlyList<PackViewCandidate> candidates)
    {
        if (ReadPackPointer(Path.Combine(ViewRoot, "current.json")) is not { } pack)
        {
            return false;
        }
        var enabled = Locations().Where(item => item.Enabled).ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (enabled.Count == 0 || candidates.Any(item => !enabled.ContainsKey(item.LocationId)))
        {
            return false;
        }
        return PackHolds(pack.Id, BuildPackMembership(candidates, enabled));
    }

    private bool PackHolds(string generationId, IReadOnlyList<PackMembershipRow> desired)
    {
        static string Key(PackMembershipRow row) =>
            $"{row.ViewName}|{row.LocationId}|{row.RelativePath}|{row.ObjectSha256}".ToUpperInvariant();

        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT view_name,location_id,relative_path,object_sha256
            FROM pack_membership WHERE generation_id=$generation;
            """;
        command.Parameters.AddWithValue("$generation", generationId);
        var current = new HashSet<string>(StringComparer.Ordinal);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                current.Add(Key(new PackMembershipRow(
                    reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetString(2), reader.GetString(3))));
            }
        }
        var absent = desired.Where(row => !current.Remove(Key(row))).Select(row => row.ObjectSha256).ToArray();
        if (current.Count > 0)
        {
            return false;
        }
        if (absent.Length == 0)
        {
            return true;
        }
        // Only damaged textures may be absent: building again would leave them out again.
        var known = ReadVerifiedObjects();
        return absent.Distinct(StringComparer.OrdinalIgnoreCase).All(sha => IntactObject(sha, known) is null);
    }

    private static List<PackMembershipRow> BuildPackMembership(
        IReadOnlyList<PackViewCandidate> candidates,
        IReadOnlyDictionary<string, GameLocation> enabled)
    {
        var membership = new List<PackMembershipRow>();
        foreach (var group in candidates.GroupBy(
                     item => DatCatalog.NormalizeRelativePath(item.RelativePath),
                     StringComparer.OrdinalIgnoreCase))
        {
            var rows = group.GroupBy(item => item.LocationId, StringComparer.Ordinal)
                .Select(item => item.Last()).ToArray();
            var shared = rows.Length == enabled.Count &&
                         rows.Select(item => item.ObjectSha256).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
            if (shared)
            {
                membership.Add(new PackMembershipRow("Texture Lab Upscale", null, group.Key, rows[0].ObjectSha256));
            }
            else
            {
                membership.AddRange(rows.Select(row => new PackMembershipRow(
                    $"Texture Lab - {SanitizeViewName(enabled[row.LocationId].DisplayName)}",
                    row.LocationId,
                    group.Key,
                    row.ObjectSha256)));
            }
        }
        return membership;
    }

    private static List<PackMembershipRow> BuildLocationPackMembership(
        IReadOnlyList<PackViewCandidate> candidates,
        GameLocation location)
    {
        var viewName = $"Texture Lab - {SanitizeViewName(location.DisplayName)}";
        return candidates
            .GroupBy(item => DatCatalog.NormalizeRelativePath(item.RelativePath), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .Select(row => new PackMembershipRow(viewName, location.Id,
                DatCatalog.NormalizeRelativePath(row.RelativePath), row.ObjectSha256))
            .OrderBy(row => row.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private sealed record PackMembershipRow(
        string ViewName,
        string? LocationId,
        string RelativePath,
        string ObjectSha256);

    public OfflinePackSafetyReport ValidateCurrentPackOffline()
    {
        var root = CurrentPackGenerationRoot() ??
            throw new InvalidOperationException("Build a pack-view generation before validating it.");
        var generationId = ReadPackPointer(Path.Combine(ViewRoot, "current.json"))!.Value.Id;
        var verifiedViews = 0;
        var verifiedSources = 0;
        var orders = new List<string>();
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = """
                SELECT view_name,relative_path,object_sha256
                FROM pack_membership WHERE generation_id=$generation
                ORDER BY view_name COLLATE NOCASE,relative_path COLLATE NOCASE;
                """;
            command.Parameters.AddWithValue("$generation", generationId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var path = SafeViewDestination(root, reader.GetString(0), reader.GetString(1));
                if (!File.Exists(path) || !FileHash.Sha256(path).Equals(reader.GetString(2), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Pack-view hash verification failed: {reader.GetString(1)}");
                }
                verifiedViews++;
            }
        }
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = """
                SELECT DISTINCT l.game_root,d.relative_path,d.sha256 FROM pack_membership m
                JOIN locations l ON l.enabled=1 AND l.table_fingerprint IS NOT NULL
                JOIN installation_inventory d ON d.location_id=l.id AND d.relative_path=m.relative_path
                WHERE m.generation_id=$generation AND d.sha256 IS NOT NULL;
                """;
            command.Parameters.AddWithValue("$generation", generationId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var sourcePath = Path.Combine(
                    reader.GetString(0), reader.GetString(1).Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(sourcePath) ||
                    !FileHash.Sha256(sourcePath).Equals(reader.GetString(2), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("An official source DAT changed after its active scan.");
                }
                verifiedSources++;
            }
        }
        foreach (var location in Locations().Where(item => item.Enabled))
        {
            orders.Add($"Texture Lab - {SanitizeViewName(location.DisplayName)} → Texture Lab Upscale");
        }
        return new OfflinePackSafetyReport(
            generationId, verifiedViews, verifiedSources, orders,
            OfficialFilesUnchanged: true, ViewHashesValid: true);
    }

    private bool ActiveSourceMatches(string relativePath, string sha256)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
              SELECT 1 FROM installation_inventory d
              JOIN locations l ON l.id=d.location_id AND l.table_fingerprint IS NOT NULL
              WHERE d.relative_path=$path AND d.sha256=$sha AND d.exists_on_disk=1);
            """;
        command.Parameters.AddWithValue("$path", DatCatalog.NormalizeRelativePath(relativePath));
        command.Parameters.AddWithValue("$sha", sha256.ToLowerInvariant());
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    private string ObjectPath(string sha256) => Path.Combine(ObjectRoot, sha256[..2], sha256);

    private static BuildReport? ReadBuildReport(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<BuildReport>(File.ReadAllText(path), WorkflowJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ValidateLegacyBuild(PackEntry entry, BuildReport report)
    {
        if (!report.Status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
            !report.ValidationPassed || !IsRegularFileInside(report.OutputDat, entry.WorkspacePath))
        {
            return false;
        }
        var info = new FileInfo(report.OutputDat);
        return info.Length == report.OutputBytes &&
               !string.IsNullOrWhiteSpace(report.OutputSha256) &&
               FileHash.Sha256(report.OutputDat).Equals(report.OutputSha256, StringComparison.OrdinalIgnoreCase) &&
               report.Validation.UntouchedBlocksByteExact && report.Validation.GateZeroBPassed &&
               report.Validation.AllReplacementsSingleMip;
    }

    private static string? QueueBuildValidationFailure(EnhancementQueueItem item, BuildReport report)
    {
        if (!File.Exists(item.SourcePath))
        {
            return "the queued source DAT is missing";
        }
        var info = new FileInfo(item.SourcePath);
        var currentMtimeNs = info.LastWriteTimeUtc.Ticks * 100L;
        if (report.SourceSize == info.Length && report.SourceMtimeNs == currentMtimeNs)
        {
            // The authoritative Analyze identity is still valid under the cheap stamp check.
        }
        else if (!FileHash.Sha256(item.SourcePath).Equals(item.SourceDatSha256, StringComparison.OrdinalIgnoreCase))
        {
            return "the queued source DAT hash changed";
        }
        if (!report.Status.Equals("completed", StringComparison.OrdinalIgnoreCase))
        {
            return "the build report is not completed";
        }
        if (!report.ValidationPassed)
        {
            return "the build report did not pass its required validations";
        }
        if (!report.RestorationRecipe.Equals(
                ProcessReport.RefinedFourXRecipe,
                StringComparison.OrdinalIgnoreCase))
        {
            return "the build report uses an older restoration recipe";
        }
        if (report.AlphaRecipe != BuildReport.CurrentAlphaRecipe)
        {
            return "the build report uses an older transparency recipe";
        }
        if (!File.Exists(report.OutputDat))
        {
            return "the rebuilt DAT is missing";
        }
        if (!BuildVariants.IsKnown(item.RecipeId))
        {
            return "the queued appearance recipe is unknown";
        }
        if (!EnhancementPolicies.IsKnown(item.PolicyMode))
        {
            return "the queued content policy is unknown";
        }
        if (item.ScanPolicy is null)
        {
            return "the saved Scan safety policy was not retained in the active batch";
        }
        if (!item.ScanPolicy.SelectionPolicy.Equals(item.PolicyMode, StringComparison.OrdinalIgnoreCase))
        {
            return "the saved Scan safety policy does not match the queued content policy";
        }
        if (report.PolicyMode != item.PolicyMode ||
            report.PolicyProfileSha256 != item.ScanPolicy.ProfileSetSha256)
            return "the retained build policy does not match the queued Scan policy";
        if (report.SourceSha256 != item.SourceDatSha256 || report.SourceSha256AfterBuild != item.SourceDatSha256 ||
            !report.SourceHashMatches || report.Scale != BuildVariants.RequestedScale(item.RecipeId) ||
            !DatCatalog.NormalizeRelativePath(report.SourceRelativePath).Equals(
                DatCatalog.NormalizeRelativePath(item.RelativePath), StringComparison.OrdinalIgnoreCase))
            return "the retained build source, occurrence or scale does not match the queue";
        if (!report.Validation.AlphaExactAfterQuantization)
            return "the rebuilt DAT failed exact alpha validation";
        if (!report.Variant.Equals(item.RecipeId, StringComparison.OrdinalIgnoreCase))
        {
            return "the rebuilt DAT uses a different appearance recipe";
        }
        var output = new FileInfo(report.OutputDat);
        if (output.Length != report.OutputBytes)
        {
            return "the rebuilt DAT size does not match its report";
        }
        if (!report.Validation.UntouchedBlocksByteExact)
        {
            return "an untouched DAT block changed";
        }
        if (!report.Validation.GateZeroBPassed)
        {
            return "the rebuilt DAT failed structural validation";
        }
        return report.Validation.AllReplacementsSingleMip
            ? null
            : "a replacement texture contains an unsupported mip layout";
    }

    private static bool IsCompletedJsonReport(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("status", out var status) &&
                   status.GetString()?.Equals("completed", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ReadRequiredBoolean(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) ||
            value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new InvalidDataException($"The Scan report omitted {propertyName}.");
        }
        return value.GetBoolean();
    }

    private static string ReadRequiredString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new InvalidDataException($"The Scan report omitted {propertyName}.");
        }
        return value.GetString()!;
    }

    private static int ReadActionCount(JsonElement actionCounts, string action)
    {
        if (!actionCounts.TryGetProperty(action, out var value))
        {
            return 0;
        }
        if (!value.TryGetInt32(out var count) || count < 0)
        {
            throw new InvalidDataException($"The Scan policy contained an invalid {action} action count.");
        }
        return count;
    }

    private static void AddKeepOriginalIntents(
        JsonElement categories,
        string categoryName,
        string expectedAction,
        ICollection<PendingTextureIntent> intents)
    {
        if (!categories.TryGetProperty(categoryName, out var category) || category.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"The Scan policy omitted the {categoryName} category.");
        }
        foreach (var texture in category.EnumerateArray())
        {
            var action = ReadRequiredString(texture, "policy_action");
            if (!action.Equals(expectedAction, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"The {categoryName} Scan category contained an unexpected policy action.");
            }
            intents.Add(new PendingTextureIntent(
                texture.GetProperty("block_index").GetInt32(),
                ReadRequiredString(texture, "texture_name"),
                KeepOriginal: true));
        }
    }

    private static string CanonicalLogicalLabel(string id, string fallback) => id.ToLowerInvariant() switch
    {
        "region:bastok-city" => "Republic of Bastok",
        "region:sandoria-city" => "Kingdom of San d'Oria",
        "region:windurst-city" => "Federation of Windurst",
        "region:jeuno-city" => "Grand Duchy of Jeuno",
        _ => fallback,
    };

    private static void RecalculateParentSelection(SqliteTransaction transaction, string childId)
    {
        string? parentId;
        using (var parent = transaction.Connection!.CreateCommand())
        {
            parent.Transaction = transaction;
            parent.CommandText = "SELECT parent_id FROM logical_nodes WHERE id=$id;";
            parent.Parameters.AddWithValue("$id", childId);
            parentId = parent.ExecuteScalar() as string;
        }
        while (parentId is not null)
        {
            using var counts = transaction.Connection!.CreateCommand();
            counts.Transaction = transaction;
            counts.CommandText = """
                SELECT COUNT(*),SUM(CASE WHEN COALESCE(s.selected,0)=1 THEN 1 ELSE 0 END)
                FROM logical_nodes n LEFT JOIN selections s ON s.node_id=n.id
                WHERE n.parent_id=$parent;
                """;
            counts.Parameters.AddWithValue("$parent", parentId);
            using var reader = counts.ExecuteReader();
            reader.Read();
            var total = reader.GetInt32(0);
            var selected = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
            reader.Close();
            if (selected == total && total > 0)
            {
                ExecuteInTransaction(transaction, """
                    INSERT OR REPLACE INTO selections(node_id,selected,updated_at_utc)
                    VALUES($node,1,$updated);
                    """, ("$node", parentId), ("$updated", DateTimeOffset.UtcNow.ToString("O")));
            }
            else if (selected == 0)
            {
                ExecuteInTransaction(transaction, """
                    INSERT OR REPLACE INTO selections(node_id,selected,updated_at_utc)
                    VALUES($node,0,$updated);
                    """, ("$node", parentId), ("$updated", DateTimeOffset.UtcNow.ToString("O")));
            }
            else
            {
                ExecuteInTransaction(transaction, "DELETE FROM selections WHERE node_id=$node;", ("$node", parentId));
            }
            using var next = transaction.Connection!.CreateCommand();
            next.Transaction = transaction;
            next.CommandText = "SELECT parent_id FROM logical_nodes WHERE id=$id;";
            next.Parameters.AddWithValue("$id", parentId);
            parentId = next.ExecuteScalar() as string;
        }
    }

    private static void SeedSelectedDescendants(SqliteTransaction transaction)
    {
        ExecuteInTransaction(transaction, """
            WITH RECURSIVE selected_descendants(id,updated_at_utc) AS (
              SELECT n.id,s.updated_at_utc
              FROM logical_nodes n JOIN selections s ON s.node_id=n.id
              WHERE s.selected=1
              UNION ALL
              SELECT child.id,parent.updated_at_utc
              FROM logical_nodes child
              JOIN selected_descendants parent ON child.parent_id=parent.id
            )
            INSERT OR IGNORE INTO selections(node_id,selected,updated_at_utc)
            SELECT id,1,updated_at_utc FROM selected_descendants;
            """);
    }

    private static bool IsRegularFileInside(string? path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }
        try
        {
            var fullPath = Path.GetFullPath(path);
            PathGuard.EnsureInside(fullPath, root, "Legacy evidence escaped its workspace.");
            return (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                           InvalidDataException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static void ExecuteInTransaction(
        SqliteTransaction transaction,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }
        command.ExecuteNonQuery();
    }

    private static string SafeViewDestination(string stagingRoot, string viewName, string relativePath)
    {
        var viewRoot = Path.GetFullPath(Path.Combine(stagingRoot, viewName));
        var destination = Path.GetFullPath(Path.Combine(
            viewRoot, DatCatalog.NormalizeRelativePath(relativePath).Replace('/', Path.DirectorySeparatorChar)));
        PathGuard.EnsureInside(destination, viewRoot, "Pack-view membership escaped its view root.");
        return destination;
    }

    private static string SanitizeViewName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var sanitized = new string(name.Trim().Select(character => invalid.Contains(character) ? '_' : character).ToArray())
            .TrimEnd('.', ' ');
        return string.IsNullOrWhiteSpace(sanitized) ? "Game" : sanitized;
    }

    private static string Sha256Text(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool TryCreateHardLink(string destination, string source) =>
        OperatingSystem.IsWindows() && CreateHardLink(destination, source, IntPtr.Zero);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(
        string fileName,
        string existingFileName,
        IntPtr securityAttributes);
}
