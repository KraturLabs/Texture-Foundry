using System.Text.Json;
using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public sealed class PackProjectStore
{
    private readonly List<string> _migrationWarnings = [];
    private readonly List<string> _loadWarnings = [];
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly object _batchSync = new();
    private readonly object _projectIoSync = new();
    private readonly HashSet<string> _invalidPrimaryManifests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _deferredProjectWrites = new(StringComparer.Ordinal);

    public PackProjectStore(string projectRoot, string? projectsRoot = null)
    {
        ProjectRoot = Path.GetFullPath(projectRoot);
        ProjectsRoot = projectsRoot is null ? Path.Combine(ProjectRoot, "work", "app-projects") : Path.GetFullPath(projectsRoot);
        LegacyJobsRoot = Path.Combine(ProjectRoot, "work", "app-jobs");
        Directory.CreateDirectory(ProjectsRoot);
        MigrateLegacyJobsIfNeeded();
    }

    public string ProjectRoot { get; }
    public string ProjectsRoot { get; }
    public string LegacyJobsRoot { get; }
    public IReadOnlyList<string> LoadWarnings => _migrationWarnings.Concat(_loadWarnings).ToArray();

    public PackProject Create(string name, string gameRootPath)
    {
        name = name.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Give the project a short name.", nameof(name));
        }

        var gameRoot = Path.GetFullPath(gameRootPath.Trim());
        if (!Directory.Exists(gameRoot))
        {
            throw new DirectoryNotFoundException($"The game root does not exist: {gameRoot}");
        }

        var now = DateTimeOffset.UtcNow;
        var id = CreateId(now, name);
        var workspace = Path.Combine(ProjectsRoot, id);
        Directory.CreateDirectory(Path.Combine(workspace, "entries"));
        Directory.CreateDirectory(Path.Combine(workspace, "artifacts"));
        Directory.CreateDirectory(Path.Combine(workspace, "logs"));

        var project = new PackProject
        {
            Id = id,
            Name = name,
            GameRootPath = gameRoot,
            WorkspacePath = workspace,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        Save(project);
        return project;
    }

    public PackProject CreateImported(
        string name,
        string gameRootPath,
        string portableId,
        string? historicalAppearance,
        IReadOnlyList<PortableImportEntry> entries)
    {
        name = name.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80)
        {
            throw new ArgumentException("Give the imported project a name of 80 characters or fewer.", nameof(name));
        }
        if (entries.Count == 0)
        {
            throw new ArgumentException("An imported project must contain at least one DAT.", nameof(entries));
        }
        if (entries.Select(entry => entry.SourceRelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
        {
            throw new InvalidDataException("An imported project repeats a ROM-relative DAT path.");
        }
        var gameRoot = Path.GetFullPath(gameRootPath.Trim());
        if (!Directory.Exists(gameRoot))
        {
            throw new DirectoryNotFoundException($"The game root does not exist: {gameRoot}");
        }

        var now = DateTimeOffset.UtcNow;
        var id = CreateId(now, name);
        var workspace = Path.Combine(ProjectsRoot, id);
        var project = new PackProject
        {
            Id = id,
            Name = name,
            GameRootPath = gameRoot,
            WorkspacePath = workspace,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            ImportedPortableId = portableId,
            ImportedHistoricalAppearance = historicalAppearance,
            Entries = entries.Select((entry, index) => new PackEntry
            {
                EntryId = $"e-import-{index + 1:D3}",
                SourceDatPath = entry.SourceDatPath,
                SourceRelativePath = entry.SourceRelativePath,
                SourceBytes = entry.SourceBytes,
                SourceSha256 = entry.SourceSha256,
                WorkspacePath = Path.Combine(workspace, "entries", $"e-import-{index + 1:D3}"),
                AddedAtUtc = now,
                RequestedVariant = entry.HistoricalRequestedVariant ?? BuildVariants.Enhanced4XSinglePass,
                PendingTextureIntents = entry.PendingTextureIntents.ToList(),
                SourceFreshness = SourceFreshnessStatus.Current,
                AddedManually = true,
                SourceFreshnessSummary = "Source hash matches portable metadata. Scan is still required.",
                Stages = CreateInitialStages(now),
            }).ToList(),
        };
        Directory.CreateDirectory(Path.Combine(workspace, "artifacts"));
        Directory.CreateDirectory(Path.Combine(workspace, "logs"));
        foreach (var entry in project.Entries)
        {
            Directory.CreateDirectory(Path.Combine(entry.WorkspacePath, "artifacts"));
            Directory.CreateDirectory(Path.Combine(entry.WorkspacePath, "logs"));
        }
        Save(project);
        foreach (var entry in project.Entries)
        {
            WriteEntryJobManifest(project, entry);
        }
        return project;
    }

    /// <param name="knownSourceSha256">
    /// A hash the caller already established for this exact file. When supplied it is trusted instead
    /// of re-reading the DAT; Analyze re-verifies it against the bytes it reads before any work runs.
    /// </param>
    public PackEntry AddEntry(PackProject project, string sourceDatPath, string? knownSourceSha256 = null)
    {
        var sourcePath = ValidateSourcePath(project.GameRootPath, sourceDatPath, out var relativePath);
        if (project.Entries.Any(entry => entry.SourceRelativePath.Equals(
                relativePath,
                StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"This project already contains {relativePath}. Duplicate ROM paths are not allowed.");
        }

        var now = DateTimeOffset.UtcNow;
        var entryId = $"e-{now:HHmmss}-{Guid.NewGuid():N}"[..17];
        var workspace = Path.Combine(project.WorkspacePath, "entries", entryId);
        Directory.CreateDirectory(Path.Combine(workspace, "artifacts"));
        Directory.CreateDirectory(Path.Combine(workspace, "logs"));

        var entry = new PackEntry
        {
            EntryId = entryId,
            SourceDatPath = sourcePath,
            SourceRelativePath = relativePath,
            SourceBytes = new FileInfo(sourcePath).Length,
            SourceSha256 = knownSourceSha256 ?? FileHash.Sha256(sourcePath),
            WorkspacePath = workspace,
            AddedAtUtc = now,
            SourceFreshness = SourceFreshnessStatus.Current,
            SourceFreshnessSummary = "Source hash matches the project manifest.",
            Stages = CreateInitialStages(now),
        };
        project.Entries.Add(entry);
        InvalidateProjectApproval(project);
        InvalidateProjectBuild(project);
        // Inside a checkpoint batch the per-entry job manifest is the durable record, so the
        // whole-project manifest is written once at the end instead of once per added entry.
        if (!ProjectWriteDeferred(project))
        {
            Save(project);
        }
        WriteEntryJobManifest(project, entry);
        return entry;
    }

    /// <summary>
    /// Applies a whole collection choice in one validated batch. Every path is checked against the
    /// matching client catalog, the game root, the current source state, the workflow status, and the
    /// project's duplicate rule before anything is written. A failed check leaves the project untouched.
    /// </summary>
    public CollectionApplyResult ApplyCollectionSelection(
        PackProject project,
        DatCatalog catalog,
        IEnumerable<string> collectionIds,
        IProgress<CollectionApplyProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(catalog);
        lock (project)
        {
            return ApplyCollectionSelectionCore(project, catalog, collectionIds, progress);
        }
    }

    private CollectionApplyResult ApplyCollectionSelectionCore(
        PackProject project,
        DatCatalog catalog,
        IEnumerable<string> collectionIds,
        IProgress<CollectionApplyProgress>? progress)
    {
        EnsureCatalogMatchesProject(project, catalog);

        var plan = DatCollectionResolver.Plan(project, catalog, collectionIds);
        if (plan.UnknownCollectionIds.Count > 0)
        {
            throw new InvalidDataException(
                "This catalog does not contain " + string.Join(", ", plan.UnknownCollectionIds) +
                ". Rebuild the catalog for this client before choosing that collection.");
        }
        var now = DateTimeOffset.UtcNow;
        var prepared = new List<PackEntry>();
        var removingIds = plan.EntryIdsToRemove.ToHashSet(StringComparer.Ordinal);
        var existingByPath = project.Entries
            .Where(entry => !removingIds.Contains(entry.EntryId))
            .ToDictionary(
            entry => DatCatalog.NormalizeRelativePath(entry.SourceRelativePath),
            StringComparer.OrdinalIgnoreCase);
        var existingChecks = new List<(string RelativePath, PackEntry Entry, string SourcePath)>();
        foreach (var relativePath in plan.EffectivePaths)
        {
            if (!existingByPath.TryGetValue(relativePath, out var existing))
            {
                continue;
            }
            var validated = ValidateSourcePath(project.GameRootPath, existing.SourceDatPath, out var normalized);
            if (!normalized.Equals(relativePath, StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(validated).Length != existing.SourceBytes)
            {
                throw new InvalidDataException(
                    $"{relativePath} no longer matches the source hash stored by this project. " +
                    "No collections were changed; re-scan or restore the original DAT first.");
            }
            existingChecks.Add((relativePath, existing, validated));
        }
        var existingHashes = HashFiles(
            existingChecks.Select(check => check.SourcePath).ToArray(),
            (completed, total) => progress?.Report(new CollectionApplyProgress(
                $"Verifying DATs already in the project… {completed:N0} of {total:N0}", completed, total)));
        for (var index = 0; index < existingChecks.Count; index++)
        {
            var check = existingChecks[index];
            if (!existingHashes[index].Equals(check.Entry.SourceSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"{check.RelativePath} no longer matches the source hash stored by this project. " +
                    "No collections were changed; re-scan or restore the original DAT first.");
            }
        }
        var claimed = project.Entries
            .Select(entry => entry.SourceRelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usedEntryIds = project.Entries
            .Select(entry => entry.EntryId)
            .ToHashSet(StringComparer.Ordinal);
        var additions = new List<(string RelativePath, string SourcePath, long SourceBytes, string EntryId)>();
        foreach (var relativePath in plan.PathsToAdd)
        {
            if (!catalog.TryGetEntry(relativePath, out var catalogEntry))
            {
                throw new InvalidDataException(
                    $"{relativePath} is listed by a collection but is missing from the catalog. Rebuild the catalog.");
            }
            // Re-runs the catalog's containment, existence, size and workflow-status checks.
            var sourcePath = catalog.ResolveSourcePath(catalogEntry);
            var validated = ValidateSourcePath(project.GameRootPath, sourcePath, out var normalized);
            if (!claimed.Add(normalized))
            {
                throw new InvalidOperationException(
                    $"This project already contains {normalized}. Duplicate ROM paths are not allowed.");
            }
            string entryId;
            do
            {
                entryId = $"c-{now:HHmmss}-{Guid.NewGuid():N}"[..17];
            }
            while (!usedEntryIds.Add(entryId));
            additions.Add((normalized, validated, new FileInfo(validated).Length, entryId));
        }
        var additionHashes = HashFiles(
            additions.Select(addition => addition.SourcePath).ToArray(),
            (completed, total) => progress?.Report(new CollectionApplyProgress(
                $"Verifying new DATs… {completed:N0} of {total:N0}", completed, total)));
        for (var index = 0; index < additions.Count; index++)
        {
            var addition = additions[index];
            prepared.Add(new PackEntry
            {
                EntryId = addition.EntryId,
                SourceDatPath = addition.SourcePath,
                SourceRelativePath = addition.RelativePath,
                SourceBytes = addition.SourceBytes,
                SourceSha256 = additionHashes[index],
                WorkspacePath = Path.Combine(project.WorkspacePath, "entries", addition.EntryId),
                AddedAtUtc = now,
                AddedManually = false,
                SourceFreshness = SourceFreshnessStatus.Current,
                SourceFreshnessSummary = "Source hash matches the project manifest.",
                Stages = CreateInitialStages(now),
            });
        }

        var removedIds = plan.EntryIdsToRemove.ToHashSet(StringComparer.Ordinal);
        var removed = project.Entries.Where(entry => removedIds.Contains(entry.EntryId)).ToArray();
        var createdDirectories = new ConcurrentBag<string>();
        try
        {
            var completed = 0;
            Parallel.ForEach(prepared, entry =>
            {
                Directory.CreateDirectory(Path.Combine(entry.WorkspacePath, "artifacts"));
                Directory.CreateDirectory(Path.Combine(entry.WorkspacePath, "logs"));
                createdDirectories.Add(entry.WorkspacePath);
                WriteEntryJobManifest(project, entry);
                ReportPeriodicProgress(
                    progress,
                    "Preparing project records",
                    Interlocked.Increment(ref completed),
                    prepared.Count);
            });
        }
        catch (Exception error)
        {
            foreach (var directory in createdDirectories.Where(Directory.Exists))
            {
                Directory.Delete(directory, recursive: true);
            }
            throw new InvalidDataException(
                "Texture Foundry could not prepare the selected DAT workspaces. The project was left unchanged.",
                error);
        }

        foreach (var entry in removed)
        {
            project.Entries.Remove(entry);
        }
        project.Entries.AddRange(prepared);
        project.Collections.Clear();
        project.Collections.AddRange(
            DatCollectionResolver.BuildSelections(catalog, plan.CollectionIds, now));
        if (plan.ChangesAnything)
        {
            InvalidateProjectApproval(project);
            InvalidateProjectBuild(project);
        }
        progress?.Report(new CollectionApplyProgress("Saving the project selection…", 0, 0));
        Save(project);
        progress?.Report(new CollectionApplyProgress(
            $"Added {prepared.Count:N0} DATs to the project.", prepared.Count, prepared.Count));
        return new CollectionApplyResult(
            prepared.Count,
            removed.Length,
            project.Entries.Count,
            plan.CollectionIds);
    }

    private static string[] HashFiles(
        IReadOnlyList<string> paths,
        Action<int, int> reportProgress)
    {
        if (paths.Count == 0)
        {
            return [];
        }
        var hashes = new string[paths.Count];
        var errors = new ConcurrentQueue<(string Path, Exception Error)>();
        var completed = 0;
        Parallel.For(
            0,
            paths.Count,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) },
            index =>
            {
                try
                {
                    hashes[index] = FileHash.Sha256(paths[index]);
                }
                catch (Exception error)
                {
                    errors.Enqueue((paths[index], error));
                }
                ReportPeriodicProgress(
                    reportProgress,
                    Interlocked.Increment(ref completed),
                    paths.Count);
            });
        if (errors.TryDequeue(out var failure))
        {
            throw new InvalidDataException(
                $"Could not verify {failure.Path}: {failure.Error.Message}",
                failure.Error);
        }
        return hashes;
    }

    private static void ReportPeriodicProgress(
        Action<int, int> reportProgress,
        int completed,
        int total)
    {
        if (completed == total || completed % 100 == 0)
        {
            reportProgress(completed, total);
        }
    }

    private static void ReportPeriodicProgress(
        IProgress<CollectionApplyProgress>? progress,
        string action,
        int completed,
        int total)
    {
        if (completed == total || completed % 100 == 0)
        {
            progress?.Report(new CollectionApplyProgress(
                $"{action}… {completed:N0} of {total:N0}", completed, total));
        }
    }

    public CollectionSelectionPlan PlanCollectionSelection(
        PackProject project,
        DatCatalog catalog,
        IEnumerable<string> collectionIds)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(catalog);
        EnsureCatalogMatchesProject(project, catalog);
        return DatCollectionResolver.Plan(project, catalog, collectionIds);
    }

    private static void EnsureCatalogMatchesProject(PackProject project, DatCatalog catalog)
    {
        var projectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.GameRootPath));
        if (!catalog.GameRoot.Equals(projectRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"This catalog was scanned from {catalog.GameRoot}, but the project targets {projectRoot}. " +
                "Build a catalog for this client; a catalog from another client is never used.");
        }
    }

    public PackEntry RemoveEntry(PackProject project, string entryId)
    {
        var entry = Entry(project, entryId);
        var supplyingCollections = project.Collections
            .Where(selection => selection.MemberRelativePaths.Any(path =>
                path.Equals(entry.SourceRelativePath, StringComparison.OrdinalIgnoreCase)))
            .Select(selection => selection.Label)
            .OrderBy(label => label, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        if (supplyingCollections.Length > 0)
        {
            throw new InvalidOperationException(
                $"{entry.SourceRelativePath} is supplied by the selected collection" +
                (supplyingCollections.Length == 1 ? " " : "s ") +
                string.Join(", ", supplyingCollections) +
                ". Change the collection selection instead of removing this DAT individually.");
        }
        project.Entries.Remove(entry);
        InvalidateProjectApproval(project);
        InvalidateProjectBuild(project);
        Save(project);
        return entry;
    }

    public IReadOnlyList<PackProject> LoadAll(bool includeArchived = false)
    {
        if (!Directory.Exists(ProjectsRoot))
        {
            return [];
        }

        _loadWarnings.Clear();
        var projects = new List<PackProject>();
        // A project workspace is one immediate child. Generated exports, diagnostics, and entry
        // artifacts may also contain project.json-shaped files and must never become projects.
        foreach (var workspace in Directory.EnumerateDirectories(ProjectsRoot, "*", SearchOption.TopDirectoryOnly))
        {
            var path = Path.Combine(workspace, "project.json");
            if (!File.Exists(path))
            {
                continue;
            }
            if (TryReadProject(path, out var project, out var primaryError))
            {
                PersistAutomaticRecovery(project!, path);
                if (includeArchived || !project!.IsArchived)
                {
                    projects.Add(project!);
                }
                continue;
            }

            var backupPath = ProjectBackupPath(path);
            if (File.Exists(backupPath) && TryReadProject(backupPath, out project, out _))
            {
                lock (_projectIoSync)
                {
                    _invalidPrimaryManifests.Add(Path.GetFullPath(path));
                }
                PersistAutomaticRecovery(project!, backupPath);
                if (includeArchived || !project!.IsArchived)
                {
                    projects.Add(project!);
                }
                _loadWarnings.Add(
                    $"Recovered project '{path}' from its last known-good metadata backup because " +
                    $"the current manifest could not be read: {primaryError!.Message}");
                continue;
            }

            _loadWarnings.Add($"Skipped unreadable project '{path}': {primaryError!.Message}");
        }
        return projects.OrderByDescending(project => project.UpdatedAtUtc).ToArray();
    }

    private void PersistAutomaticRecovery(PackProject project, string loadedManifestPath)
    {
        var marker = EntryCheckpointBatchMarker(project);
        var checkpointed = File.Exists(marker)
            ? ReconcileEntryCheckpoints(project, File.GetLastWriteTimeUtc(loadedManifestPath))
            : [];
        var interrupted = RecoverInterruptedEntries(project);
        var changed = checkpointed.Concat(interrupted).Distinct().ToArray();
        if (changed.Length == 0)
        {
            if (File.Exists(marker))
            {
                File.Delete(marker);
            }
            return;
        }
        Save(project);
        foreach (var entry in changed)
        {
            WriteEntryJobManifest(project, entry);
        }
        if (File.Exists(marker))
        {
            File.Delete(marker);
        }
    }

    private IReadOnlyList<PackEntry> ReconcileEntryCheckpoints(PackProject project, DateTime newerThanUtc)
    {
        var changed = new List<PackEntry>();
        foreach (var entry in project.Entries)
        {
            var path = Path.Combine(entry.WorkspacePath, "job.json");
            if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) <= newerThanUtc)
            {
                continue;
            }
            try
            {
                var job = JsonSerializer.Deserialize<JobManifest>(File.ReadAllText(path), _jsonOptions)
                    ?? throw new InvalidDataException($"Entry checkpoint is empty: {path}");
                if (!job.Id.Equals($"{project.Id}-{entry.EntryId}", StringComparison.Ordinal) ||
                    !DatCatalog.NormalizeRelativePath(job.SourceRelativePath).Equals(
                        DatCatalog.NormalizeRelativePath(entry.SourceRelativePath), StringComparison.OrdinalIgnoreCase) ||
                    !job.SourceSha256.Equals(entry.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                    job.SourceBytes != entry.SourceBytes)
                {
                    throw new InvalidDataException($"Entry checkpoint identity does not match {entry.SourceRelativePath}.");
                }
                entry.Stages.Clear();
                entry.Stages.AddRange(job.Stages
                    .Where(stage => stage.Name is "Setup" or "Analyze" or "Process" or "Review" or "Build")
                    .Select(CloneStage));
                entry.CurrentStage = job.CurrentStage == "Install" ? "Build" : job.CurrentStage;
                entry.AnalysisReportPath = job.AnalysisReportPath;
                entry.ProcessReportPath = job.ProcessReportPath;
                entry.ReviewGalleryPath = job.ReviewGalleryPath;
                entry.ReviewDecisionsPath = job.ReviewDecisionsPath;
                entry.BuildReportPath = job.BuildReportPath;
                entry.BuiltPackRoot = job.BuiltPackRoot;
                entry.BuiltVariant = job.BuiltVariant;
                entry.LastError = job.LastError;
                changed.Add(entry);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or IOException or
                                               NotSupportedException)
            {
                _loadWarnings.Add($"Ignored an invalid checkpoint for {entry.SourceRelativePath}: {error.Message}");
            }
        }
        return changed;
    }

    /// <summary>
    /// Imports durable per-DAT checkpoints after a user-requested cancellation, then changes the
    /// one interrupted Running entry back to Ready. The surrounding batch writes the project once.
    /// </summary>
    public int RecoverEntryCheckpoints(PackProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var checkpointed = ReconcileEntryCheckpoints(project, DateTime.MinValue);
        var interrupted = RecoverInterruptedEntries(project);
        return checkpointed.Concat(interrupted).Distinct().Count();
    }

    /// <summary>
    /// Applies the compact successful batch report already loaded in memory. Individual job files
    /// remain durable crash checkpoints, but a normal completion does not reopen and deserialize
    /// every checkpoint before the project-wide save.
    /// </summary>
    public void ApplyAnalysisBatchResults(
        PackProject project,
        IReadOnlyList<AnalysisBatchWorkerResult> results)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(results);
        var entries = project.Entries.ToDictionary(
            entry => DatCatalog.NormalizeRelativePath(entry.SourceRelativePath),
            StringComparer.OrdinalIgnoreCase);
        foreach (var result in results)
        {
            var relativePath = DatCatalog.NormalizeRelativePath(result.Manifest.SourceRelativePath);
            if (!entries.TryGetValue(relativePath, out var entry))
            {
                throw new InvalidDataException($"The scan batch returned an unknown project DAT: {relativePath}");
            }

            ResetStages(entry, "Process", "Review", "Build");
            entry.ProcessReportPath = null;
            entry.ProcessedVariant = null;
            entry.ReviewGalleryPath = null;
            entry.ReviewDecisionsPath = null;
            ClearEntryBuild(entry);
            entry.CurrentAssetUpdateError = null;
            if (result.Completed &&
                !string.IsNullOrWhiteSpace(result.ReportPath) &&
                !string.IsNullOrWhiteSpace(result.StatusSummary))
            {
                SetCompleted(Stage(entry, "Analyze"), result.StatusSummary);
                var process = Stage(entry, "Process");
                process.Status = result.ProcessAllowed ? JobStageStatus.Ready : JobStageStatus.Blocked;
                process.Summary = result.ProcessAllowed
                    ? "Analysis passed; processing can begin."
                    : "No textures are eligible for the current proven processing path.";
                process.CompletedAtUtc = null;
                entry.AnalysisReportPath = Path.GetFullPath(result.ReportPath);
                entry.CurrentStage = result.ProcessAllowed ? "Process" : "Analyze";
                entry.LastError = null;
            }
            else
            {
                var error = result.Error ?? "The batch worker did not return a completed scan result for this DAT.";
                SetFailed(Stage(entry, "Analyze"), error);
                var process = Stage(entry, "Process");
                process.Status = JobStageStatus.Blocked;
                process.Summary = error;
                process.CompletedAtUtc = null;
                entry.CurrentStage = "Analyze";
                entry.LastError = error;
            }
        }
        if (results.Count > 0)
        {
            InvalidateProjectApproval(project);
            InvalidateProjectBuild(project);
        }
    }

    public void ApplyProcessBatchResults(
        PackProject project,
        IReadOnlyList<ProcessBatchWorkerResult> results,
        IReadOnlyDictionary<string, bool> preserveCompletedReview)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(preserveCompletedReview);
        var entries = project.Entries.ToDictionary(
            entry => DatCatalog.NormalizeRelativePath(entry.SourceRelativePath),
            StringComparer.OrdinalIgnoreCase);
        var invalidatesApproval = false;
        foreach (var result in results)
        {
            var relativePath = DatCatalog.NormalizeRelativePath(result.Manifest.SourceRelativePath);
            if (!entries.TryGetValue(relativePath, out var entry))
            {
                throw new InvalidDataException($"The enhance batch returned an unknown project DAT: {relativePath}");
            }
            var preserveReview = preserveCompletedReview.GetValueOrDefault(entry.EntryId);
            if (!preserveReview)
            {
                invalidatesApproval = true;
                ResetStages(entry, "Review", "Build");
                entry.ReviewDecisionsPath = null;
                ClearEntryBuild(entry);
            }
            entry.CurrentAssetUpdateError = null;
            if (result.Completed &&
                !string.IsNullOrWhiteSpace(result.ReportPath) &&
                !string.IsNullOrWhiteSpace(result.GalleryPath) &&
                !string.IsNullOrWhiteSpace(result.StatusSummary))
            {
                SetCompleted(Stage(entry, "Process"), result.StatusSummary);
                entry.ProcessReportPath = Path.GetFullPath(result.ReportPath);
                entry.ReviewGalleryPath = Path.GetFullPath(result.GalleryPath);
                entry.ProcessedVariant = result.SelectedVariant;
                entry.LastError = null;
                var review = Stage(entry, "Review");
                if (preserveReview && review.Status == JobStageStatus.Completed)
                {
                    entry.CurrentStage = Stage(entry, "Build").Status == JobStageStatus.Completed
                        ? "Build"
                        : "Review";
                }
                else
                {
                    review.Status = JobStageStatus.Ready;
                    review.Summary = "Processed textures are ready for visual review.";
                    review.CompletedAtUtc = null;
                    entry.CurrentStage = "Review";
                }
            }
            else
            {
                var error = result.Error ?? "The batch worker did not return a completed enhance result for this DAT.";
                if (preserveReview)
                {
                    SetCompleted(Stage(entry, "Process"),
                        "Finished work remains reusable. Current review update failed.");
                    entry.LastError = error;
                    entry.CurrentAssetUpdateError = error;
                    entry.CurrentStage = Stage(entry, "Review").Status == JobStageStatus.Completed
                        ? Stage(entry, "Build").Status == JobStageStatus.Completed ? "Build" : "Review"
                        : "Process";
                }
                else
                {
                    SetFailed(Stage(entry, "Process"), error);
                    Stage(entry, "Review").Status = JobStageStatus.Blocked;
                    entry.CurrentStage = "Process";
                    entry.LastError = error;
                }
            }
        }
        if (invalidatesApproval)
        {
            InvalidateProjectApproval(project);
            InvalidateProjectBuild(project);
        }
    }

    public void ApplyBuildBatchResults(
        PackProject project,
        IReadOnlyList<BuildBatchWorkerResult> results)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(results);
        var entries = project.Entries.ToDictionary(
            entry => DatCatalog.NormalizeRelativePath(entry.SourceRelativePath),
            StringComparer.OrdinalIgnoreCase);
        foreach (var result in results)
        {
            var relativePath = DatCatalog.NormalizeRelativePath(result.Manifest.SourceRelativePath);
            if (!entries.TryGetValue(relativePath, out var entry))
            {
                throw new InvalidDataException($"The build batch returned an unknown project DAT: {relativePath}");
            }
            if (result.Completed &&
                !string.IsNullOrWhiteSpace(result.ReportPath) &&
                !string.IsNullOrWhiteSpace(result.PackRoot) &&
                !string.IsNullOrWhiteSpace(result.Variant) &&
                !string.IsNullOrWhiteSpace(result.StatusSummary))
            {
                SetCompleted(Stage(entry, "Build"), result.StatusSummary);
                entry.BuildReportPath = Path.GetFullPath(result.ReportPath);
                entry.BuiltPackRoot = Path.GetFullPath(result.PackRoot);
                entry.BuiltVariant = result.Variant;
                entry.CurrentStage = "Build";
                entry.LastError = null;
            }
            else
            {
                var error = result.Error ?? "The batch worker did not return a completed build for this DAT.";
                SetFailed(Stage(entry, "Build"), error);
                ClearEntryBuild(entry);
                entry.CurrentStage = "Build";
                entry.LastError = error;
            }
        }
        if (results.Count > 0)
        {
            InvalidateProjectBuild(project);
        }
    }

    /// <summary>
    /// A process can disappear without receiving a Stop click. Completed DATs are already durable;
    /// only the entry left Running is returned to Ready so the next run can retry or reuse its
    /// independently validated cache artifacts.
    /// </summary>
    internal static IReadOnlyList<PackEntry> RecoverInterruptedEntries(PackProject project)
    {
        var recovered = new List<PackEntry>();
        foreach (var entry in project.Entries)
        {
            var running = entry.Stages.FirstOrDefault(stage => stage.Status == JobStageStatus.Running);
            if (running is null)
            {
                continue;
            }
            running.Status = JobStageStatus.Ready;
            running.Summary = running.Name switch
            {
                "Analyze" => "The previous Scan ended while checking this DAT. It is ready to retry.",
                "Process" => "The previous Enhance run ended on this DAT. Verified cached work will be reused when possible.",
                "Build" => "The previous build ended on this DAT. It is ready to rebuild safely.",
                _ => "The previous run ended during this step. It is ready to retry.",
            };
            running.CompletedAtUtc = null;
            entry.CurrentStage = running.Name;
            entry.LastError = null;
            entry.CurrentAssetUpdateError = null;
            recovered.Add(entry);
        }
        return recovered;
    }

    public void Rename(PackProject project, string name)
    {
        name = name.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Give the project a short name.", nameof(name));
        }
        if (name.Length > 80)
        {
            throw new ArgumentException("Keep the project name to 80 characters or fewer.", nameof(name));
        }

        project.Name = name;
        Save(project);
    }

    public void RetargetGameRoot(PackProject project, string gameRootPath)
    {
        if (project.InstalledActive)
        {
            throw new InvalidOperationException(
                "This project is recorded as active in XIPivot. Activate a different overlay before changing its game installation.");
        }

        var gameRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRootPath.Trim()));
        if (!Directory.Exists(gameRoot))
        {
            throw new DirectoryNotFoundException($"The game root does not exist: {gameRoot}");
        }
        if (gameRoot.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.GameRootPath)),
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var replacements = new List<(PackEntry Entry, string SourcePath)>();
        foreach (var entry in project.Entries)
        {
            var relative = PortableProjectTransfer.NormalizePortableRelativePath(entry.SourceRelativePath);
            var sourcePath = Path.GetFullPath(Path.Combine(
                gameRoot,
                relative.Replace('/', Path.DirectorySeparatorChar)));
            PathGuard.EnsureInside(
                sourcePath,
                gameRoot,
                $"The recorded DAT path escaped the selected game root: {entry.SourceRelativePath}");
            if (!File.Exists(sourcePath))
            {
                throw new FileNotFoundException(
                    $"The selected game installation does not contain {entry.SourceRelativePath}.",
                    sourcePath);
            }
            var info = new FileInfo(sourcePath);
            if (info.Length != entry.SourceBytes || !FileHash.Sha256(sourcePath).Equals(
                    entry.SourceSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"The selected game installation has a different {entry.SourceRelativePath}. " +
                    "Create a separate project for this client so its own DAT can be scanned and reviewed.");
            }
            replacements.Add((entry, sourcePath));
        }

        project.GameRootPath = gameRoot;
        foreach (var (entry, sourcePath) in replacements)
        {
            entry.SourceDatPath = sourcePath;
            entry.SourceFreshness = SourceFreshnessStatus.Current;
            entry.SourceFreshnessSummary = "Source hash matches the project manifest at the selected game installation.";
        }
        project.InstallReportPath = null;
        project.InstalledPackRoot = null;
        project.InstalledOverlayName = null;
        project.InstalledActive = false;
        project.LastInstallError = null;
        project.LastError = null;
        Save(project);
        foreach (var entry in project.Entries)
        {
            WriteEntryJobManifest(project, entry);
        }
    }

    public void SetArchived(PackProject project, bool archived)
    {
        project.IsArchived = archived;
        Save(project);
    }

    public void Save(PackProject project)
    {
        project.UpdatedAtUtc = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(project.WorkspacePath);
        WriteProject(project);
    }

    /// <summary>
    /// During a large batch, per-entry job manifests are durable checkpoints and the large project
    /// manifest is written once when the batch ends. A forced close is recovered from newer entry
    /// checkpoints on the next load.
    /// </summary>
    public IDisposable BeginEntryCheckpointBatch(PackProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var createMarker = false;
        lock (_batchSync)
        {
            createMarker = _deferredProjectWrites.GetValueOrDefault(project.Id) == 0;
            _deferredProjectWrites[project.Id] = _deferredProjectWrites.GetValueOrDefault(project.Id) + 1;
        }
        if (createMarker)
        {
            AtomicJsonFile.Write(
                EntryCheckpointBatchMarker(project),
                new
                {
                    schemaVersion = 1,
                    projectId = project.Id,
                    startedAtUtc = DateTimeOffset.UtcNow,
                },
                _jsonOptions);
        }
        return new EntryCheckpointBatch(this, project);
    }

    private bool ProjectWriteDeferred(PackProject project)
    {
        lock (_batchSync)
        {
            return _deferredProjectWrites.GetValueOrDefault(project.Id) > 0;
        }
    }

    private void EndEntryCheckpointBatch(PackProject project)
    {
        var save = false;
        lock (_batchSync)
        {
            var remaining = _deferredProjectWrites.GetValueOrDefault(project.Id) - 1;
            if (remaining <= 0)
            {
                _deferredProjectWrites.Remove(project.Id);
                save = true;
            }
            else
            {
                _deferredProjectWrites[project.Id] = remaining;
            }
        }
        if (save)
        {
            Save(project);
            var marker = EntryCheckpointBatchMarker(project);
            if (File.Exists(marker))
            {
                File.Delete(marker);
            }
        }
    }

    private static string EntryCheckpointBatchMarker(PackProject project) =>
        Path.Combine(project.WorkspacePath, "logs", "entry-checkpoint-batch.json");

    public void ReconcileInstalledActive(PackProject project, bool active)
    {
        if (project.InstalledActive == active)
        {
            return;
        }
        project.InstalledActive = active;
        Directory.CreateDirectory(project.WorkspacePath);
        WriteProject(project);
    }

    private void WriteProject(PackProject project)
    {
        var path = Path.Combine(project.WorkspacePath, "project.json");
        lock (_projectIoSync)
        {
            var normalizedPath = Path.GetFullPath(path);
            if (File.Exists(path) && !_invalidPrimaryManifests.Contains(normalizedPath))
            {
                var backupPath = ProjectBackupPath(path);
                var temporary = $"{backupPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.Copy(path, temporary, overwrite: true);
                    File.Move(temporary, backupPath, overwrite: true);
                }
                finally
                {
                    try { File.Delete(temporary); } catch (IOException) { }
                }
            }
            AtomicJsonFile.Write(path, project, _jsonOptions);
            _invalidPrimaryManifests.Remove(normalizedPath);
        }
    }

    private bool TryReadProject(string path, out PackProject? project, out Exception? error)
    {
        try
        {
            project = JsonSerializer.Deserialize<PackProject>(File.ReadAllText(path), _jsonOptions)
                ?? throw new InvalidDataException($"Project manifest is empty: {path}");
            MigrateProjectSchema(project);
            error = null;
            return true;
        }
        catch (Exception caught) when (caught is JsonException or InvalidDataException or IOException or
                                       NotSupportedException)
        {
            project = null;
            error = caught;
            return false;
        }
    }

    /// <summary>
    /// Brings an older project manifest up to the current schema. Schema 1 predates collections:
    /// it records no collection intent, and every DAT in it was chosen by hand, so those entries stay
    /// manual and keep exactly the same effective membership and behaviour.
    /// </summary>
    public static void MigrateProjectSchema(PackProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        switch (project.SchemaVersion)
        {
            case 1:
                project.Collections.Clear();
                foreach (var entry in project.Entries)
                {
                    entry.AddedManually = true;
                }
                project.SchemaVersion = PackProject.CurrentSchemaVersion;
                break;
            case PackProject.CurrentSchemaVersion:
                break;
            default:
                throw new InvalidDataException(
                    $"Unsupported project schema {project.SchemaVersion}; expected " +
                    $"1 or {PackProject.CurrentSchemaVersion}.");
        }
    }

    private static string ProjectBackupPath(string projectPath) =>
        Path.Combine(Path.GetDirectoryName(projectPath)!, "project.previous.json");

    public async Task<IReadOnlyDictionary<string, EntrySourceCheck>> CheckAllSourcesAsync(
        PackProject project,
        CancellationToken cancellationToken = default)
    {
        var completed = new ConcurrentBag<(PackEntry entry, EntrySourceCheck check)>();
        await Parallel.ForEachAsync(
            project.Entries,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            },
            async (entry, token) => completed.Add((entry, await CheckSourceAsync(entry, token))));
        var checks = completed.ToArray();
        var changedEntries = new List<PackEntry>();
        foreach (var (entry, check) in checks)
        {
            var priorStatus = entry.SourceFreshness;
            var priorSummary = entry.SourceFreshnessSummary;
            entry.SourceFreshness = check.Status;
            entry.SourceFreshnessSummary = check.Summary;
            if (check.Status is SourceFreshnessStatus.Changed or SourceFreshnessStatus.Missing)
            {
                InvalidateEntryForSourceMismatch(project, entry, check.Summary);
            }
            else if (check.Status == SourceFreshnessStatus.Current &&
                     priorStatus is SourceFreshnessStatus.Changed or SourceFreshnessStatus.Missing)
            {
                var analyze = Stage(entry, "Analyze");
                analyze.Status = JobStageStatus.Ready;
                analyze.Summary = "Original source was restored; analyze this DAT again.";
                analyze.CompletedAtUtc = null;
                entry.CurrentStage = "Analyze";
                entry.LastError = null;
            }
            if (check.Status is SourceFreshnessStatus.Changed or SourceFreshnessStatus.Missing ||
                priorStatus != entry.SourceFreshness ||
                !string.Equals(priorSummary, entry.SourceFreshnessSummary, StringComparison.Ordinal))
            {
                changedEntries.Add(entry);
            }
        }
        if (changedEntries.Count > 0)
        {
            Save(project);
            foreach (var entry in changedEntries)
            {
                WriteEntryJobManifest(project, entry);
            }
        }
        return checks.ToDictionary(pair => pair.entry.EntryId, pair => pair.check);
    }

    public long CalculateWorkspaceBytes(PackProject project)
    {
        return project.Entries
            .Where(entry => Directory.Exists(entry.WorkspacePath))
            .SelectMany(entry => Directory.EnumerateFiles(entry.WorkspacePath, "*", SearchOption.AllDirectories))
            .Sum(path => new FileInfo(path).Length);
    }

    public JobManifest WriteEntryJobManifest(PackProject project, PackEntry entry)
    {
        Directory.CreateDirectory(entry.WorkspacePath);
        var manifest = ToJobManifest(project, entry);
        AtomicJsonFile.Write(Path.Combine(entry.WorkspacePath, "job.json"), manifest, _jsonOptions);
        return manifest;
    }

    public JobManifest WriteEntryJobManifest(
        PackProject project,
        PackEntry entry,
        RepresentativeSource source)
    {
        Directory.CreateDirectory(entry.WorkspacePath);
        var manifest = ToJobManifest(project, entry, source);
        AtomicJsonFile.Write(Path.Combine(entry.WorkspacePath, "job.json"), manifest, _jsonOptions);
        return manifest;
    }

    public JobManifest ToJobManifest(PackProject project, PackEntry entry)
    {
        var sourceRelativePath = DatCatalog.NormalizeRelativePath(entry.SourceRelativePath);
        bool HasFamily(params string[] families) => project.Collections.Any(collection =>
            families.Contains(collection.Family, StringComparer.OrdinalIgnoreCase) &&
            collection.MemberRelativePaths.Any(path => DatCatalog.NormalizeRelativePath(path).Equals(
                sourceRelativePath, StringComparison.OrdinalIgnoreCase)));
        return ToJobManifest(
            project,
            entry,
            HasFamily("world", "environment"),
            HasFamily("furniture-and-objects"));
    }

    public JobManifest ToJobManifest(
        PackProject project,
        PackEntry entry,
        RepresentativeSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var entryRelativePath = DatCatalog.NormalizeRelativePath(entry.SourceRelativePath);
        var sourceRelativePath = DatCatalog.NormalizeRelativePath(source.RelativePath);
        if (!entryRelativePath.Equals(sourceRelativePath, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFullPath(entry.SourceDatPath).Equals(
                Path.GetFullPath(source.SourcePath), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The representative source does not match the preview project entry.");
        }
        return ToJobManifest(
            project,
            entry,
            source.IsWorldArea,
            source.IsFurnitureOrWorldObject);
    }

    private static JobManifest ToJobManifest(
        PackProject project,
        PackEntry entry,
        bool isWorldArea,
        bool isFurnitureOrWorldObject)
    {
        var stages = entry.Stages.Select(CloneStage).ToList();
        stages.Add(new JobStageState
        {
            Name = "Install",
            Status = entry.Stages.Single(stage => stage.Name == "Build").Status == JobStageStatus.Completed
                ? JobStageStatus.Ready
                : JobStageStatus.NotStarted,
            Summary = "Installation is managed by the pack project.",
        });
        return new JobManifest
        {
            Id = $"{project.Id}-{entry.EntryId}",
            Name = $"{project.Name} — {entry.SourceRelativePath}",
            SourceDatPath = entry.SourceDatPath,
            SourceRelativePath = entry.SourceRelativePath,
            SourceBytes = entry.SourceBytes,
            SourceSha256 = entry.SourceSha256,
            GameRootPath = project.GameRootPath,
            WorkspacePath = entry.WorkspacePath,
            IsWorldArea = isWorldArea,
            IsFurnitureOrWorldObject = isFurnitureOrWorldObject,
            CreatedAtUtc = entry.AddedAtUtc,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            CurrentStage = entry.CurrentStage,
            AnalysisReportPath = entry.AnalysisReportPath,
            ProcessReportPath = entry.ProcessReportPath,
            ReviewGalleryPath = entry.ReviewGalleryPath,
            ReviewDecisionsPath = entry.ReviewDecisionsPath,
            BuildReportPath = entry.BuildReportPath,
            BuiltPackRoot = entry.BuiltPackRoot,
            BuiltVariant = entry.BuiltVariant,
            LastError = entry.LastError,
            PendingTextureIntents = entry.PendingTextureIntents.ToList(),
            Stages = stages,
        };
    }

    public void MarkEntryAnalysisRunning(PackProject project, PackEntry entry)
    {
        var analyze = Stage(entry, "Analyze");
        SetRunning(analyze, "Checking DAT structure and enhancement routing.");
        ResetStages(entry, "Process", "Review", "Build");
        entry.ProcessReportPath = null;
        entry.ProcessedVariant = null;
        entry.ReviewGalleryPath = null;
        entry.ReviewDecisionsPath = null;
        ClearEntryBuild(entry);
        entry.CurrentStage = "Analyze";
        entry.LastError = null;
        entry.CurrentAssetUpdateError = null;
        InvalidateProjectApproval(project);
        InvalidateProjectBuild(project);
        SaveAndAdapt(project, entry);
    }

    public void MarkEntryAnalysisCompleted(
        PackProject project,
        PackEntry entry,
        string reportPath,
        string summary,
        bool processAllowed)
    {
        SetCompleted(Stage(entry, "Analyze"), summary);
        var process = Stage(entry, "Process");
        process.Status = processAllowed ? JobStageStatus.Ready : JobStageStatus.Blocked;
        process.Summary = processAllowed
            ? "Analysis passed; processing can begin."
            : "No textures are eligible for the current proven processing path.";
        process.CompletedAtUtc = null;
        entry.AnalysisReportPath = Path.GetFullPath(reportPath);
        entry.CurrentStage = processAllowed ? "Process" : "Analyze";
        entry.LastError = null;
        entry.CurrentAssetUpdateError = null;
        SaveAndAdapt(project, entry);
    }

    public void MarkEntryAnalysisFailed(PackProject project, PackEntry entry, string error)
    {
        SetFailed(Stage(entry, "Analyze"), error);
        Stage(entry, "Process").Status = JobStageStatus.Blocked;
        entry.CurrentStage = "Analyze";
        entry.LastError = error;
        entry.CurrentAssetUpdateError = null;
        SaveAndAdapt(project, entry);
    }

    public void MarkEntryProcessRunning(
        PackProject project,
        PackEntry entry,
        bool preserveCompletedReview = false)
    {
        SetRunning(
            Stage(entry, "Process"),
            preserveCompletedReview
                ? "Preparing current review choices from finished work."
                : "Cleaning eligible textures and preparing review variants.");
        if (!preserveCompletedReview)
        {
            ResetStages(entry, "Review", "Build");
            entry.ReviewDecisionsPath = null;
            ClearEntryBuild(entry);
            InvalidateProjectApproval(project);
            InvalidateProjectBuild(project);
        }
        entry.CurrentStage = "Process";
        entry.LastError = null;
        entry.CurrentAssetUpdateError = null;
        SaveAndAdapt(project, entry);
    }

    public void MarkEntryProcessCompleted(
        PackProject project,
        PackEntry entry,
        string reportPath,
        string galleryPath,
        string summary,
        bool preserveCompletedReview = false,
        string? processedVariant = null)
    {
        SetCompleted(Stage(entry, "Process"), summary);
        entry.ProcessReportPath = Path.GetFullPath(reportPath);
        entry.ReviewGalleryPath = Path.GetFullPath(galleryPath);
        entry.ProcessedVariant = processedVariant;
        entry.LastError = null;
        entry.CurrentAssetUpdateError = null;
        var review = Stage(entry, "Review");
        if (preserveCompletedReview && review.Status == JobStageStatus.Completed)
        {
            entry.CurrentStage = Stage(entry, "Build").Status == JobStageStatus.Completed
                ? "Build"
                : "Review";
        }
        else
        {
            review.Status = JobStageStatus.Ready;
            review.Summary = "Processed textures are ready for visual review.";
            review.CompletedAtUtc = null;
            entry.CurrentStage = "Review";
        }
        SaveAndAdapt(project, entry);
    }

    public void MarkEntryProcessCancelled(
        PackProject project,
        PackEntry entry,
        bool preserveCompletedReview = false)
    {
        var process = Stage(entry, "Process");
        if (preserveCompletedReview)
        {
            SetCompleted(process, "Stopped safely. Finished work remains reusable.");
            entry.CurrentStage = Stage(entry, "Review").Status == JobStageStatus.Completed
                ? Stage(entry, "Build").Status == JobStageStatus.Completed ? "Build" : "Review"
                : "Process";
        }
        else
        {
            process.Status = JobStageStatus.Ready;
            process.Summary = "Stopped safely. Finished textures are saved and will resume.";
            process.CompletedAtUtc = null;
            entry.CurrentStage = "Process";
        }
        entry.LastError = null;
        entry.CurrentAssetUpdateError = null;
        SaveAndAdapt(project, entry);
    }

    public void MarkEntryProcessFailed(
        PackProject project,
        PackEntry entry,
        string error,
        bool preserveCompletedReview = false)
    {
        if (preserveCompletedReview)
        {
            SetCompleted(
                Stage(entry, "Process"),
                "Finished work remains reusable. Current review update failed.");
            entry.LastError = error;
            entry.CurrentAssetUpdateError = error;
            entry.CurrentStage = Stage(entry, "Review").Status == JobStageStatus.Completed
                ? Stage(entry, "Build").Status == JobStageStatus.Completed ? "Build" : "Review"
                : "Process";
            SaveAndAdapt(project, entry);
            return;
        }

        SetFailed(Stage(entry, "Process"), error);
        Stage(entry, "Review").Status = JobStageStatus.Blocked;
        entry.CurrentStage = "Process";
        entry.LastError = error;
        SaveAndAdapt(project, entry);
    }

    public void MarkEntryReviewCompleted(
        PackProject project,
        PackEntry entry,
        string decisionsPath,
        int includedCount,
        int excludedCount)
    {
        SetCompleted(Stage(entry, "Review"), $"{includedCount} included, {excludedCount} excluded.");
        var build = Stage(entry, "Build");
        build.Status = JobStageStatus.Ready;
        build.Summary = "Review choices are saved; this DAT can be built.";
        build.CompletedAtUtc = null;
        entry.ReviewDecisionsPath = Path.GetFullPath(decisionsPath);
        ClearEntryBuild(entry);
        entry.CurrentStage = "Build";
        entry.LastError = null;
        InvalidateProjectBuild(project);
        SaveAndAdapt(project, entry);
    }

    public void MarkProjectReviewCompleted(
        PackProject project,
        IReadOnlyList<ProjectReviewEntryApproval> approvals,
        string variant)
    {
        if (approvals.Count != project.Entries.Count)
        {
            throw new InvalidOperationException("Project approval must cover every project DAT.");
        }
        var byEntry = approvals.ToDictionary(approval => approval.EntryId, StringComparer.Ordinal);
        foreach (var entry in project.Entries)
        {
            if (!byEntry.TryGetValue(entry.EntryId, out var approval))
            {
                throw new InvalidOperationException($"Project approval is missing {entry.SourceRelativePath}.");
            }
            SetCompleted(Stage(entry, "Review"),
                $"Project approved: {approval.IncludedCount} included, {approval.ExcludedCount} excluded.");
            var build = Stage(entry, "Build");
            build.Status = JobStageStatus.Ready;
            build.Summary = "Project appearance is approved; this DAT can be built.";
            build.CompletedAtUtc = null;
            entry.ReviewDecisionsPath = Path.GetFullPath(approval.DecisionsPath);
            entry.RequestedVariant = variant;
            ClearEntryBuild(entry);
            entry.CurrentStage = "Build";
            entry.LastError = null;
        }
        project.ApprovedVariant = variant;
        project.ApprovedAtUtc = DateTimeOffset.UtcNow;
        InvalidateProjectBuild(project);
        Save(project);
        Parallel.ForEach(
            project.Entries,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            },
            entry => WriteEntryJobManifest(project, entry));
    }

    public void SetProjectRequestedVariant(PackProject project, string variant)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!BuildVariants.IsKnown(variant))
        {
            throw new ArgumentException($"Unknown project appearance: {variant}", nameof(variant));
        }
        var changed = false;
        foreach (var entry in project.Entries)
        {
            if (entry.RequestedVariant.Equals(variant, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            changed = true;
            entry.RequestedVariant = variant;
            ResetStages(entry, "Review", "Build");
            entry.ReviewDecisionsPath = null;
            ClearEntryBuild(entry);
            entry.CurrentStage = "Process";
            entry.CurrentAssetUpdateError = null;
        }
        if (!changed)
        {
            return;
        }
        InvalidateProjectApproval(project);
        InvalidateProjectBuild(project);
        Save(project);
        Parallel.ForEach(
            project.Entries,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            },
            entry => WriteEntryJobManifest(project, entry));
    }

    public void MarkEntryBuildRunning(PackProject project, PackEntry entry)
    {
        SetRunning(Stage(entry, "Build"), "Encoding approved textures and running validation.");
        ClearEntryBuild(entry);
        entry.CurrentStage = "Build";
        entry.LastError = null;
        InvalidateProjectBuild(project);
        SaveAndAdapt(project, entry);
    }

    public void MarkEntryBuildCompleted(
        PackProject project,
        PackEntry entry,
        string reportPath,
        string packRoot,
        string variant,
        string summary)
    {
        SetCompleted(Stage(entry, "Build"), summary);
        entry.BuildReportPath = Path.GetFullPath(reportPath);
        entry.BuiltPackRoot = Path.GetFullPath(packRoot);
        entry.BuiltVariant = variant;
        entry.CurrentStage = "Build";
        entry.LastError = null;
        InvalidateProjectBuild(project);
        SaveAndAdapt(project, entry);
    }

    public void MarkEntryBuildFailed(PackProject project, PackEntry entry, string error)
    {
        SetFailed(Stage(entry, "Build"), error);
        ClearEntryBuild(entry);
        entry.CurrentStage = "Build";
        entry.LastError = error;
        InvalidateProjectBuild(project);
        SaveAndAdapt(project, entry);
    }

    public void MarkEntryBuildCancelled(PackProject project, PackEntry entry)
    {
        var build = Stage(entry, "Build");
        build.Status = JobStageStatus.Ready;
        build.Summary = "Stopped safely. Choose an output and build again when ready.";
        build.CompletedAtUtc = null;
        ClearEntryBuild(entry);
        entry.CurrentStage = "Build";
        entry.LastError = null;
        SaveAndAdapt(project, entry);
    }

    public void MarkProjectBuildCompleted(
        PackProject project,
        string reportPath,
        string packRoot,
        string variantSummary)
    {
        project.BuildReportPath = Path.GetFullPath(reportPath);
        project.BuiltPackRoot = Path.GetFullPath(packRoot);
        project.BuildVariant = variantSummary;
        project.LastError = null;
        project.LastBuildError = null;
        Save(project);
    }

    public void MarkProjectBuildFailed(PackProject project, string error)
    {
        InvalidateProjectBuild(project);
        project.LastError = error;
        project.LastBuildError = error;
        Save(project);
    }

    public void MarkProjectInstallCompleted(PackProject project, XipivotInstallResult result)
    {
        project.InstallReportPath = Path.GetFullPath(result.ReportPath);
        project.InstalledPackRoot = Path.GetFullPath(result.InstalledPackRoot);
        project.InstalledOverlayName = result.OverlayName;
        project.InstalledActive = result.Activated;
        project.LastError = null;
        project.LastInstallError = null;
        Save(project);
    }

    public void MarkProjectDeactivated(PackProject project)
    {
        project.InstalledActive = false;
        project.LastError = null;
        project.LastInstallError = null;
        Save(project);
    }

    public void MarkProjectInstallFailed(PackProject project, string error)
    {
        project.LastError = error;
        project.LastInstallError = error;
        Save(project);
    }

    private void MigrateLegacyJobsIfNeeded()
    {
        if (!Directory.Exists(LegacyJobsRoot))
        {
            return;
        }

        var legacyPaths = Directory.EnumerateFiles(LegacyJobsRoot, "job.json", SearchOption.AllDirectories).ToArray();
        foreach (var legacyPath in legacyPaths)
        {
            try
            {
                var job = JsonSerializer.Deserialize<JobManifest>(File.ReadAllText(legacyPath), _jsonOptions)
                    ?? throw new InvalidDataException($"Legacy job manifest is empty: {legacyPath}");
                var workspace = Path.Combine(ProjectsRoot, job.Id);
                if (File.Exists(Path.Combine(workspace, "project.json")))
                {
                    continue;
                }
                Directory.CreateDirectory(Path.Combine(workspace, "entries"));
                Directory.CreateDirectory(Path.Combine(workspace, "artifacts"));
                Directory.CreateDirectory(Path.Combine(workspace, "logs"));
                var entry = new PackEntry
                {
                    EntryId = $"legacy-{job.Id}",
                    SourceDatPath = job.SourceDatPath,
                    SourceRelativePath = job.SourceRelativePath,
                    SourceBytes = job.SourceBytes,
                    SourceSha256 = job.SourceSha256,
                    WorkspacePath = job.WorkspacePath,
                    AddedAtUtc = job.CreatedAtUtc,
                    Stages = job.Stages
                        .Where(stage => stage.Name is "Setup" or "Analyze" or "Process" or "Review" or "Build")
                        .Select(CloneStage)
                        .ToList(),
                    CurrentStage = job.CurrentStage == "Install" ? "Build" : job.CurrentStage,
                    AnalysisReportPath = job.AnalysisReportPath,
                    ProcessReportPath = job.ProcessReportPath,
                    ReviewGalleryPath = job.ReviewGalleryPath,
                    ReviewDecisionsPath = job.ReviewDecisionsPath,
                    BuildReportPath = job.BuildReportPath,
                    BuiltPackRoot = job.BuiltPackRoot,
                    RequestedVariant = job.BuiltVariant ?? BuildVariants.Enhanced4XSinglePass,
                    BuiltVariant = job.BuiltVariant,
                    LastError = job.LastError,
                };
                var project = new PackProject
                {
                    Id = job.Id,
                    Name = job.Name,
                    GameRootPath = job.GameRootPath,
                    WorkspacePath = workspace,
                    CreatedAtUtc = job.CreatedAtUtc,
                    UpdatedAtUtc = job.UpdatedAtUtc,
                    Entries = [entry],
                    BuildVariant = job.BuiltVariant,
                    BuildReportPath = job.BuildReportPath,
                    BuiltPackRoot = job.BuiltPackRoot,
                    InstallReportPath = job.InstallReportPath,
                    InstalledPackRoot = job.InstalledPackRoot,
                    InstalledOverlayName = job.InstalledOverlayName,
                    InstalledActive = job.InstalledActive,
                    LastError = job.LastError,
                };
                Save(project);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or IOException or
                                           NotSupportedException)
            {
                _migrationWarnings.Add($"Skipped unreadable legacy job '{legacyPath}': {error.Message}");
            }
        }
    }

    private static void InvalidateEntryForSourceMismatch(
        PackProject project,
        PackEntry entry,
        string summary)
    {
        var analyze = Stage(entry, "Analyze");
        analyze.Status = JobStageStatus.Blocked;
        analyze.Summary = summary;
        analyze.CompletedAtUtc = null;
        ResetStages(entry, "Process", "Review", "Build");
        entry.AnalysisReportPath = null;
        entry.ProcessReportPath = null;
        entry.ProcessedVariant = null;
        entry.ReviewGalleryPath = null;
        entry.ReviewDecisionsPath = null;
        ClearEntryBuild(entry);
        entry.CurrentStage = "Analyze";
        entry.LastError = summary;
        entry.CurrentAssetUpdateError = null;
        InvalidateProjectApproval(project);
        InvalidateProjectBuild(project);
    }

    private static async Task<EntrySourceCheck> CheckSourceAsync(
        PackEntry entry,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(entry.SourceDatPath))
        {
            return new EntrySourceCheck(
                SourceFreshnessStatus.Missing,
                "Source DAT is missing — restore it before continuing.");
        }
        var actualHash = await Task.Run(() => FileHash.Sha256(entry.SourceDatPath), cancellationToken);
        return actualHash.Equals(entry.SourceSha256, StringComparison.OrdinalIgnoreCase)
            ? new EntrySourceCheck(
                SourceFreshnessStatus.Current,
                "Source hash matches the project manifest.",
                actualHash)
            : new EntrySourceCheck(
                SourceFreshnessStatus.Changed,
                "Source changed — re-analyze required.",
                actualHash);
    }

    private void SaveAndAdapt(PackProject project, PackEntry entry)
    {
        if (!ProjectWriteDeferred(project))
        {
            Save(project);
        }
        WriteEntryJobManifest(project, entry);
    }

    private sealed class EntryCheckpointBatch(PackProjectStore store, PackProject project) : IDisposable
    {
        private PackProjectStore? _store = store;

        public void Dispose()
        {
            Interlocked.Exchange(ref _store, null)?.EndEntryCheckpointBatch(project);
        }
    }

    private static string ValidateSourcePath(string gameRootPath, string sourceDatPath, out string relativePath)
    {
        var source = Path.GetFullPath(sourceDatPath.Trim());
        var gameRoot = Path.GetFullPath(gameRootPath);
        if (!File.Exists(source))
        {
            throw new FileNotFoundException("The selected DAT does not exist.", source);
        }
        if (!source.EndsWith(".DAT", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The source file must be a .DAT file.", nameof(sourceDatPath));
        }
        var relative = Path.GetRelativePath(gameRoot, source);
        if (Path.IsPathRooted(relative) || relative.Equals("..", StringComparison.Ordinal) ||
            relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The source DAT must be inside the selected FINAL FANTASY XI game root.",
                nameof(sourceDatPath));
        }
        relativePath = relative.Replace(Path.DirectorySeparatorChar, '/');
        return source;
    }

    private static List<JobStageState> CreateInitialStages(DateTimeOffset now) =>
    [
        new JobStageState
        {
            Name = "Setup",
            Status = JobStageStatus.Completed,
            Summary = "Source recorded without modifying the game DAT.",
            CompletedAtUtc = now,
        },
        new JobStageState { Name = "Analyze", Status = JobStageStatus.Ready },
        new JobStageState { Name = "Process", Status = JobStageStatus.NotStarted },
        new JobStageState { Name = "Review", Status = JobStageStatus.NotStarted },
        new JobStageState { Name = "Build", Status = JobStageStatus.NotStarted },
    ];

    private static void InvalidateProjectBuild(PackProject project)
    {
        project.BuildReportPath = null;
        project.BuiltPackRoot = null;
        project.BuildVariant = null;
        project.LastBuildError = null;
    }

    private static void InvalidateProjectApproval(PackProject project)
    {
        project.ApprovedVariant = null;
        project.ApprovedAtUtc = null;
    }

    private static void ClearEntryBuild(PackEntry entry)
    {
        entry.BuildReportPath = null;
        entry.BuiltPackRoot = null;
        entry.BuiltVariant = null;
    }

    private static void ResetStages(PackEntry entry, params string[] names)
    {
        foreach (var stage in entry.Stages.Where(stage => names.Contains(stage.Name, StringComparer.OrdinalIgnoreCase)))
        {
            stage.Status = JobStageStatus.NotStarted;
            stage.Summary = string.Empty;
            stage.CompletedAtUtc = null;
        }
    }

    private static void SetRunning(JobStageState stage, string summary)
    {
        stage.Status = JobStageStatus.Running;
        stage.Summary = summary;
        stage.CompletedAtUtc = null;
    }

    private static void SetCompleted(JobStageState stage, string summary)
    {
        stage.Status = JobStageStatus.Completed;
        stage.Summary = summary;
        stage.CompletedAtUtc = DateTimeOffset.UtcNow;
    }

    private static void SetFailed(JobStageState stage, string error)
    {
        stage.Status = JobStageStatus.Failed;
        stage.Summary = error;
        stage.CompletedAtUtc = null;
    }

    private static PackEntry Entry(PackProject project, string entryId) =>
        project.Entries.Single(entry => entry.EntryId.Equals(entryId, StringComparison.Ordinal));

    private static JobStageState Stage(PackEntry entry, string name) =>
        entry.Stages.Single(stage => stage.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static JobStageState CloneStage(JobStageState stage) => new()
    {
        Name = stage.Name,
        Status = stage.Status,
        Summary = stage.Summary,
        CompletedAtUtc = stage.CompletedAtUtc,
    };

    private static string CreateId(DateTimeOffset now, string name)
    {
        var slug = Slug(name);
        slug = slug[..Math.Min(24, slug.Length)];
        return $"{now:yyyyMMdd-HHmmss}-{slug}-{Guid.NewGuid():N}"[..Math.Min(50, 16 + slug.Length + 10)];
    }

    private static string Slug(string value)
    {
        var characters = value.ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray();
        var slug = string.Join('-', new string(characters).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrWhiteSpace(slug) ? "project" : slug[..Math.Min(slug.Length, 30)];
    }

}
