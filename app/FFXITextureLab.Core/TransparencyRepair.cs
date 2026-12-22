using System.Text.Json;

namespace FFXITextureLab.Core;

/// <summary>One saved DAT from before the transparency fix (GitHub #13) that can be updated without the AI.
/// <paramref name="Source"/> names the game file it was made from, wherever an installation still has it.</summary>
public sealed record TransparencyRepairItem(string VariantKey, EnhancementQueueItem Source, string GameRoot,
    string ModelRecipeId, RepairableSavedVariant Saved, long OutputBytes);

/// <summary>Everything Update textures would do: saved DATs to update, and older builds that already have an updated
/// one beside them (Enhance repaired them, or an earlier update was cut short).</summary>
public sealed record TransparencyRepairPlan(IReadOnlyList<TransparencyRepairItem> Items, int SupersededCount)
{
    public bool HasWork => Items.Count > 0 || SupersededCount > 0;
}

/// <summary>An older build and the updated one that replaces it: same game file, Detail, Color, models and policy.</summary>
public sealed record SupersededBuild(string VariantKey, string ObjectSha256, string? ReportSha256, long OutputBytes,
    string CurrentKey, string CurrentObjectSha256, string? CurrentReportSha256, string CurrentObjectPath);

public sealed record SupersededBuildDeletion(int BuildsDeleted, int ObjectsDeleted, long BytesDeleted);

/// <summary>Declined counts DATs that can't be updated this way (they need Enhance); Failed ones may work next time.</summary>
public sealed record TransparencyRepairResult(int Updated, int Declined, int Failed, bool Stopped, bool OutOfSpace, string? Error);

public sealed partial class FederatedLibrary
{
    // Saved DATs an update could not handle, by variant key: the notice must not offer them again at every start.
    private const string DeclinedTransparencySetting = "transparency_repair_declined";

    private sealed record SavedBuild(string Key, string Source, string Object, string? Report, string Recipe,
        string Model, string Policy, string? Profile, string? Alpha, string? Restoration, long Bytes, bool HasEvidence)
    {
        public (string, string, string, string) Identity => (Source.ToLowerInvariant(), Recipe, Model, Policy);
        public bool IsCurrent => Alpha == BuildReport.CurrentAlphaRecipe && Restoration == ProcessReport.RefinedFourXRecipe;
    }

    /// <summary>What Update textures can do, in every Detail, Color and model recipe, selected or not. Reads the
    /// database and file sizes only; the worker checks every byte it uses.</summary>
    public TransparencyRepairPlan PlanTransparencyRepair()
    {
        var builds = SavedBuilds();
        var current = builds.Where(build => build.IsCurrent && StoredWhole(build.Object, build.Bytes))
            .Select(build => build.Identity).ToHashSet();
        var older = builds.Where(build => build.Alpha is null).ToArray();
        var declined = DeclinedTransparencyRepairs();
        var candidates = older
            .Where(build => !current.Contains(build.Identity) && !declined.Contains(build.Key) && build.HasEvidence &&
                            build.Restoration == ProcessReport.RefinedFourXRecipe && BuildVariants.IsKnown(build.Recipe) &&
                            EnhancementPolicies.IsKnown(build.Policy) && build.Report is not null &&
                            StoredWhole(build.Object, build.Bytes) && File.Exists(ObjectPath(build.Report)))
            .GroupBy(build => build.Identity)
            // (the one a pack uses today when there are several: the lowest key)
            .Select(group => group.MinBy(build => build.Key, StringComparer.Ordinal)!)
            .ToArray();
        var sources = candidates.Length == 0 ? [] : GameFilesBySha256();
        var items = new List<TransparencyRepairItem>();
        foreach (var build in candidates)
        {
            if (!sources.TryGetValue(build.Source, out var places) ||
                places.FirstOrDefault(place => File.Exists(place.Path)) is not { Path: not null } place) continue;
            items.Add(new TransparencyRepairItem(build.Key,
                new EnhancementQueueItem(build.Source, build.Recipe, place.RelativePath, place.LocationId, place.Path,
                    // Registration compares the new report with this; the update keeps the older build's policy.
                    new EnhancementScanPolicy(1, build.Source, "", 0, build.Profile!, 0, 0, 0, 0, build.Policy, []),
                    build.Policy),
                place.GameRoot, build.Model,
                new RepairableSavedVariant(build.Object, ObjectPath(build.Object), build.Report!, ObjectPath(build.Report!)),
                build.Bytes));
        }
        return new TransparencyRepairPlan(items, older.Count(build => current.Contains(build.Identity)));
    }

    /// <summary>Older builds whose updated build is stored whole, so nothing needs them any more.</summary>
    public IReadOnlyList<SupersededBuild> SupersededBuilds()
    {
        var builds = SavedBuilds();
        var current = builds.Where(build => build.IsCurrent && StoredWhole(build.Object, build.Bytes))
            .GroupBy(build => build.Identity)
            .ToDictionary(group => group.Key, group => group.MinBy(build => build.Key, StringComparer.Ordinal)!);
        return builds.Where(build => build.Alpha is null && current.ContainsKey(build.Identity)).Select(build =>
        {
            var updated = current[build.Identity];
            return new SupersededBuild(build.Key, build.Object, build.Report, build.Bytes, updated.Key, updated.Object,
                updated.Report, ObjectPath(updated.Object));
        }).ToArray();
    }

    /// <summary>Saves an updated DAT and lets it take over from the older build wherever that one was the chosen
    /// output. Which Detail, Color or pack is in use doesn't change.</summary>
    internal async Task RegisterTransparencyRepairAsync(TransparencyRepairItem item, string reportPath, string entryId,
        CancellationToken cancellationToken = default)
    {
        var (key, provenance, output) = await StoreBuildAsync(item.Source, reportPath, entryId, cancellationToken);
        using var lease = AcquireSerializedWrite(cancellationToken);
        using var transaction = BeginSerializedWrite(cancellationToken);
        ExecuteInTransaction(transaction, """
            INSERT OR REPLACE INTO built_dat_variants(
              variant_key,source_dat_sha256,provenance_json,object_sha256,validation_schema)
            VALUES($key,$source,$provenance,$object,1);
            UPDATE preferred_built_variants SET variant_key=$key WHERE variant_key=$older;
            UPDATE active_built_recipes SET variant_key=$key WHERE variant_key=$older;
            """, ("$key", key), ("$source", item.Source.SourceDatSha256), ("$provenance", provenance),
            ("$object", output), ("$older", item.VariantKey));
        transaction.Commit();
    }

    internal void RememberDeclinedTransparencyRepairs(IEnumerable<string> variantKeys)
    {
        var declined = DeclinedTransparencyRepairs();
        var before = declined.Count;
        declined.UnionWith(variantKeys);
        if (declined.Count == before) return;
        SetNormalMapSetting(DeclinedTransparencySetting, JsonSerializer.Serialize(declined.Order(StringComparer.Ordinal)));
    }

    private HashSet<string> DeclinedTransparencyRepairs() =>
        ReadList(DeclinedTransparencySetting).ToHashSet(StringComparer.Ordinal);

    /// <summary>Deletes older builds that have an updated one, with the files nothing else uses. Each updated build is
    /// checked again first, and one that is missing or damaged keeps its older build. The pack folders in use hold
    /// their own links, so a game goes on reading the older files until its pack is prepared again.</summary>
    public SupersededBuildDeletion DeleteSupersededBuilds(IReadOnlyCollection<SupersededBuild> builds)
    {
        if (builds.Count == 0) return new(0, 0, 0);
        if (CumulativeBatchWorkspace.HasActiveBatch(Root))
            throw new InvalidOperationException("Stop or finish the current enhancement before removing older textures.");
        using var lease = AcquireSerializedWrite();
        var asked = builds.Select(build => build.VariantKey).ToHashSet(StringComparer.Ordinal);
        var known = ReadVerifiedObjects();
        var intact = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Intact(string sha) => intact.TryGetValue(sha, out var whole)
            ? whole
            : intact[sha] = IntactObject(sha, known) is not null;
        var deleting = SupersededBuilds().Where(build => asked.Contains(build.VariantKey) &&
            build.CurrentReportSha256 is not null && Intact(build.CurrentObjectSha256) && Intact(build.CurrentReportSha256)).ToArray();
        var objects = UnreferencedObjects(deleting.Select(build =>
            (build.VariantKey, build.ObjectSha256, build.ReportSha256, (long?)build.OutputBytes)).ToArray());
        using (var transaction = BeginSerializedWrite())
        {
            foreach (var build in deleting)
            {
                ExecuteInTransaction(transaction, """
                    UPDATE active_built_recipes SET variant_key=$current WHERE variant_key=$key;
                    UPDATE preferred_built_variants SET variant_key=$current WHERE variant_key=$key;
                    DELETE FROM built_dat_variants WHERE variant_key=$key;
                    """, ("$key", build.VariantKey), ("$current", build.CurrentKey));
            }
            ForgetObjects(transaction, objects);
            transaction.Commit();
        }
        var (deleted, bytes) = DeleteObjectFiles(objects);
        return new SupersededBuildDeletion(deleting.Length, deleted, bytes);
    }

    private bool StoredWhole(string sha, long bytes) => new FileInfo(ObjectPath(sha)) is { Exists: true } file && file.Length == bytes;

    private List<SavedBuild> SavedBuilds()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT variant_key,source_dat_sha256,object_sha256,json_extract(provenance_json,'$.reportSha256'),
              json_extract(provenance_json,'$.recipeId'),COALESCE(json_extract(provenance_json,'$.modelRecipeId'),$defaultRecipes),
              COALESCE(json_extract(provenance_json,'$.policyMode'),'default'),
              json_extract(provenance_json,'$.policyProfileSha256'),json_extract(provenance_json,'$.alphaRecipe'),
              json_extract(provenance_json,'$.restorationRecipe'),
              json_extract(provenance_json,'$.compatibilityEvidence.facts.outputBytes'),
              json_extract(provenance_json,'$.compatibilityEvidence.version')
            FROM built_dat_variants
            WHERE validation_schema=1 AND json_valid(provenance_json) AND length(object_sha256)=64
              AND json_extract(provenance_json,'$.recipeId') IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$defaultRecipes", EnhanceRecipes.DefaultIdentity);
        using var reader = command.ExecuteReader();
        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
        var builds = new List<SavedBuild>();
        while (reader.Read())
        {
            var report = Text(3);
            builds.Add(new SavedBuild(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                report?.Length == 64 ? report : null, reader.GetString(4), reader.GetString(5), reader.GetString(6), Text(7),
                Text(8), Text(9), reader.IsDBNull(10) ? -1 : reader.GetInt64(10),
                !reader.IsDBNull(11) && reader.GetInt64(11) == 1));
        }
        return builds;
    }

    /// <summary>Where each game file is, by content; enabled games first. Reading one never changes it, so a
    /// disabled game's copy will do.</summary>
    private Dictionary<string, List<(string LocationId, string GameRoot, string RelativePath, string Path)>> GameFilesBySha256()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT d.sha256,d.location_id,l.game_root,d.relative_path
            FROM installation_inventory d JOIN locations l ON l.id=d.location_id
            WHERE d.exists_on_disk=1 AND d.sha256 IN (SELECT source_dat_sha256 FROM built_dat_variants)
            ORDER BY l.enabled DESC,d.location_id,d.relative_path;
            """;
        using var reader = command.ExecuteReader();
        var files = new Dictionary<string, List<(string, string, string, string)>>(StringComparer.OrdinalIgnoreCase);
        var roots = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var root = reader.GetString(2);
            if (!roots.TryGetValue(root, out var exists)) roots[root] = exists = Directory.Exists(root);
            if (!exists) continue;
            var relative = reader.GetString(3);
            if (!files.TryGetValue(reader.GetString(0), out var places)) files[reader.GetString(0)] = places = [];
            places.Add((reader.GetString(1), root, relative,
                Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar))));
        }
        return files;
    }
}

/// <summary>Update textures (GitHub #13): rewrites the transparency of every saved DAT from before the fix, then
/// removes the older builds. Each finished DAT is saved at once, so stopping or a crash only leaves the rest for later.</summary>
public sealed class TransparencyRepairRunner(FederatedLibrary library, ICumulativeEnhancementWorker worker, int batchSize = 64)
{
    private const long SpaceReserve = 1L << 30;

    /// <summary>Free space on the Library's drive, or null when it can't be asked (a network folder). Tests replace it.</summary>
    internal Func<long?> FreeSpace { get; init; } = () =>
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(library.Root)!).AvailableFreeSpace;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    };

    public async Task<TransparencyRepairResult> UpdateAsync(IReadOnlyList<TransparencyRepairItem> items,
        IProgress<LibraryProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        int updated = 0, declined = 0, failed = 0, seen = 0, crashedInARow = 0;
        string? lastError = null;
        TransparencyRepairResult Result(bool stopped = false, bool outOfSpace = false, string? error = null) =>
            new(updated, declined, failed, stopped, outOfSpace, error);
        // One worker call takes one game and one Detail and Color; the rest keeps each path unique within a batch.
        var batches = items.GroupBy(item => (item.Source.LocationId, item.Source.RecipeId, item.Source.PolicyMode, item.ModelRecipeId))
            .SelectMany(group => group.Chunk(batchSize));
        foreach (var batch in batches)
        {
            if (cancellationToken.IsCancellationRequested) return Result(stopped: true);
            // Each file is written twice, in the batch folder and in the Library.
            if (FreeSpace() is { } free && free < SpaceReserve + 2 * batch.Sum(item => item.OutputBytes))
                return Result(outOfSpace: true);
            var done = seen;
            seen += batch.Length;
            progress?.Report(new LibraryProgress("repair", done, items.Count, "Updating saved textures."));
            try
            {
                var (batchUpdated, refused) = await UpdateBatchAsync(batch, new BatchProgress(progress, done, items.Count), cancellationToken);
                updated += batchUpdated;
                declined += refused.Length;
                failed += batch.Length - batchUpdated - refused.Length;
                library.RememberDeclinedTransparencyRepairs(refused);
                crashedInARow = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Result(stopped: true);
            }
            catch (Exception error) when (CumulativeEnhancementRunner.IsDiskFull(error))
            {
                return Result(outOfSpace: true);
            }
            catch (Exception error)
            {
                // The files are as they were, so the next update tries them again.
                failed += batch.Length;
                lastError = error.Message;
                if (++crashedInARow == 3) return Result(error: lastError);
            }
        }
        progress?.Report(new LibraryProgress("repair", items.Count, items.Count, "Updating saved textures."));
        return Result(error: failed > 0 ? lastError : null);
    }

    /// <summary>Deletes the builds that updated ones replace, once their normal maps are kept for the new files. Throws,
    /// with nothing deleted, when the maps can't be kept.</summary>
    public async Task<SupersededBuildDeletion> RemoveSupersededAsync(IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var builds = library.SupersededBuilds();
        if (builds.Count == 0) return new(0, 0, 0);
        await worker.CarryOverNormalMapsAsync(
            library.NormalMapRoot,
            builds.Where(build => !build.ObjectSha256.Equals(build.CurrentObjectSha256, StringComparison.OrdinalIgnoreCase)).ToArray(),
            Path.Combine(library.Root, "runtime", "controls", $"keep-maps-{Guid.NewGuid():N}.json"),
            progress, cancellationToken);
        return library.DeleteSupersededBuilds(builds);
    }

    private async Task<(int Updated, string[] Refused)> UpdateBatchAsync(TransparencyRepairItem[] items,
        IProgress<WorkerProgressEvent> progress, CancellationToken cancellationToken)
    {
        using var batch = CumulativeBatchWorkspace.Create(library.Root, items[0].Source.LocationId, items[0].GameRoot,
            items.Select(item => item.Source).ToArray());
        var byPath = items.ToDictionary(item => DatCatalog.NormalizeRelativePath(item.Source.RelativePath), StringComparer.OrdinalIgnoreCase);
        TransparencyRepairItem Item(JobManifest manifest) => byPath[DatCatalog.NormalizeRelativePath(manifest.SourceRelativePath)];
        var results = await worker.RepairAlphaManyAsync(
            batch.Manifests.Select(manifest => new AlphaRepairRequest(manifest, Item(manifest).Saved)).ToArray(),
            Path.Combine(batch.WorkspacePath, "logs", "repair-alpha-many.json"), items[0].Source.RecipeId, progress, cancellationToken);
        var refused = new List<string>();
        var updated = 0;
        foreach (var result in results)
        {
            var item = Item(result.Manifest);
            if (!result.Completed || !File.Exists(result.ReportPath))
            {
                // (a file that couldn't be opened just now, "[Errno 13]", is no verdict on the DAT)
                if (result.Error?.Contains("[Errno", StringComparison.Ordinal) != true) refused.Add(item.VariantKey);
                continue;
            }
            try
            {
                await library.RegisterTransparencyRepairAsync(item, result.ReportPath!, result.Manifest.Id, cancellationToken);
                updated++;
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or FileNotFoundException)
            {
                refused.Add(item.VariantKey);
            }
        }
        return (updated, refused.ToArray());
    }

    private sealed class BatchProgress(IProgress<LibraryProgress>? progress, int done, int total) : IProgress<WorkerProgressEvent>
    {
        public void Report(WorkerProgressEvent value)
        {
            if (value.Type.Equals("batch-progress", StringComparison.OrdinalIgnoreCase))
                progress?.Report(new LibraryProgress("repair", Math.Min(total, done + (value.Current ?? 0)), total, value.Message));
        }
    }
}
