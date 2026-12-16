using Microsoft.Data.Sqlite;

namespace FFXITextureLab.Core;

public sealed record InstallationReconciliationTarget(
    string? LocationId,
    string DisplayName,
    string GameRoot);

public interface IInstallationCatalogProvider
{
    IReadOnlySet<string> ExcludedDatPaths => new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    bool IsCurrent(string catalogPath, string tableFingerprint);
    string CreateCandidatePath(string gameRoot);
    Task<DatCatalog> BuildAsync(
        DiscoveryInventorySnapshot inventory,
        string outputPath,
        string? previousCatalogPath,
        IProgress<string>? progress,
        CancellationToken cancellationToken);
}

public sealed partial class FederatedLibrary
{
    private sealed record ScopedLogicalMembership(string NodeId, string RelativePath, string PolicyMode);

    private sealed record PreVersionedToV3NodeTransition(
        string Id,
        string? OldParentId,
        string OldKind,
        string OldLabel,
        string OldSortKey,
        string? NewParentId,
        string NewKind,
        string NewLabel,
        string NewSortKey);

    private static readonly PreVersionedToV3NodeTransition[] PreVersionedToV3NodeTransitions =
    [
        new("identity:effect", "family:other", "identity", "Effects", "Effects",
            "family:effects", "identity", "Effects", "Effects"),
        new("race:hume", "family:playable-characters", "playable-race", "Hume characters", "Hume characters",
            "family:playable-characters", "playable-race", "Hume", "Hume"),
        new("race:elvaan", "family:playable-characters", "playable-race", "Elvaan characters", "Elvaan characters",
            "family:playable-characters", "playable-race", "Elvaan", "Elvaan"),
        new("race:tarutaru", "family:playable-characters", "playable-race", "Tarutaru characters", "Tarutaru characters",
            "family:playable-characters", "playable-race", "Tarutaru", "Tarutaru"),
        new("race:mithra", "family:playable-characters", "playable-race", "Mithra characters", "Mithra characters",
            "family:playable-characters", "playable-race", "Mithra", "Mithra"),
        new("race:galka", "family:playable-characters", "playable-race", "Galka characters", "Galka characters",
            "family:playable-characters", "playable-race", "Galka", "Galka"),
    ];

    private sealed record PreparedInstallationInventory(
        ActiveTableInventory Inventory,
        CandidateInventoryRow[] Rows,
        string SourceFingerprint,
        int Hashed,
        int Reused,
        int Unchanged,
        int ChangedFiles,
        int ChangedMappings,
        int NewMappings,
        int Missing,
        int RemovedMappings,
        int UpdatedRows,
        Dictionary<string, CurrentInventoryRow> Previous);

    public async Task<LocationReconciliationSummary> ReconcileInstallationAsync(
        InstallationReconciliationTarget target,
        IInstallationCatalogProvider catalogProvider,
        IProgress<LibraryProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(catalogProvider);
        var started = DateTimeOffset.UtcNow;
        var displayName = target.DisplayName.Trim();
        if (displayName.Length is < 1 or > 80)
        {
            throw new ArgumentException("Give the game location a name of 80 characters or fewer.", nameof(target));
        }

        var root = ActiveDatTableScanner.ResolveGameRoot(target.GameRoot);
        var existing = target.LocationId is null
            ? null
            : Locations().SingleOrDefault(item => item.Id == target.LocationId) ??
              throw new KeyNotFoundException($"Unknown game location: {target.LocationId}");
        EnsureFilesystemNameIsUnique(displayName, existing?.Id);
        if (Locations().Any(item => !item.Id.Equals(existing?.Id, StringComparison.Ordinal) &&
                                    item.GameRoot.Equals(root, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("That game root is already registered.");
        }

        progress?.Report(new LibraryProgress("inventory", 0, 0, $"Checking which game files {displayName} uses."));
        var inventory = await Task.Run(
            () => ActiveDatTableScanner.Scan(root, cancellationToken, catalogProvider.ExcludedDatPaths),
            cancellationToken);
        var locationId = existing?.Id ?? Guid.NewGuid().ToString("N");
        var canReuseInventory = existing is not null &&
            existing.GameRoot.Equals(root, StringComparison.OrdinalIgnoreCase);
        var prepared = await PrepareInstallationInventoryAsync(
            locationId, inventory, canReuseInventory, progress, cancellationToken);
        var snapshot = new DiscoveryInventorySnapshot(
            root,
            inventory.TableFingerprint,
            prepared.Rows.Where(row => row.Exists && row.Sha256 is not null &&
                                       row.ByteCount is not null && row.MtimeUtcTicks is not null)
                .ToDictionary(
                    row => row.RelativePath.ToLowerInvariant(),
                    row => new DiscoveryInventoryFile(row.Sha256!.ToLowerInvariant(), row.ByteCount!.Value,
                        row.MtimeUtcTicks!.Value),
                    StringComparer.Ordinal));

        var previousCatalogPath = existing is null ? null : PreviousCatalogImportPath(existing.Id);
        string? publishedCatalogPath = null;
        var catalogNeedsPublication = true;
        DatCatalog? catalog = null;
        if (existing is not null && canReuseInventory &&
            CurrentCatalogImportPath(existing.Id, prepared.SourceFingerprint) is { } currentPath &&
            catalogProvider.IsCurrent(currentPath, inventory.TableFingerprint))
        {
            publishedCatalogPath = currentPath;
            catalogNeedsPublication = false;
            progress?.Report(new LibraryProgress("catalog", 1, 1, $"Reused {displayName}'s current texture catalog."));
        }
        else
        {
            publishedCatalogPath = catalogProvider.CreateCandidatePath(root);
            try
            {
                catalog = await catalogProvider.BuildAsync(
                    snapshot, publishedCatalogPath, previousCatalogPath,
                    new Progress<string>(message => progress?.Report(
                        new LibraryProgress("catalog", 0, 0, $"{displayName} · {message}"))),
                    cancellationToken);
            }
            catch
            {
                DeleteCatalogCandidate(publishedCatalogPath);
                throw;
            }
        }

        // A current catalog is already in the database; reading its 68 MB again takes about a second per game.
        var projection = catalog is null ? default : BuildScopedLogicalCatalog(catalog, prepared.Rows
            .Where(row => row.Exists && row.Sha256 is not null)
            .Select(row => row.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase));
        var tempTable = $"candidate_inventory_{Guid.NewGuid():N}";
        var insertedRows = 0;
        var deletedRows = 0;
        try
        {
            CreateCandidateInventoryTable(tempTable, prepared.Rows, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ExecuteSerializedWrite(() =>
            {
                progress?.Report(new LibraryProgress(
                    "inventory", prepared.Rows.Length, prepared.Rows.Length,
                    $"Validating {prepared.Rows.Length:N0} game file paths before publication."));
                ValidateCandidateFiles(prepared.Rows);
                cancellationToken.ThrowIfCancellationRequested();
                using var transaction = _connection.BeginTransaction();
                try
                {
                    if (existing is null)
                    {
                        ExecuteInTransaction(transaction, """
                            INSERT INTO locations(id,display_name,game_root,enabled,updated_at_utc)
                            VALUES($id,$name,$root,1,$updated);
                            """, ("$id", locationId), ("$name", displayName), ("$root", root),
                            ("$updated", DateTimeOffset.UtcNow.ToString("O")));
                    }
                    else if (!existing.GameRoot.Equals(root, StringComparison.OrdinalIgnoreCase))
                    {
                        ExecuteInTransaction(transaction,
                            "UPDATE locations SET game_root=$root WHERE id=$id;",
                            ("$root", root), ("$id", locationId));
                    }

                    using (var delete = _connection.CreateCommand())
                    {
                        delete.Transaction = transaction;
                        delete.CommandText = $"""
                            DELETE FROM installation_inventory
                            WHERE location_id=$location AND NOT EXISTS(
                              SELECT 1 FROM temp.{tempTable} c
                              WHERE c.relative_path=installation_inventory.relative_path);
                            """;
                        delete.Parameters.AddWithValue("$location", locationId);
                        deletedRows = delete.ExecuteNonQuery();
                    }
                    using (var update = _connection.CreateCommand())
                    {
                        update.Transaction = transaction;
                        update.CommandText = $"""
                            UPDATE installation_inventory AS current
                            SET file_ids=(SELECT c.file_ids FROM temp.{tempTable} c WHERE c.relative_path=current.relative_path),
                                exists_on_disk=(SELECT c.exists_on_disk FROM temp.{tempTable} c WHERE c.relative_path=current.relative_path),
                                byte_count=(SELECT c.byte_count FROM temp.{tempTable} c WHERE c.relative_path=current.relative_path),
                                mtime_utc_ticks=(SELECT c.mtime_utc_ticks FROM temp.{tempTable} c WHERE c.relative_path=current.relative_path),
                                sha256=(SELECT c.sha256 FROM temp.{tempTable} c WHERE c.relative_path=current.relative_path)
                            WHERE current.location_id=$location AND EXISTS(
                              SELECT 1 FROM temp.{tempTable} c WHERE c.relative_path=current.relative_path AND
                               (c.file_ids<>current.file_ids OR c.exists_on_disk<>current.exists_on_disk OR
                                c.byte_count IS NOT current.byte_count OR c.mtime_utc_ticks IS NOT current.mtime_utc_ticks OR
                                c.sha256 IS NOT current.sha256));
                            """;
                        update.Parameters.AddWithValue("$location", locationId);
                        _ = update.ExecuteNonQuery();
                    }
                    using (var insert = _connection.CreateCommand())
                    {
                        insert.Transaction = transaction;
                        insert.CommandText = $"""
                            INSERT INTO installation_inventory(
                              location_id,relative_path,file_ids,exists_on_disk,byte_count,mtime_utc_ticks,sha256)
                            SELECT $location,c.relative_path,c.file_ids,c.exists_on_disk,c.byte_count,c.mtime_utc_ticks,c.sha256
                            FROM temp.{tempTable} c WHERE NOT EXISTS(
                              SELECT 1 FROM installation_inventory current
                              WHERE current.location_id=$location AND current.relative_path=c.relative_path);
                            """;
                        insert.Parameters.AddWithValue("$location", locationId);
                        insertedRows = insert.ExecuteNonQuery();
                    }

                    if (catalogNeedsPublication)
                    {
                        ReplaceScopedLogicalCatalog(transaction, locationId, projection.Nodes, projection.Memberships,
                            prepared.SourceFingerprint, publishedCatalogPath);
                    }
                    ExecuteInTransaction(transaction, """
                        UPDATE locations
                        SET display_name=$name,game_root=$root,table_fingerprint=$table,
                            source_fingerprint=$source,last_reconciled_at_utc=$completed,updated_at_utc=$completed
                        WHERE id=$location;
                        """, ("$name", displayName), ("$root", root), ("$table", inventory.TableFingerprint),
                        ("$source", prepared.SourceFingerprint), ("$completed", DateTimeOffset.UtcNow.ToString("O")),
                        ("$location", locationId));
                    ExecuteInTransaction(transaction, CleanupStaleEnhancementQueueSql);
                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }, cancellationToken);
        }
        catch
        {
            if (!string.Equals(publishedCatalogPath, previousCatalogPath, StringComparison.OrdinalIgnoreCase))
            {
                DeleteCatalogCandidate(publishedCatalogPath);
            }
            throw;
        }
        finally
        {
            DropCandidateInventoryTable(tempTable);
        }

        if (previousCatalogPath is not null &&
            !previousCatalogPath.Equals(publishedCatalogPath, StringComparison.OrdinalIgnoreCase))
        {
            DeleteCatalogCandidate(previousCatalogPath);
        }
        var comparison = CompareWithOtherLocations(locationId);
        return new LocationReconciliationSummary(
            locationId, prepared.SourceFingerprint, prepared.Rows.Length, prepared.Hashed, prepared.Reused,
            prepared.Unchanged, prepared.ChangedFiles, prepared.ChangedMappings, prepared.NewMappings,
            prepared.Missing, prepared.RemovedMappings, insertedRows, prepared.UpdatedRows, deletedRows,
            comparison.Exact, comparison.Divergent, comparison.OnlyHere, comparison.OnlyThere,
            DateTimeOffset.UtcNow - started);
    }

    private async Task<PreparedInstallationInventory> PrepareInstallationInventoryAsync(
        string locationId,
        ActiveTableInventory inventory,
        bool canReuse,
        IProgress<LibraryProgress>? progress,
        CancellationToken cancellationToken)
    {
        var previous = canReuse ? ReadCurrentInventory(locationId) :
            new Dictionary<string, CurrentInventoryRow>(StringComparer.OrdinalIgnoreCase);
        var candidate = new CandidateInventoryRow[inventory.Paths.Count];
        var toHash = new List<int>();
        var reused = 0;
        var missing = 0;
        for (var index = 0; index < inventory.Paths.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scanned = inventory.Paths[index];
            var relativePath = DatCatalog.NormalizeRelativePath(scanned.RelativePath);
            var sourcePath = Path.GetFullPath(scanned.SourcePath);
            var fileIds = string.Join(',', scanned.FileIds.Order());
            var stamp = ReadFileStamp(sourcePath);
            string? sha = null;
            if (canReuse && stamp is not null && previous.TryGetValue(relativePath, out var known) &&
                known.Exists && known.ByteCount == stamp.Value.ByteCount &&
                known.MtimeUtcTicks == stamp.Value.MtimeUtcTicks && known.Sha256 is not null)
            {
                sha = known.Sha256;
                reused++;
            }
            if (stamp is null) missing++;
            candidate[index] = new CandidateInventoryRow(relativePath, sourcePath, fileIds, stamp is not null,
                stamp?.ByteCount, stamp?.MtimeUtcTicks, sha);
            if (stamp is not null && sha is null) toHash.Add(index);
        }
        if (toHash.Count > 0)
        {
            var done = 0;
            await Task.Run(() => Parallel.ForEach(toHash,
                new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) },
                index =>
                {
                    var row = candidate[index];
                    var before = ReadFileStamp(row.SourcePath) ?? throw new InvalidDataException($"A DAT disappeared while it was being checked: {row.RelativePath}");
                    if (before.ByteCount != row.ByteCount || before.MtimeUtcTicks != row.MtimeUtcTicks)
                        throw new InvalidDataException($"A DAT changed before it could be hashed: {row.RelativePath}");
                    var sha = FileHash.Sha256(row.SourcePath);
                    var after = ReadFileStamp(row.SourcePath) ?? throw new InvalidDataException($"A DAT disappeared while it was being hashed: {row.RelativePath}");
                    if (after != before) throw new InvalidDataException($"A DAT changed while it was being hashed: {row.RelativePath}");
                    candidate[index] = row with { Sha256 = sha };
                    var completed = Interlocked.Increment(ref done);
                    if (completed % 500 == 0 || completed == toHash.Count)
                        progress?.Report(new LibraryProgress("inventory", completed, toHash.Count,
                            $"Hashed {completed:N0} of {toHash.Count:N0} game files."));
                }), cancellationToken);
        }
        var byPath = candidate.ToDictionary(row => row.RelativePath, StringComparer.OrdinalIgnoreCase);
        var newMappings = candidate.Count(row => !previous.ContainsKey(row.RelativePath));
        var removed = previous.Keys.Count(path => !byPath.ContainsKey(path));
        var changedMappings = candidate.Count(row => previous.TryGetValue(row.RelativePath, out var old) && old.FileIds != row.FileIds);
        var changedFiles = candidate.Count(row => previous.TryGetValue(row.RelativePath, out var old) &&
            (old.Exists != row.Exists || old.ByteCount != row.ByteCount || old.MtimeUtcTicks != row.MtimeUtcTicks ||
             !string.Equals(old.Sha256, row.Sha256, StringComparison.OrdinalIgnoreCase)));
        var updated = candidate.Count(row => previous.TryGetValue(row.RelativePath, out var old) && !old.EqualsInventory(row));
        return new PreparedInstallationInventory(inventory, candidate, ComputeSourceFingerprint(candidate),
            toHash.Count, reused, candidate.Length - newMappings - updated, changedFiles, changedMappings,
            newMappings, missing, removed, updated, previous);
    }

    private static void ValidateCandidateFiles(IEnumerable<CandidateInventoryRow> rows)
    {
        foreach (var row in rows)
        {
            var stamp = ReadFileStamp(row.SourcePath);
            if (row.Exists != (stamp is not null) ||
                (stamp is not null && (row.ByteCount != stamp.Value.ByteCount || row.MtimeUtcTicks != stamp.Value.MtimeUtcTicks)))
                throw new InvalidDataException($"A DAT changed during final inventory validation: {row.RelativePath}");
        }
    }

    private static void DeleteCatalogCandidate(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); File.Delete(path + ".tmp"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static (Dictionary<string, LogicalImportNode> Nodes, HashSet<ScopedLogicalMembership> Memberships)
        BuildScopedLogicalCatalog(DatCatalog catalog, HashSet<string> activePaths)
    {
        var nodes = new Dictionary<string, LogicalImportNode>(StringComparer.OrdinalIgnoreCase);
        var memberships = new HashSet<ScopedLogicalMembership>();
        void AddNode(string id, string? parentId, string kind, string label, int depth) =>
            nodes.TryAdd(id, new LogicalImportNode(id, parentId, kind, label, label, depth));
        void AddMembership(string nodeId, string path, string policy)
        {
            path = DatCatalog.NormalizeRelativePath(path);
            if (activePaths.Contains(path))
                memberships.Add(new ScopedLogicalMembership(nodeId, path, EnhancementPolicies.RequireKnown(policy)));
        }
        var familyLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["environment"] = "World areas", ["playable-characters"] = "Playable characters",
            ["equipment"] = "Equipment", ["npcs-and-monsters"] = "NPCs and monsters",
            ["furniture-and-objects"] = "Furniture and world objects", ["effects"] = "Effects",
            ["images"] = "Images and cutscenes",
            ["unclassified"] = "Unclassified", ["other"] = "Other",
        };
        void EnsureFamily(string family)
        {
            if (!familyLabels.TryGetValue(family, out var label))
                throw new InvalidDataException($"Unknown logical content family: {family}");
            AddNode($"family:{family}", null, "family", label, 0);
        }

        var usableEntries = catalog.Entries
            .Where(entry => entry.CanAnalyze && entry.EligibleTextureCount > 0)
            .ToDictionary(entry => DatCatalog.NormalizeRelativePath(entry.RelativePath), StringComparer.OrdinalIgnoreCase);
        var collections = catalog.Collections
            .Where(collection => !collection.Diagnostic &&
                                 !collection.Kind.Equals("client-usage", StringComparison.OrdinalIgnoreCase))
            .Select(collection => new LogicalCollectionProjection(
                collection,
                LogicalFamily(collection),
                collection.DatPaths.Select(DatCatalog.NormalizeRelativePath)
                    .Where(usableEntries.ContainsKey).ToArray()))
            .Where(row => row.Family is not null && row.Paths.Length > 0).ToArray();
        var regions = collections.Where(row => row.Collection.Kind.Equals("region", StringComparison.OrdinalIgnoreCase)).ToArray();
        var classified = collections.SelectMany(row => row.Paths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        AddPlayableCharacterPresentation(collections, EnsureFamily, AddNode, AddMembership);
        foreach (var row in collections.Where(IsPrimaryPresentedCollection).OrderBy(row =>
                     row.Collection.Kind.Equals("region", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            var family = row.Family!;
            var parentId = $"family:{family}";
            var depth = 1;
            if (row.Collection.Kind.StartsWith("zone", StringComparison.OrdinalIgnoreCase))
            {
                var region = regions.Select(candidate => new
                    {
                        candidate.Collection,
                        candidate.Paths,
                        Overlap = candidate.Paths.Intersect(row.Paths, StringComparer.OrdinalIgnoreCase).Count(),
                    })
                    .Where(candidate => candidate.Overlap > 0)
                    .OrderByDescending(candidate => candidate.Overlap).ThenBy(candidate => candidate.Paths.Length)
                    .FirstOrDefault();
                if (region is not null) { parentId = region.Collection.Id; depth = 2; }
            }
            EnsureFamily(family);
            AddNode(row.Collection.Id, parentId, row.Collection.Kind,
                CanonicalLogicalLabel(row.Collection.Id, row.Collection.Label), depth);
            var policy = family.Equals("other", StringComparison.OrdinalIgnoreCase)
                ? EnhancementPolicies.Other : EnhancementPolicies.Default;
            foreach (var path in row.Paths) AddMembership(row.Collection.Id, path, policy);
        }
        foreach (var (path, entry) in usableEntries.Where(pair => !classified.Contains(pair.Key)))
        {
            var family = LogicalFamilyForCategory(entry.Category);
            if (family is null) continue;
            EnsureFamily(family);
            var presentedCategory = entry.Category.Equals("animation", StringComparison.OrdinalIgnoreCase)
                ? "effect"
                : entry.Category.ToLowerInvariant();
            var nodeId = $"identity:{presentedCategory}";
            var label = presentedCategory == "effect" ? "Effects" : entry.CategoryDisplay;
            AddNode(nodeId, $"family:{family}", "identity", label, 1);
            AddMembership(nodeId, path, family == "other"
                ? EnhancementPolicies.Other
                : EnhancementPolicies.Default);
            classified.Add(path);
        }
        foreach (var (path, entry) in usableEntries)
        {
            if ((!entry.IdentityStatus.Equals("known", StringComparison.OrdinalIgnoreCase) ||
                 entry.Category is "unknown" or "named-asset") && !classified.Contains(path))
            {
                EnsureFamily("unclassified");
                var pieces = path.Split('/');
                var bankId = $"unclassified-bank:{pieces[0].ToLowerInvariant()}";
                var datId = $"unclassified-dat:{path.ToLowerInvariant()}";
                AddNode(bankId, "family:unclassified", "unclassified-bank", pieces[0].ToUpperInvariant(), 1);
                AddNode(datId, bankId, "unclassified-dat", string.Join('/', pieces.Skip(1)), 2);
                AddMembership(bankId, path, EnhancementPolicies.Default);
                AddMembership(datId, path, EnhancementPolicies.Default);
            }
            if (entry.ProtectedTextureCount > 0)
            {
                EnsureFamily("other");
                const string nodeId = "other:optional-protected";
                AddNode(nodeId, "family:other", "other-policy", "Optional effects and special textures", 1);
                AddMembership(nodeId, path, EnhancementPolicies.Other);
            }
        }
        return (nodes, memberships);
    }

    private void ReplaceScopedLogicalCatalog(
        SqliteTransaction transaction,
        string locationId,
        IReadOnlyDictionary<string, LogicalImportNode> nodes,
        IReadOnlyCollection<ScopedLogicalMembership> memberships,
        string sourceFingerprint,
        string catalogPath)
    {
        foreach (var node in nodes.Values.OrderBy(node => node.Depth).ThenBy(node => node.SortKey, StringComparer.OrdinalIgnoreCase))
        {
            var alreadyExists = false;
            using (var existing = _connection.CreateCommand())
            {
                existing.Transaction = transaction;
                existing.CommandText = "SELECT parent_id,kind,label,sort_key FROM logical_nodes WHERE id=$id;";
                existing.Parameters.AddWithValue("$id", node.Id);
                using var reader = existing.ExecuteReader();
                if (reader.Read())
                {
                    var parent = reader.IsDBNull(0) ? null : reader.GetString(0);
                    var kind = reader.GetString(1);
                    var label = reader.GetString(2);
                    var sortKey = reader.GetString(3);
                    var compatible = string.Equals(parent, node.ParentId, StringComparison.OrdinalIgnoreCase) &&
                                     kind.Equals(node.Kind, StringComparison.OrdinalIgnoreCase) &&
                                     label.Equals(node.Label, StringComparison.Ordinal) &&
                                     sortKey.Equals(node.SortKey, StringComparison.Ordinal);
                    if (!compatible)
                    {
                        reader.Close();
                        if (!IsKnownPreVersionedToV3Transition(node, parent, kind, label, sortKey))
                        {
                            using var shared = _connection.CreateCommand();
                            shared.Transaction = transaction;
                            shared.CommandText = """
                                WITH RECURSIVE required(id) AS(
                                  SELECT $node
                                  UNION ALL SELECT child.id FROM logical_nodes child JOIN required r ON child.parent_id=r.id)
                                SELECT EXISTS(
                                  SELECT 1 FROM required r
                                  JOIN logical_location_path_membership m ON m.node_id=r.id
                                  WHERE m.location_id<>$location
                                  UNION ALL
                                  SELECT 1 FROM required r JOIN logical_path_membership m ON m.node_id=r.id);
                                """;
                            shared.Parameters.AddWithValue("$node", node.Id);
                            shared.Parameters.AddWithValue("$location", locationId);
                            if (Convert.ToInt32(shared.ExecuteScalar()) == 1)
                                throw new InvalidDataException($"Logical catalog node '{node.Id}' conflicts with another installation.");
                        }
                        ExecuteInTransaction(transaction, """
                            UPDATE logical_nodes SET parent_id=$parent,kind=$kind,label=$label,sort_key=$sort WHERE id=$id;
                            """, ("$id", node.Id), ("$parent", (object?)node.ParentId ?? DBNull.Value),
                            ("$kind", node.Kind), ("$label", node.Label), ("$sort", node.SortKey));
                    }
                    alreadyExists = true;
                }
            }
            if (alreadyExists) continue;
            ExecuteInTransaction(transaction, """
                INSERT INTO logical_nodes(id,parent_id,kind,label,sort_key) VALUES($id,$parent,$kind,$label,$sort);
                """, ("$id", node.Id), ("$parent", (object?)node.ParentId ?? DBNull.Value),
                ("$kind", node.Kind), ("$label", node.Label), ("$sort", node.SortKey));
        }
        SeedSelectedDescendants(transaction);
        ExecuteInTransaction(transaction,
            "DELETE FROM logical_location_path_membership WHERE location_id=$location;",
            ("$location", locationId));
        foreach (var membership in memberships)
        {
            ExecuteInTransaction(transaction, """
                INSERT INTO logical_location_path_membership(node_id,location_id,relative_path,policy_mode)
                VALUES($node,$location,$path,$policy);
                """, ("$node", membership.NodeId), ("$location", locationId),
                ("$path", membership.RelativePath), ("$policy", membership.PolicyMode));
        }
        ExecuteInTransaction(transaction, """
            INSERT INTO catalog_imports(location_id,source_fingerprint,catalog_path,imported_at_utc)
            VALUES($location,$fingerprint,$path,$updated)
            ON CONFLICT(location_id) DO UPDATE SET source_fingerprint=excluded.source_fingerprint,
              catalog_path=excluded.catalog_path,imported_at_utc=excluded.imported_at_utc;
            """, ("$location", locationId), ("$fingerprint", sourceFingerprint),
            ("$path", Path.GetFullPath(catalogPath)), ("$updated", DateTimeOffset.UtcNow.ToString("O")));

        _ = CleanupUnownedLogicalNodes(transaction);
    }

    private static bool IsKnownPreVersionedToV3Transition(
        LogicalImportNode replacement,
        string? existingParentId,
        string existingKind,
        string existingLabel,
        string existingSortKey) =>
        PythonWorker.CatalogCompositionVersion == 3 &&
        PreVersionedToV3NodeTransitions.Any(transition =>
            transition.Id.Equals(replacement.Id, StringComparison.Ordinal) &&
            string.Equals(transition.OldParentId, existingParentId, StringComparison.Ordinal) &&
            transition.OldKind.Equals(existingKind, StringComparison.Ordinal) &&
            transition.OldLabel.Equals(existingLabel, StringComparison.Ordinal) &&
            transition.OldSortKey.Equals(existingSortKey, StringComparison.Ordinal) &&
            string.Equals(transition.NewParentId, replacement.ParentId, StringComparison.Ordinal) &&
            transition.NewKind.Equals(replacement.Kind, StringComparison.Ordinal) &&
            transition.NewLabel.Equals(replacement.Label, StringComparison.Ordinal) &&
            transition.NewSortKey.Equals(replacement.SortKey, StringComparison.Ordinal));

    private (int Selections, int Nodes) CleanupUnownedLogicalNodes(SqliteTransaction transaction)
    {
        var removedSelections = 0;
        var removedNodes = 0;
        while (true)
        {
            using (var selections = _connection.CreateCommand())
            {
                selections.Transaction = transaction;
                selections.CommandText = """
                    DELETE FROM selections WHERE node_id IN(
                      SELECT n.id FROM logical_nodes n
                      WHERE NOT EXISTS(SELECT 1 FROM logical_location_path_membership m WHERE m.node_id=n.id)
                        AND NOT EXISTS(SELECT 1 FROM logical_path_membership m WHERE m.node_id=n.id)
                        AND NOT EXISTS(SELECT 1 FROM logical_membership m WHERE m.node_id=n.id)
                        AND NOT EXISTS(SELECT 1 FROM logical_nodes child WHERE child.parent_id=n.id));
                    """;
                removedSelections += selections.ExecuteNonQuery();
            }
            using var cleanup = _connection.CreateCommand();
            cleanup.Transaction = transaction;
            cleanup.CommandText = """
                DELETE FROM logical_nodes
                WHERE NOT EXISTS(SELECT 1 FROM logical_location_path_membership m WHERE m.node_id=logical_nodes.id)
                  AND NOT EXISTS(SELECT 1 FROM logical_path_membership m WHERE m.node_id=logical_nodes.id)
                  AND NOT EXISTS(SELECT 1 FROM logical_membership m WHERE m.node_id=logical_nodes.id)
                  AND NOT EXISTS(SELECT 1 FROM logical_nodes child WHERE child.parent_id=logical_nodes.id);
                """;
            var removed = cleanup.ExecuteNonQuery();
            removedNodes += removed;
            if (removed == 0) break;
        }
        return (removedSelections, removedNodes);
    }
}
