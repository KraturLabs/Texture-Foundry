using System.Text.Json;

namespace FFXITextureLab.Core;

public sealed record CumulativeEnhancementBatchResult(
    int Attempted,
    int Completed,
    int Failed,
    EnhancementQueueSummary Queue,
    bool StoppedAfterCurrentDat = false,
    int NewGpuDatCount = 0,
    string? CrashError = null,
    bool StopRun = false);

public sealed class CumulativeEnhancementRunner
{
    private readonly FederatedLibrary _library;
    private readonly ICumulativeEnhancementWorker _worker;
    private readonly EnhancementCompatibilitySession _compatibility;

    public CumulativeEnhancementRunner(FederatedLibrary library, ICumulativeEnhancementWorker worker,
        EnhancementCompatibilitySession? compatibility = null)
    {
        _library = library;
        _worker = worker;
        _compatibility = compatibility ?? library.CreateEnhancementCompatibilitySession();
        if (!_compatibility.Recipe.Equals(library.ActiveRecipe, StringComparison.Ordinal))
            throw new InvalidDataException("The enhancement compatibility state belongs to another treatment.");
    }

    public async Task<CumulativeEnhancementBatchResult> RunNextBatchAsync(
        int batchSize = 8,
        IProgress<LibraryProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string gpuWorkloadMode = GpuWorkloadModes.FullSpeed,
        string? gpuWorkloadControlPath = null,
        string? stopAfterCurrentDatControlPath = null)
    {
        gpuWorkloadMode = GpuWorkloadModes.RequireKnown(gpuWorkloadMode);
        var candidates = _library.NextEnhancementBatch(batchSize);
        var remaining = new List<EnhancementQueueItem>();
        var preflightFailures = 0;
        var preflightReused = 0;
        foreach (var item in candidates)
        {
            try
            {
                if (_library.TryReuseQueuedVariant(item, _compatibility)) preflightReused++;
                else if (File.Exists(item.SourcePath)) remaining.Add(item);
                else throw new FileNotFoundException("The game file is missing. Choose Check installations, then try again.");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _library.MarkEnhancementFailed(item, error.Message);
                preflightFailures++;
            }
        }
        var queued = remaining.ToArray();
        if (queued.Length == 0)
        {
            return new CumulativeEnhancementBatchResult(candidates.Count, 0, preflightFailures,
                _library.PendingEnhancementQueue());
        }
        var locationId = queued[0].LocationId;
        var items = queued.Where(item => item.LocationId.Equals(locationId, StringComparison.Ordinal)).ToArray();
        var attempted = items.Length + preflightFailures + preflightReused;
        var location = _library.Locations().Single(item => item.Id == locationId);
        var byPath = items.ToDictionary(item => DatCatalog.NormalizeRelativePath(item.RelativePath),
            StringComparer.OrdinalIgnoreCase);
        var completed = 0;
        var failed = preflightFailures;
        CumulativeBatchWorkspace batch;
        try
        {
            batch = CumulativeBatchWorkspace.Create(_library.Root, location.Id, location.GameRoot, items);
        }
        catch (Exception error) when (IsDiskFull(error))
        {
            return Crashed(error, stopRun: true);
        }
        using var ownedBatch = batch;
        try
        {
            progress?.Report(new LibraryProgress("scan", 0, batch.Manifests.Count,
                $"Scanning {batch.Manifests.Count:N0} queued DATs."));
            var scanPath = Path.Combine(batch.WorkspacePath, "logs", "analyze-many.json");
            var scanResults = await _worker.AnalyzeManyAsync(
                batch.ActiveManifests,
                scanPath,
                batchProgress: ProgressAdapter("scan", batch.Manifests.Count, progress),
                cancellationToken: cancellationToken);
            batch.ApplyAnalysisResults(scanResults);
            foreach (var manifest in batch.Manifests.Where(manifest =>
                         manifest.Stages.Single(stage => stage.Name == "Analyze").Status == JobStageStatus.Completed)
                     .ToArray())
            {
                var item = byPath[DatCatalog.NormalizeRelativePath(manifest.SourceRelativePath)];
                EnhancementScanPolicy scanPolicy;
                try
                {
                    scanPolicy = _library.PersistEnhancementScanPolicy(
                        item,
                        manifest.AnalysisReportPath ?? throw new InvalidDataException(
                            $"The completed Scan omitted its report for {manifest.SourceRelativePath}."));
                    byPath[DatCatalog.NormalizeRelativePath(manifest.SourceRelativePath)] =
                        item with { ScanPolicy = scanPolicy };
                }
                catch (Exception error) when (error is InvalidDataException or JsonException or FileNotFoundException)
                {
                    // A source-specific Scan contract failure must not blame or discard the other
                    // successfully analyzed DATs in this batch.
                    _library.MarkEnhancementFailed(item, error.Message);
                    batch.Remove(manifest);
                    failed++;
                    continue;
                }
                manifest.PendingTextureIntents.Clear();
                manifest.PendingTextureIntents.AddRange(scanPolicy.KeepOriginalIntents);
                batch.Save(manifest);
            }
            RemoveFailedEntries(batch, byPath, "Analyze", ref failed);
            if (batch.Manifests.Count == 0)
            {
                return new CumulativeEnhancementBatchResult(attempted, 0, failed,
                    _library.PendingEnhancementQueue());
            }

            var recipe = items[0].RecipeId;
            await RepairSavedTransparencyAsync(recipe);
            if (batch.Manifests.Count == 0)
            {
                return new CumulativeEnhancementBatchResult(attempted, completed, failed,
                    _library.PendingEnhancementQueue(), StopAfterCurrentDatRequested(stopAfterCurrentDatControlPath));
            }
            progress?.Report(new LibraryProgress("enhance", 0, batch.Manifests.Count,
                $"Enhancing {batch.Manifests.Count:N0} new DATs with {recipe}."));
            var processPath = Path.Combine(batch.WorkspacePath, "logs", "process-many.json");
            var processResults = await _worker.ProcessManyAsync(
                batch.ActiveManifests,
                processPath,
                recipe,
                batchProgress: ProgressAdapter("enhance", batch.Manifests.Count, progress),
                cancellationToken: cancellationToken,
                gpuWorkloadMode: gpuWorkloadMode,
                gpuWorkloadControlPath: gpuWorkloadControlPath,
                stopAfterCurrentDatControlPath: stopAfterCurrentDatControlPath,
                directBuild: true,
                enhanceRecipes: _compatibility.ModelRecipes);
            var newGpuDatCount = await CountNewGpuDatWorkAsync(processResults, cancellationToken);
            foreach (var deferred in processResults.Where(result => result.Deferred))
            {
                batch.Remove(deferred.Manifest);
            }
            batch.ApplyProcessResults(processResults.Where(result => !result.Deferred).ToArray(), directBuild: true);
            RemoveFailedEntries(batch, byPath, "Process", ref failed);
            if (batch.Manifests.Count == 0)
            {
                return new CumulativeEnhancementBatchResult(
                    attempted,
                    completed,
                    failed,
                    _library.PendingEnhancementQueue(),
                    StopAfterCurrentDatRequested(stopAfterCurrentDatControlPath));
            }

            progress?.Report(new LibraryProgress("build", 0, batch.Manifests.Count,
                $"Building and validating {batch.Manifests.Count:N0} DAT variants."));
            var buildPath = Path.Combine(batch.WorkspacePath, "logs", "build-many.json");
            var buildResults = await _worker.BuildManyAsync(
                batch.ActiveManifests,
                buildPath,
                recipe,
                batchProgress: ProgressAdapter("build", batch.Manifests.Count, progress),
                cancellationToken: cancellationToken,
                directBuild: true);
            batch.ApplyBuildResults(buildResults);

            foreach (var result in buildResults)
            {
                var relative = DatCatalog.NormalizeRelativePath(result.Manifest.SourceRelativePath);
                var item = byPath[relative];
                if (!result.Completed || string.IsNullOrWhiteSpace(result.ReportPath) || !File.Exists(result.ReportPath))
                {
                    ThrowIfDiskFull(result.Error);
                    _library.MarkEnhancementFailed(item, result.Error ?? "Build did not complete.");
                    byPath.Remove(relative);
                    failed++;
                    continue;
                }
                try
                {
                    var report = JsonSerializer.Deserialize<BuildReport>(
                        await File.ReadAllTextAsync(result.ReportPath, cancellationToken),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (report is null)
                    {
                        _library.MarkEnhancementFailed(item, "Build report was empty.");
                        byPath.Remove(relative);
                        failed++;
                        continue;
                    }
                    await _library.RegisterBuiltDatAsync(
                        item, report, result.ReportPath, result.Manifest.Id, cancellationToken);
                    byPath.Remove(relative);
                    completed++;
                    _compatibility.RefreshRegisteredSource(item.SourceDatSha256);
                }
                catch (Exception error) when (error is InvalidDataException or JsonException or FileNotFoundException)
                {
                    // A source-specific report or exact-validation failure must not downgrade
                    // other successfully built DATs in the same batch.
                    _library.MarkEnhancementFailed(item, error.Message);
                    byPath.Remove(relative);
                    failed++;
                }
            }
            return new CumulativeEnhancementBatchResult(
                attempted,
                completed,
                failed,
                _library.PendingEnhancementQueue(),
                StopAfterCurrentDatRequested(stopAfterCurrentDatControlPath),
                newGpuDatCount);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (IsDiskFull(error))
        {
            // Every later DAT would fail the same way. The rest stays queued until there is room.
            return Crashed(error, stopRun: true);
        }
        catch (Exception error)
        {
            foreach (var manifest in batch.Manifests)
            {
                if (byPath.TryGetValue(DatCatalog.NormalizeRelativePath(manifest.SourceRelativePath), out var item))
                {
                    _library.MarkEnhancementFailed(item, error.Message);
                    failed++;
                }
            }
            return Crashed(error, stopRun: false);
        }

        // Saved output that lacks only the transparency fix (GitHub #13) gets just that. Whatever can't be repaired
        // stays in the batch and is enhanced as usual, so a failure here costs time, never a texture.
        async Task RepairSavedTransparencyAsync(string recipe)
        {
            var requests = batch.Manifests
                .Select(manifest => (Manifest: manifest, Saved: _library.RepairableQueuedVariant(
                    byPath[DatCatalog.NormalizeRelativePath(manifest.SourceRelativePath)], _compatibility)))
                .Where(request => request.Saved is not null)
                .Select(request => new AlphaRepairRequest(request.Manifest, request.Saved!)).ToArray();
            if (requests.Length == 0) return;
            progress?.Report(new LibraryProgress("repair", 0, requests.Length,
                $"Updating the transparency of {requests.Length:N0} saved DATs."));
            IReadOnlyList<BuildBatchWorkerResult> results;
            try
            {
                results = await _worker.RepairAlphaManyAsync(requests,
                    Path.Combine(batch.WorkspacePath, "logs", "repair-alpha-many.json"), recipe,
                    ProgressAdapter("repair", requests.Length, progress), cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException && !IsDiskFull(error))
            {
                return;
            }
            foreach (var result in results.Where(result => result.Completed && File.Exists(result.ReportPath)))
            {
                var relative = DatCatalog.NormalizeRelativePath(result.Manifest.SourceRelativePath);
                var item = byPath[relative];
                try
                {
                    var report = JsonSerializer.Deserialize<BuildReport>(
                        await File.ReadAllTextAsync(result.ReportPath!, cancellationToken),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                        ?? throw new InvalidDataException("The repair report was empty.");
                    await _library.RegisterBuiltDatAsync(
                        item, report, result.ReportPath!, result.Manifest.Id, cancellationToken);
                }
                catch (Exception error) when (error is InvalidDataException or JsonException or FileNotFoundException)
                {
                    continue;
                }
                batch.Remove(result.Manifest);
                byPath.Remove(relative);
                completed++;
                _compatibility.RefreshRegisteredSource(item.SourceDatSha256);
            }
        }

        CumulativeEnhancementBatchResult Crashed(Exception error, bool stopRun) => new(
            attempted, completed, failed, _library.PendingEnhancementQueue(),
            StopAfterCurrentDatRequested(stopAfterCurrentDatControlPath),
            CrashError: error.Message, StopRun: stopRun);
    }

    internal static bool IsDiskFull(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            // ERROR_DISK_FULL and ERROR_HANDLE_DISK_FULL
            if (error.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027) || IsDiskFull(error.Message))
            {
                return true;
            }
        }
        return false;
    }

    // Windows, Python (errno 28) and SQLite word it differently.
    private static bool IsDiskFull(string message) =>
        new[] { "not enough space", "No space left", "Errno 28]", "disk is full" }
            .Any(text => message.Contains(text, StringComparison.OrdinalIgnoreCase));

    private static void ThrowIfDiskFull(string? workerError)
    {
        if (workerError is not null && IsDiskFull(workerError)) throw new IOException(workerError);
    }

    private static bool StopAfterCurrentDatRequested(string? controlPath) =>
        !string.IsNullOrWhiteSpace(controlPath) && File.Exists(controlPath);

    private static async Task<int> CountNewGpuDatWorkAsync(
        IEnumerable<ProcessBatchWorkerResult> results,
        CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var result in results.Where(result =>
                     !result.Deferred && result.Completed &&
                     !string.IsNullOrWhiteSpace(result.ReportPath) &&
                     File.Exists(result.ReportPath)))
        {
            var report = JsonSerializer.Deserialize<ProcessReport>(
                await File.ReadAllTextAsync(result.ReportPath!, cancellationToken),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (report?.PerformedNewGpuWork == true)
            {
                count++;
            }
        }
        return count;
    }

    private void RemoveFailedEntries(
        CumulativeBatchWorkspace batch,
        IReadOnlyDictionary<string, EnhancementQueueItem> byPath,
        string stage,
        ref int failed)
    {
        var failedEntries = batch.Manifests.Where(manifest =>
            manifest.Stages.Single(item => item.Name == stage).Status != JobStageStatus.Completed).ToArray();
        foreach (var manifest in failedEntries)
        {
            ThrowIfDiskFull(manifest.LastError);
            var item = byPath[DatCatalog.NormalizeRelativePath(manifest.SourceRelativePath)];
            _library.MarkEnhancementFailed(item, manifest.LastError ?? $"{stage} did not complete.");
            batch.Remove(manifest);
            failed++;
        }
    }

    private static IProgress<WorkerProgressEvent>? ProgressAdapter(
        string phase,
        int total,
        IProgress<LibraryProgress>? progress)
    {
        if (progress is null)
        {
            return null;
        }
        var completedDatCount = 0;
        string? currentSourcePath = null;
        return new SynchronousProgress<WorkerProgressEvent>(value =>
        {
            if (value.Type.Equals("batch-progress", StringComparison.OrdinalIgnoreCase))
            {
                completedDatCount = Math.Clamp(value.Current ?? completedDatCount, 0, total);
                currentSourcePath = value.SourcePath ?? currentSourcePath;
                progress.Report(new LibraryProgress(
                    phase,
                    completedDatCount,
                    total,
                    value.Message,
                    value.Phase,
                    currentSourcePath));
                return;
            }
            progress.Report(new LibraryProgress(
                phase,
                completedDatCount,
                total,
                value.Message,
                value.Phase,
                currentSourcePath,
                value.Current,
                value.Total,
                value.GpuWorkloadMode));
        });
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
