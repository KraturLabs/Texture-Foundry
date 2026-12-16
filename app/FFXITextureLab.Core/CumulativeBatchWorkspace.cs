using System.Text.Json;
using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

/// <summary>
/// Owns one disposable cumulative-enhancement batch. The lock makes abandoned workspaces
/// distinguishable from a batch that is still running in another process.
/// </summary>
public sealed class CumulativeBatchWorkspace : IDisposable
{
    private const string LockFileName = ".batch.lock";
    private const string LibraryActivityLockFileName = ".enhancement.lock";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly FileStream _lock;
    private readonly FileStream _libraryActivityLock;
    private bool _disposed;

    private CumulativeBatchWorkspace(
        string workspacePath,
        FileStream workspaceLock,
        FileStream libraryActivityLock)
    {
        WorkspacePath = workspacePath;
        _lock = workspaceLock;
        _libraryActivityLock = libraryActivityLock;
    }

    public string WorkspacePath { get; }
    public List<JobManifest> Manifests { get; } = [];

    public static CumulativeBatchWorkspace Create(
        string libraryRoot,
        string locationId,
        string gameRoot,
        IReadOnlyList<EnhancementQueueItem> items)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(locationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameRoot);
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ArgumentException("A cumulative batch needs at least one queued DAT.", nameof(items));
        }

        var libraryActivityLock = AcquireSharedLibraryActivityLock(libraryRoot);
        try
        {
            var batchesRoot = BatchesRoot(libraryRoot);
            SweepStale(libraryRoot);
            var locationRoot = Path.Combine(batchesRoot, locationId[..Math.Min(6, locationId.Length)]);
            Directory.CreateDirectory(locationRoot);
            var workspace = Path.Combine(
                locationRoot, $"b-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..33]);
            Directory.CreateDirectory(Path.Combine(workspace, "logs"));
            var lockStream = new FileStream(
                Path.Combine(workspace, LockFileName),
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None);
            var batch = new CumulativeBatchWorkspace(workspace, lockStream, libraryActivityLock);
            try
            {
                batch.CreateManifests(gameRoot, items);
                return batch;
            }
            catch
            {
                batch.Dispose();
                throw;
            }
        }
        catch
        {
            libraryActivityLock.Dispose();
            throw;
        }
    }

    public static int SweepStale(string libraryRoot)
    {
        var root = BatchesRoot(libraryRoot);
        if (!Directory.Exists(root))
        {
            return 0;
        }
        EnsurePlainDirectory(root);
        var removed = 0;
        foreach (var locationDirectory in Directory.EnumerateDirectories(root))
        {
            EnsureContained(locationDirectory, root);
            EnsurePlainDirectory(locationDirectory);
            foreach (var batchDirectory in Directory.EnumerateDirectories(locationDirectory))
            {
                EnsureContained(batchDirectory, root);
                EnsurePlainDirectory(batchDirectory);
                var lockPath = Path.Combine(batchDirectory, LockFileName);
                FileStream? staleLock = null;
                try
                {
                    staleLock = new FileStream(
                        lockPath,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                staleLock.Dispose();
                if (TryDelete(batchDirectory, recursive: true)) removed++;
            }
            if (!Directory.EnumerateFileSystemEntries(locationDirectory).Any())
            {
                TryDelete(locationDirectory, recursive: false);
            }
        }
        return removed;
    }

    // A leftover in use by another program must not stop the next run; a later sweep gets it.
    private static bool TryDelete(string directory, bool recursive)
    {
        try
        {
            Directory.Delete(directory, recursive);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reports whether any cumulative batch still owns its workspace lock. This is a
    /// read-only safety check for destructive library maintenance such as a full reset.
    /// </summary>
    public static bool HasActiveBatch(string libraryRoot)
    {
        var root = BatchesRoot(libraryRoot);
        if (!Directory.Exists(root))
        {
            return false;
        }
        EnsurePlainDirectory(root);
        foreach (var locationDirectory in Directory.EnumerateDirectories(root))
        {
            EnsureContained(locationDirectory, root);
            EnsurePlainDirectory(locationDirectory);
            foreach (var batchDirectory in Directory.EnumerateDirectories(locationDirectory))
            {
                EnsureContained(batchDirectory, root);
                EnsurePlainDirectory(batchDirectory);
                var lockPath = Path.Combine(batchDirectory, LockFileName);
                if (!File.Exists(lockPath))
                {
                    continue;
                }
                try
                {
                    using var probe = new FileStream(
                        lockPath,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.None);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static FileStream AcquireExclusiveLibraryActivityLock(string libraryRoot)
    {
        try
        {
            return new FileStream(
                LibraryActivityLockPath(libraryRoot),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                "Stop or finish the current enhancement before resetting enhanced textures.", error);
        }
    }

    public IReadOnlyList<JobManifest> ActiveManifests => Manifests.ToArray();

    public void ApplyAnalysisResults(IReadOnlyList<AnalysisBatchWorkerResult> results)
    {
        foreach (var result in results)
        {
            var manifest = Find(result.Manifest.SourceRelativePath);
            Reset(manifest, "Process", "Review", "Build");
            manifest.ProcessReportPath = null;
            manifest.ReviewGalleryPath = null;
            manifest.ReviewDecisionsPath = null;
            ClearBuild(manifest);
            if (result.Completed && !string.IsNullOrWhiteSpace(result.ReportPath) &&
                !string.IsNullOrWhiteSpace(result.StatusSummary))
            {
                Complete(Stage(manifest, "Analyze"), result.StatusSummary);
                var process = Stage(manifest, "Process");
                process.Status = result.ProcessAllowed ? JobStageStatus.Ready : JobStageStatus.Blocked;
                process.Summary = result.ProcessAllowed
                    ? "Analysis passed; processing can begin."
                    : "No textures are eligible for the current proven processing path.";
                process.CompletedAtUtc = null;
                manifest.AnalysisReportPath = Path.GetFullPath(result.ReportPath);
                manifest.CurrentStage = result.ProcessAllowed ? "Process" : "Analyze";
                manifest.LastError = null;
            }
            else
            {
                Fail(manifest, "Analyze", result.Error ?? "Scan did not complete.");
            }
            Save(manifest);
        }
    }

    public void ApplyProcessResults(IReadOnlyList<ProcessBatchWorkerResult> results, bool directBuild = false)
    {
        foreach (var result in results)
        {
            var manifest = Find(result.Manifest.SourceRelativePath);
            Reset(manifest, "Review", "Build");
            manifest.ReviewDecisionsPath = null;
            ClearBuild(manifest);
            if (result.Completed && !string.IsNullOrWhiteSpace(result.ReportPath) &&
                (directBuild || !string.IsNullOrWhiteSpace(result.GalleryPath)) &&
                !string.IsNullOrWhiteSpace(result.StatusSummary))
            {
                Complete(Stage(manifest, "Process"), result.StatusSummary);
                manifest.ProcessReportPath = Path.GetFullPath(result.ReportPath);
                manifest.ReviewGalleryPath = string.IsNullOrWhiteSpace(result.GalleryPath)
                    ? null
                    : Path.GetFullPath(result.GalleryPath);
                var review = Stage(manifest, "Review");
                if (directBuild)
                {
                    review.Status = JobStageStatus.Ready;
                    review.Summary = "Review was not performed; the selected appearance is prepared for build.";
                    review.CompletedAtUtc = null;
                    var build = Stage(manifest, "Build");
                    build.Status = JobStageStatus.Ready;
                    build.Summary = "The selected appearance is prepared; this DAT can be built.";
                    build.CompletedAtUtc = null;
                    manifest.CurrentStage = "Build";
                }
                else
                {
                    review.Status = JobStageStatus.Ready;
                    review.Summary = "Processed textures are ready for review.";
                    review.CompletedAtUtc = null;
                    manifest.CurrentStage = "Review";
                }
                manifest.LastError = null;
            }
            else
            {
                Fail(manifest, "Process", result.Error ?? "Enhance did not complete.");
                Stage(manifest, "Review").Status = JobStageStatus.Blocked;
            }
            Save(manifest);
        }
    }

    public void ApplyReviewApprovals(IReadOnlyList<ProjectReviewEntryApproval> approvals)
    {
        if (approvals.Count != Manifests.Count)
        {
            throw new InvalidOperationException("Batch approval must cover every active DAT.");
        }
        var byId = approvals.ToDictionary(item => item.EntryId, StringComparer.Ordinal);
        foreach (var manifest in Manifests)
        {
            if (!byId.TryGetValue(manifest.Id, out var approval))
            {
                throw new InvalidOperationException($"Batch approval is missing {manifest.SourceRelativePath}.");
            }
            Complete(Stage(manifest, "Review"),
                $"Approved: {approval.IncludedCount} included, {approval.ExcludedCount} excluded.");
            var build = Stage(manifest, "Build");
            build.Status = JobStageStatus.Ready;
            build.Summary = "Review choices are saved; this DAT can be built.";
            build.CompletedAtUtc = null;
            manifest.ReviewDecisionsPath = Path.GetFullPath(approval.DecisionsPath);
            manifest.CurrentStage = "Build";
            manifest.LastError = null;
            Save(manifest);
        }
    }

    public void ApplyBuildResults(IReadOnlyList<BuildBatchWorkerResult> results)
    {
        foreach (var result in results)
        {
            var manifest = Find(result.Manifest.SourceRelativePath);
            if (result.Completed && !string.IsNullOrWhiteSpace(result.ReportPath) &&
                !string.IsNullOrWhiteSpace(result.PackRoot) && !string.IsNullOrWhiteSpace(result.Variant) &&
                !string.IsNullOrWhiteSpace(result.StatusSummary))
            {
                Complete(Stage(manifest, "Build"), result.StatusSummary);
                manifest.BuildReportPath = Path.GetFullPath(result.ReportPath);
                manifest.BuiltPackRoot = Path.GetFullPath(result.PackRoot);
                manifest.BuiltVariant = result.Variant;
                manifest.CurrentStage = "Build";
                manifest.LastError = null;
            }
            else
            {
                Fail(manifest, "Build", result.Error ?? "Build did not complete.");
                ClearBuild(manifest);
            }
            Save(manifest);
        }
    }

    public void Save(JobManifest manifest)
    {
        manifest.UpdatedAtUtc = DateTimeOffset.UtcNow;
        AtomicJsonFile.Write(Path.Combine(manifest.WorkspacePath, "job.json"), manifest, JsonOptions);
    }

    public void Remove(JobManifest manifest) => Manifests.Remove(manifest);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _lock.Dispose();
        _libraryActivityLock.Dispose();
        try
        {
            EnsureContained(WorkspacePath, BatchesRootFromWorkspace(WorkspacePath));
            EnsurePlainDirectory(WorkspacePath);
            Directory.Delete(WorkspacePath, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A later startup sweep retries cleanup without hiding the batch result.
        }
    }

    private void CreateManifests(string gameRoot, IReadOnlyList<EnhancementQueueItem> items)
    {
        var normalizedGameRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRoot));
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var sourcePath = Path.GetFullPath(item.SourcePath);
            PathGuard.EnsureInside(sourcePath, normalizedGameRoot, "Queued DAT is outside its game installation.");
            if (!File.Exists(sourcePath))
            {
                throw new FileNotFoundException("Queued source DAT was not found.", sourcePath);
            }
            var entryId = $"e-{index + 1:D3}-{Guid.NewGuid():N}"[..17];
            var entryRoot = Path.Combine(WorkspacePath, "e", entryId);
            Directory.CreateDirectory(Path.Combine(entryRoot, "artifacts"));
            Directory.CreateDirectory(Path.Combine(entryRoot, "logs"));
            var manifest = new JobManifest
            {
                Id = entryId,
                Name = $"Queue - {item.RelativePath}",
                SourceDatPath = sourcePath,
                SourceRelativePath = DatCatalog.NormalizeRelativePath(item.RelativePath),
                SourceBytes = new FileInfo(sourcePath).Length,
                SourceSha256 = item.SourceDatSha256,
                GameRootPath = normalizedGameRoot,
                WorkspacePath = entryRoot,
                EnhancementPolicy = EnhancementPolicies.RequireKnown(item.PolicyMode),
                IsWorldArea = item.IsWorldArea,
                IsFurnitureOrWorldObject = item.IsFurnitureOrWorldObject,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                Stages = InitialStages(now),
            };
            Manifests.Add(manifest);
            Save(manifest);
        }
    }

    private JobManifest Find(string relativePath) => Manifests.Single(item =>
        DatCatalog.NormalizeRelativePath(item.SourceRelativePath).Equals(
            DatCatalog.NormalizeRelativePath(relativePath), StringComparison.OrdinalIgnoreCase));

    private static List<JobStageState> InitialStages(DateTimeOffset now) =>
    [
        new() { Name = "Setup", Status = JobStageStatus.Completed, Summary = "Batch workspace is ready.", CompletedAtUtc = now },
        new() { Name = "Analyze", Status = JobStageStatus.Ready },
        new() { Name = "Process", Status = JobStageStatus.NotStarted },
        new() { Name = "Review", Status = JobStageStatus.NotStarted },
        new() { Name = "Build", Status = JobStageStatus.NotStarted },
        new() { Name = "Install", Status = JobStageStatus.NotStarted, Summary = "Installation is managed by the library." },
    ];

    private static JobStageState Stage(JobManifest manifest, string name) =>
        manifest.Stages.Single(stage => stage.Name == name);

    private static void Reset(JobManifest manifest, params string[] names)
    {
        foreach (var name in names)
        {
            var stage = Stage(manifest, name);
            stage.Status = JobStageStatus.NotStarted;
            stage.Summary = string.Empty;
            stage.CompletedAtUtc = null;
        }
    }

    private static void Complete(JobStageState stage, string summary)
    {
        stage.Status = JobStageStatus.Completed;
        stage.Summary = summary;
        stage.CompletedAtUtc = DateTimeOffset.UtcNow;
    }

    private static void Fail(JobManifest manifest, string stageName, string error)
    {
        var stage = Stage(manifest, stageName);
        stage.Status = JobStageStatus.Failed;
        stage.Summary = error;
        stage.CompletedAtUtc = null;
        manifest.CurrentStage = stageName;
        manifest.LastError = error;
    }

    private static void ClearBuild(JobManifest manifest)
    {
        manifest.BuildReportPath = null;
        manifest.BuiltPackRoot = null;
        manifest.BuiltVariant = null;
    }

    private static string BatchesRoot(string libraryRoot) => Path.GetFullPath(Path.Combine(libraryRoot, "runtime", "b"));

    private static FileStream AcquireSharedLibraryActivityLock(string libraryRoot)
    {
        Directory.CreateDirectory(Path.GetFullPath(libraryRoot));
        return new FileStream(
            LibraryActivityLockPath(libraryRoot),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite);
    }

    private static string LibraryActivityLockPath(string libraryRoot) =>
        Path.Combine(Path.GetFullPath(libraryRoot), LibraryActivityLockFileName);

    private static string BatchesRootFromWorkspace(string workspace)
    {
        var batch = Directory.GetParent(workspace)
            ?? throw new InvalidDataException("Batch workspace has no location directory.");
        var root = batch.Parent
            ?? throw new InvalidDataException("Batch workspace has no managed root.");
        return root.FullName;
    }

    private static void EnsureContained(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        if (Path.IsPathRooted(relative) || relative.Equals("..", StringComparison.Ordinal) ||
            relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Batch workspace is outside its managed root: {path}");
        }
    }

    private static void EnsurePlainDirectory(string path)
    {
        if ((new DirectoryInfo(path).Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException($"Refusing to clean a linked batch directory: {path}");
        }
    }
}
