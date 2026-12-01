namespace FFXITextureLab.Core;

public sealed record CollectionApplyProgress(string Message, int Completed, int Total);

/// <summary>What a collection choice would do to a project, measured before anything changes.</summary>
public sealed record CollectionSelectionPlan(
    IReadOnlyList<string> CollectionIds,
    IReadOnlyList<string> UnknownCollectionIds,
    IReadOnlyList<string> PathsToAdd,
    IReadOnlyList<string> EntryIdsToRemove,
    IReadOnlyList<string> EffectivePaths,
    int SelectedDatCount,
    int BlockedDatCount,
    int ManualDatCount,
    int TextureCount,
    int EligibleTextureCount,
    int ProtectedTextureCount,
    int UnsupportedTextureCount)
{
    public bool ChangesAnything => PathsToAdd.Count > 0 || EntryIdsToRemove.Count > 0;

    /// <summary>Plain-language impact that keeps chosen DATs and processable textures separate.</summary>
    public string Summary()
    {
        var overlappingMemberships = Math.Max(0, SelectedDatCount + ManualDatCount - EffectivePaths.Count);
        var membershipSummary =
            $"{SelectedDatCount:N0} supplied by collections and {ManualDatCount:N0} added individually";
        if (overlappingMemberships > 0)
        {
            membershipSummary += $"; {overlappingMemberships:N0} " +
                (overlappingMemberships == 1 ? "belongs" : "belong") + " to both";
        }
        var lines = new List<string>
        {
            $"{EffectivePaths.Count:N0} DATs in the project after this change " +
            $"({membershipSummary}).",
            $"{EligibleTextureCount:N0} textures are eligible for enhancement.",
        };
        if (BlockedDatCount > 0)
        {
            lines.Add(
                $"{BlockedDatCount:N0} unavailable DATs associated with the chosen collections " +
                (BlockedDatCount == 1 ? "is" : "are") + " excluded from this project.");
        }
        lines.Add($"{PathsToAdd.Count:N0} DATs will be added and {EntryIdsToRemove.Count:N0} removed.");
        return string.Join(" ", lines);
    }
}

public sealed record CollectionApplyResult(
    int Added,
    int Removed,
    int EffectiveDatCount,
    IReadOnlyList<string> CollectionIds)
{
    public string Summary =>
        $"Added {Added:N0} DATs and removed {Removed:N0}. The project now contains {EffectiveDatCount:N0} DATs " +
        (CollectionIds.Count == 1
            ? "from 1 collection plus any individual additions."
            : $"from {CollectionIds.Count:N0} collections plus any individual additions.");
}

/// <summary>
/// Deterministic, additive resolution of catalog collections into project DAT membership.
/// Selecting a collection never changes per-block eligibility or the DAT safety gates; a DAT
/// the workflow cannot accept is reported, not silently promoted.
/// </summary>
public static class DatCollectionResolver
{
    public static bool CanChoose(DatCatalog catalog, DatCollection collection)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(collection);
        return collection.DatPaths.Any(path =>
            catalog.TryGetEntry(path, out var entry) &&
            entry.CanUseInProject &&
            entry.EligibleTextureCount > 0);
    }

    public static IReadOnlyList<string> NormalizeIds(IEnumerable<string>? collectionIds) =>
        (collectionIds ?? [])
            .Select(id => (id ?? string.Empty).Trim())
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// Returns a compact set of broad catalog collections whose union covers every DAT with at
    /// least one texture eligible for the current restoration path. Identity rollups are preferred
    /// so an "everything" choice remains understandable instead of storing hundreds of overlapping
    /// zone memberships. If a catalog has no broad rollup for a ready DAT, narrower collections fill
    /// the gap deterministically.
    /// </summary>
    public static IReadOnlyList<string> RestorableRollupIds(DatCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var uncovered = catalog.Entries
            .Where(entry => entry.CanUseInProject && entry.EligibleTextureCount > 0)
            .Select(entry => DatCatalog.NormalizeRelativePath(entry.RelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (uncovered.Count == 0)
        {
            return [];
        }

        const string exactPresetId = "preset:everything-restorable";
        if (catalog.TryGetCollection(exactPresetId, out var exactPreset))
        {
            var presetPaths = exactPreset.DatPaths
                .Select(DatCatalog.NormalizeRelativePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Older enriched catalogs may contain newly deferred or now-fully-protected paths in
            // the preset. It remains the exact compact intent as long as it covers every currently
            // enhanceable path; ResolveUnion filters those obsolete members below.
            if (uncovered.IsSubsetOf(presetPaths))
            {
                return [exactPresetId];
            }
        }

        var candidates = catalog.Collections
            .Select(collection => (
                Collection: collection,
                Paths: collection.DatPaths
                    .Select(DatCatalog.NormalizeRelativePath)
                    .Where(path => uncovered.Contains(path))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)))
            .Where(candidate => candidate.Paths.Count > 0)
            .ToArray();
        var selected = new List<string>();

        foreach (var candidate in candidates
                     .Where(candidate => candidate.Collection.Kind.Equals("identity", StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(candidate => candidate.Paths.Count)
                     .ThenBy(candidate => candidate.Collection.Id, StringComparer.Ordinal))
        {
            var useful = candidate.Paths.Where(uncovered.Contains).ToArray();
            if (useful.Length == 0)
            {
                continue;
            }
            selected.Add(candidate.Collection.Id);
            uncovered.ExceptWith(useful);
        }

        while (uncovered.Count > 0)
        {
            var next = candidates
                .Where(candidate => !selected.Contains(candidate.Collection.Id, StringComparer.OrdinalIgnoreCase))
                .Select(candidate => new
                {
                    candidate.Collection,
                    candidate.Paths,
                    UsefulCount = candidate.Paths.Count(uncovered.Contains),
                })
                .Where(candidate => candidate.UsefulCount > 0)
                .OrderByDescending(candidate => candidate.UsefulCount)
                .ThenBy(candidate => candidate.Collection.Diagnostic)
                .ThenBy(candidate => candidate.Collection.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (next is null)
            {
                throw new InvalidDataException(
                    $"The catalog cannot express an all-enhanceable choice; {uncovered.Count:N0} ready DATs " +
                    "do not belong to a selectable collection. Rebuild the catalog before using this preset.");
            }
            selected.Add(next.Collection.Id);
            uncovered.ExceptWith(next.Paths);
        }

        return NormalizeIds(selected);
    }

    /// <summary>Union of the selectable DATs of every named collection, ordered and deduplicated.</summary>
    public static IReadOnlyList<string> ResolveUnion(
        DatCatalog catalog,
        IEnumerable<string> collectionIds,
        out IReadOnlyList<string> unknownCollectionIds,
        out int blockedDatCount)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var unknown = new List<string>();
        var selectable = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var blocked = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in NormalizeIds(collectionIds))
        {
            if (!catalog.TryGetCollection(id, out var collection))
            {
                unknown.Add(id);
                continue;
            }
            foreach (var rawPath in collection.DatPaths)
            {
                var path = DatCatalog.NormalizeRelativePath(rawPath);
                var isEverythingPreset = id.Equals(
                    "preset:everything-restorable",
                    StringComparison.OrdinalIgnoreCase);
                if (catalog.TryGetEntry(path, out var entry) &&
                    entry.CanUseInProject &&
                    (!isEverythingPreset || entry.EligibleTextureCount > 0))
                {
                    selectable.Add(path);
                }
                else
                {
                    blocked.Add(path);
                }
            }
        }
        unknownCollectionIds = unknown;
        blockedDatCount = blocked.Count;
        return selectable.ToArray();
    }

    public static CollectionSelectionPlan Plan(
        PackProject project,
        DatCatalog catalog,
        IEnumerable<string> collectionIds)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(catalog);
        var ids = NormalizeIds(collectionIds);
        var selected = ResolveUnion(catalog, ids, out var unknown, out var blockedDatCount);
        var selectedSet = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);

        var manualPaths = project.Entries
            .Where(entry => entry.AddedManually)
            .Select(entry => DatCatalog.NormalizeRelativePath(entry.SourceRelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var presentPaths = project.Entries
            .Select(entry => DatCatalog.NormalizeRelativePath(entry.SourceRelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var toAdd = selected.Where(path => !presentPaths.Contains(path)).ToArray();
        var removedIds = RedundantCollectionEntryIds(project);
        removedIds.UnionWith(project.Entries
            .Where(entry => !entry.AddedManually &&
                            !selectedSet.Contains(DatCatalog.NormalizeRelativePath(entry.SourceRelativePath)))
            .Select(entry => entry.EntryId));
        var toRemove = removedIds.OrderBy(id => id, StringComparer.Ordinal).ToArray();

        // Effective membership is the chosen collections, plus manual additions, plus any
        // collection-added DAT a still-selected collection continues to supply.
        var effective = new SortedSet<string>(selectedSet, StringComparer.OrdinalIgnoreCase);
        effective.UnionWith(manualPaths);
        foreach (var entry in project.Entries)
        {
            if (!entry.AddedManually && !removedIds.Contains(entry.EntryId))
            {
                effective.Add(DatCatalog.NormalizeRelativePath(entry.SourceRelativePath));
            }
        }

        var textures = 0;
        var eligible = 0;
        var protectedCount = 0;
        var unsupported = 0;
        foreach (var path in effective)
        {
            if (!catalog.TryGetEntry(path, out var entry))
            {
                continue;
            }
            textures += entry.EligibleTextureCount;
            eligible += entry.EligibleTextureCount;
            protectedCount += entry.ProtectedTextureCount;
            unsupported += entry.UnsupportedProcessingTextureCount;
        }

        return new CollectionSelectionPlan(
            ids,
            unknown,
            toAdd,
            toRemove,
            effective.ToArray(),
            selected.Count,
            blockedDatCount,
            manualPaths.Count,
            textures,
            eligible,
            protectedCount,
            unsupported);
    }

    /// <summary>
    /// Repairs the safe duplicate shape a re-entered collection apply can leave behind. One
    /// progressed copy is preserved, while only byte-identical collection copies on which no
    /// workflow work started are discarded. Conflicting or multiply-progressed copies fail closed.
    /// </summary>
    private static HashSet<string> RedundantCollectionEntryIds(PackProject project)
    {
        var redundant = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in project.Entries.GroupBy(
                     entry => DatCatalog.NormalizeRelativePath(entry.SourceRelativePath),
                     StringComparer.OrdinalIgnoreCase))
        {
            var entries = group
                .OrderBy(entry => entry.AddedAtUtc)
                .ThenBy(entry => entry.EntryId, StringComparer.Ordinal)
                .ToArray();
            if (entries.Length <= 1)
            {
                continue;
            }
            var sourceMatches = entries.All(entry =>
                !entry.AddedManually &&
                entry.SourceBytes == entries[0].SourceBytes &&
                entry.SourceSha256.Equals(entries[0].SourceSha256, StringComparison.OrdinalIgnoreCase));
            var progressed = entries.Where(entry => !IsUnstartedCollectionEntry(entry)).ToArray();
            var keeper = progressed.Length == 1 ? progressed[0] : entries[0];
            var safe = sourceMatches && progressed.Length <= 1 && entries
                .Where(entry => !ReferenceEquals(entry, keeper))
                .All(IsUnstartedCollectionEntry);
            if (!safe)
            {
                throw new InvalidDataException(
                    $"This project contains conflicting duplicate records for {group.Key}. " +
                    "No collection change was made; review the project before removing either record.");
            }
            redundant.UnionWith(entries
                .Where(entry => !ReferenceEquals(entry, keeper))
                .Select(entry => entry.EntryId));
        }
        return redundant;
    }

    private static bool IsUnstartedCollectionEntry(PackEntry entry) =>
        entry.Stages.All(stage => stage.Name switch
        {
            "Setup" => stage.Status == JobStageStatus.Completed,
            "Analyze" => stage.Status is JobStageStatus.Ready or JobStageStatus.NotStarted,
            _ => stage.Status == JobStageStatus.NotStarted,
        }) &&
        entry.AnalysisReportPath is null &&
        entry.ProcessReportPath is null &&
        entry.ReviewGalleryPath is null &&
        entry.ReviewDecisionsPath is null &&
        entry.BuildReportPath is null &&
        entry.BuiltPackRoot is null &&
        entry.PendingTextureIntents.Count == 0;

    /// <summary>The stored per-collection membership, recomputed from the catalog that was validated.</summary>
    public static List<PackCollectionSelection> BuildSelections(
        DatCatalog catalog,
        IReadOnlyList<string> collectionIds,
        DateTimeOffset now)
    {
        var selections = new List<PackCollectionSelection>();
        foreach (var id in collectionIds)
        {
            if (!catalog.TryGetCollection(id, out var collection))
            {
                continue;
            }
            selections.Add(new PackCollectionSelection
            {
                CollectionId = collection.Id,
                Label = collection.Label,
                Family = collection.Family,
                Kind = collection.Kind,
                AddedAtUtc = now,
                MemberRelativePaths = collection.DatPaths
                    .Select(DatCatalog.NormalizeRelativePath)
                    .Where(path => catalog.TryGetEntry(path, out var entry) && entry.CanUseInProject)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
            });
        }
        return selections;
    }
}
