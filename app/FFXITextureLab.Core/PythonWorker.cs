using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public sealed record AnalysisWorkerResult(string ReportPath, AnalysisReport Report);
public sealed record AnalysisBatchWorkerResult(
    JobManifest Manifest,
    bool Completed,
    string? ReportPath,
    string? StatusSummary,
    bool ProcessAllowed,
    string? Error);
public sealed record ProcessWorkerResult(string ReportPath, ProcessReport Report);
public sealed record AppearancePreviewWorkerResult(string ReportPath, AppearancePreviewReport Report);
public sealed record ProcessBatchWorkerResult(
    JobManifest Manifest,
    bool Completed,
    string? ReportPath,
    string? GalleryPath,
    string? StatusSummary,
    string? Error,
    string? SelectedVariant = null,
    bool Deferred = false);
public sealed record WorkerProgressEvent(
    string Type,
    string Message,
    string? Phase,
    int? Current,
    int? Total,
    string? SourcePath,
    string? GpuWorkloadMode = null);

public sealed class WorkerProgressCadence(TimeSpan? minimumInterval = null)
{
    private readonly TimeSpan _minimumInterval = minimumInterval ?? TimeSpan.FromMilliseconds(100);
    private DateTimeOffset _lastBatchPublishedAt = DateTimeOffset.MinValue;
    private (string? Phase, int? Current, int? Total, string? SourcePath)? _lastBatchProgress;

    public bool ShouldPublish(
        string? type,
        string? phase,
        int? current,
        int? total,
        string? sourcePath,
        DateTimeOffset now)
    {
        if (!string.Equals(type, "batch-progress", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var signature = (phase, current, total, sourcePath);
        var isMeaningfulTransition = _lastBatchProgress is null ||
            !_lastBatchProgress.Value.Equals(signature);
        if (current is null || total is null || current == total || isMeaningfulTransition ||
            now - _lastBatchPublishedAt >= _minimumInterval)
        {
            _lastBatchProgress = signature;
            _lastBatchPublishedAt = now;
            return true;
        }
        return false;
    }
}
public sealed record BuildWorkerResult(string ReportPath, BuildReport Report);
public sealed record BuildBatchWorkerResult(
    JobManifest Manifest,
    bool Completed,
    string? ReportPath,
    string? PackRoot,
    string? Variant,
    string? StatusSummary,
    string? Error);
public sealed record AlphaRepairRequest(JobManifest Manifest, RepairableSavedVariant Saved);
public sealed record CatalogPreviewResult(string OutputDirectory, string ContactSheetPath);

public interface ICumulativeEnhancementWorker
{
    Task<IReadOnlyList<AnalysisBatchWorkerResult>> AnalyzeManyAsync(
        IReadOnlyList<JobManifest> manifests,
        string resultPath,
        IProgress<string>? progress = null,
        IProgress<WorkerProgressEvent>? batchProgress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProcessBatchWorkerResult>> ProcessManyAsync(
        IReadOnlyList<JobManifest> manifests,
        string resultPath,
        string variant,
        IProgress<string>? progress = null,
        IProgress<WorkerProgressEvent>? batchProgress = null,
        CancellationToken cancellationToken = default,
        string gpuWorkloadMode = GpuWorkloadModes.FullSpeed,
        string? gpuWorkloadControlPath = null,
        string? stopAfterCurrentDatControlPath = null,
        bool directBuild = false,
        EnhanceRecipes? enhanceRecipes = null);

    Task<IReadOnlyList<BuildBatchWorkerResult>> BuildManyAsync(
        IReadOnlyList<JobManifest> manifests,
        string resultPath,
        string variant,
        IProgress<string>? progress = null,
        IProgress<WorkerProgressEvent>? batchProgress = null,
        CancellationToken cancellationToken = default,
        bool directBuild = false);

    /// <summary>Rewrites only the transparency of DATs saved before the transparency fix (GitHub #13), without the
    /// AI. A DAT missing from the completed results is enhanced the ordinary way.</summary>
    Task<IReadOnlyList<BuildBatchWorkerResult>> RepairAlphaManyAsync(
        IReadOnlyList<AlphaRepairRequest> requests,
        string resultPath,
        string variant,
        IProgress<WorkerProgressEvent>? batchProgress = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BuildBatchWorkerResult>>([]);

    /// <summary>Keeps the normal maps of builds about to be deleted, for the builds that replace them.</summary>
    Task CarryOverNormalMapsAsync(
        string storeRoot,
        IReadOnlyList<SupersededBuild> builds,
        string jobPath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed class PythonWorker : ICumulativeEnhancementWorker, IInstallationCatalogProvider
{
    // Bump when structural DAT parsing/extraction semantics change.
    public const int CatalogInspectionVersion = 1;
    // Bump for catalog composition/presentation changes that should rebuild logical membership
    // while continuing to reuse unchanged per-DAT inspection records.
    public const int CatalogCompositionVersion = 3;

    public static (string PolicySha256, string Context) CatalogDiscoveryContext(
        string projectRoot, string tableFingerprint)
    {
        string ConfigHash(string name) => FileHash.Sha256(Path.Combine(projectRoot, "config", name));
        static string Hash(string value) => Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        // Match the existing PolicySet identity. This is the inspection policy input.
        var policy = ConfigHash("texture_policy_profiles.json");
        // These inputs only require recomposition, not invalidation of per-DAT inspections.
        var context = Hash(string.Join('\n', CatalogInspectionVersion.ToString(
            System.Globalization.CultureInfo.InvariantCulture),
            CatalogCompositionVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            policy, tableFingerprint,
            ConfigHash("dat_identities.json"), ConfigHash("catalog_identity_index.json"),
            ConfigHash("collection_definitions.json"), ConfigHash("ui_map_dat_exclusions.json")));
        return (policy, context);
    }

    IReadOnlySet<string> IInstallationCatalogProvider.ExcludedDatPaths =>
        UiMapDatExclusions.Load(Path.Combine(_projectRoot, "config", "ui_map_dat_exclusions.json"));

    public static bool CatalogDiscoveryIsCurrent(string path, string context)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("discovery_context", out var stored) &&
                   stored.ValueKind == JsonValueKind.String && stored.GetString() == context;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
    public static string? ReadCatalogDiscoveryCounts(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            cancellationToken.ThrowIfCancellationRequested();
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("discovery_counts", out var counts) ||
                counts.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            foreach (var name in new[] { "reused", "scanned", "changed" })
            {
                if (!counts.TryGetProperty(name, out var count) || count.ValueKind != JsonValueKind.Number ||
                    !count.TryGetInt64(out var value) || value < 0)
                {
                    return null;
                }
            }
            return counts.GetRawText();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Optional telemetry cannot reject a valid catalog; cancellation still wins.
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private readonly string _projectRoot;
    private readonly string _pythonPath;
    private PersistentProcessSession? _persistentProcessSession;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public ProcessingEngineSettings EngineSettings { get; }

    public PythonWorker(string projectRoot)
        : this(projectRoot, new ProcessingEngineSettings(projectRoot)) { }

    public PythonWorker(string projectRoot, ProcessingEngineSettings engineSettings)
    {
        _projectRoot = Path.GetFullPath(projectRoot);
        EngineSettings = engineSettings;
        // One packaged CUDA environment serves every worker; a missing or incomplete
        // installation fails here, before any window depends on it.
        _pythonPath = PackagedEnvironment.ResolvePython(_projectRoot);
    }

    public IAsyncDisposable BeginEnhancementProcessSession()
    {
        if (_persistentProcessSession is not null)
        {
            throw new InvalidOperationException("An enhancement processing session is already active.");
        }
        _persistentProcessSession = new PersistentProcessSession(this);
        return _persistentProcessSession;
    }

    public async Task<AnalysisWorkerResult> AnalyzeAsync(
        JobManifest manifest,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var manifestPath = Path.Combine(manifest.WorkspacePath, "job.json");
        await RunWorkerAsync(
            ["-m", "ffxi_texture_lab.app_worker", "analyze", "--job", manifestPath],
            progress,
            cancellationToken);

        var reportPath = Path.Combine(manifest.WorkspacePath, "artifacts", "analysis-report.json");
        var report = await ReadReportAsync<AnalysisReport>(reportPath, cancellationToken);
        if (!report.AnalysisSucceeded)
        {
            throw new InvalidDataException("The analysis report did not pass its safety checks.");
        }

        return new AnalysisWorkerResult(reportPath, report);
    }

    public async Task<IReadOnlyList<AnalysisBatchWorkerResult>> AnalyzeManyAsync(
        IReadOnlyList<JobManifest> manifests,
        string resultPath,
        IProgress<string>? progress = null,
        IProgress<WorkerProgressEvent>? batchProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (manifests.Count == 0)
        {
            return [];
        }
        var jobsPath = await WriteJobListAsync(manifests, resultPath, cancellationToken);
        await RunWorkerAsync(
            ["-m", "ffxi_texture_lab.app_worker", "analyze-many", "--job-list", jobsPath,
                "--result", Path.GetFullPath(resultPath)],
            progress,
            cancellationToken,
            batchProgress);
        var batch = await ReadReportAsync<BatchWorkerReport>(resultPath, cancellationToken);
        var batchRows = IndexBatchRows(batch);
        var rows = new List<AnalysisBatchWorkerResult>();
        foreach (var manifest in manifests)
        {
            var row = FindBatchRow(batchRows, manifest);
            if (row is null || !row.Status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(row.ReportPath))
            {
                rows.Add(new AnalysisBatchWorkerResult(
                    manifest,
                    false,
                    row?.ReportPath,
                    row?.StatusSummary,
                    false,
                    row?.Error ?? "The batch worker did not return a completed scan result for this DAT."));
                continue;
            }
            rows.Add(new AnalysisBatchWorkerResult(
                manifest,
                true,
                row.ReportPath,
                row.StatusSummary,
                row.ProcessAllowed,
                null));
        }
        return rows;
    }

    public async Task<ProcessWorkerResult> ProcessAsync(
        JobManifest manifest,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var manifestPath = Path.Combine(manifest.WorkspacePath, "job.json");
        await RunWorkerAsync(
            ["-m", "ffxi_texture_lab.app_worker", "process", "--job", manifestPath],
            progress,
            cancellationToken);
        var reportPath = Path.Combine(
            manifest.WorkspacePath,
            "artifacts",
            "process",
            "process-report.json");
        var report = await ReadReportAsync<ProcessReport>(reportPath, cancellationToken);
        if (!report.Status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(report.Gallery))
        {
            throw new InvalidDataException("Processing did not produce a completed review set.");
        }

        return new ProcessWorkerResult(reportPath, report);
    }

    public async Task<IReadOnlyList<ProcessBatchWorkerResult>> ProcessManyAsync(
        IReadOnlyList<JobManifest> manifests,
        string resultPath,
        string variant,
        IProgress<string>? progress = null,
        IProgress<WorkerProgressEvent>? batchProgress = null,
        CancellationToken cancellationToken = default,
        string gpuWorkloadMode = GpuWorkloadModes.FullSpeed,
        string? gpuWorkloadControlPath = null,
        string? stopAfterCurrentDatControlPath = null,
        bool directBuild = false,
        EnhanceRecipes? enhanceRecipes = null)
    {
        if (manifests.Count == 0)
        {
            return [];
        }
        if (!BuildVariants.IsKnown(variant))
        {
            throw new ArgumentException($"Unknown enhancement appearance: {variant}", nameof(variant));
        }
        gpuWorkloadMode = GpuWorkloadModes.RequireKnown(gpuWorkloadMode);
        var jobsPath = await WriteJobListAsync(manifests, resultPath, cancellationToken);
        var arguments = new List<string>
        {
            "-m", "ffxi_texture_lab.app_worker", "process-many",
            "--job-list", jobsPath,
            "--result", Path.GetFullPath(resultPath),
            "--variant", variant,
            "--gpu-mode", gpuWorkloadMode,
        };
        if (!string.IsNullOrWhiteSpace(gpuWorkloadControlPath))
        {
            arguments.Add("--gpu-mode-control");
            arguments.Add(Path.GetFullPath(gpuWorkloadControlPath));
        }
        if (!string.IsNullOrWhiteSpace(stopAfterCurrentDatControlPath))
        {
            arguments.Add("--stop-after-current-dat-control");
            arguments.Add(Path.GetFullPath(stopAfterCurrentDatControlPath));
        }
        if (directBuild)
        {
            arguments.Add("--direct-build");
        }
        var recipesJson = RecipesArgument(enhanceRecipes);
        if (recipesJson is not null)
        {
            arguments.AddRange(["--enhance-recipes", recipesJson]);
        }
        if (_persistentProcessSession is { } persistentSession)
        {
            await persistentSession.ProcessManyAsync(
                jobsPath,
                Path.GetFullPath(resultPath),
                variant,
                gpuWorkloadMode,
                gpuWorkloadControlPath,
                stopAfterCurrentDatControlPath,
                directBuild,
                recipesJson,
                progress,
                batchProgress,
                cancellationToken);
        }
        else
        {
            await RunWorkerAsync(arguments, progress, cancellationToken, batchProgress);
        }

        var batch = await ReadReportAsync<BatchWorkerReport>(resultPath, cancellationToken);
        var batchRows = IndexBatchRows(batch);
        var rows = new List<ProcessBatchWorkerResult>();
        foreach (var manifest in manifests)
        {
            var row = FindBatchRow(batchRows, manifest);
            if (row is not null && row.Status.Equals("deferred", StringComparison.OrdinalIgnoreCase))
            {
                rows.Add(new ProcessBatchWorkerResult(
                    manifest,
                    false,
                    null,
                    null,
                    null,
                    null,
                    null,
                    true));
                continue;
            }
            if (row is null || !row.Status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(row.ReportPath))
            {
                rows.Add(new ProcessBatchWorkerResult(
                    manifest,
                    false,
                    row?.ReportPath,
                    row?.GalleryPath,
                    row?.StatusSummary,
                    row?.Error ?? "The batch worker did not return a completed result for this DAT.",
                    null));
                continue;
            }
            rows.Add(new ProcessBatchWorkerResult(
                manifest,
                true,
                row.ReportPath,
                row.GalleryPath,
                row.StatusSummary,
                null,
                variant));
        }
        return rows;
    }

    public async Task<AppearancePreviewWorkerResult> PreviewAppearancesAsync(
        IReadOnlyList<JobManifest> manifests,
        string outputRoot,
        int limit = 10,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        string? customModelId = null,
        bool exactSamples = false,
        string? customModelRoot = null,
        ModelRecipe? modelRecipe = null,
        string? selectedVariant = null,
        EnhanceRecipes? enhanceRecipes = null)
    {
        if (manifests.Count == 0)
        {
            throw new ArgumentException("Appearance preview requires scanned DATs.", nameof(manifests));
        }
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "Preview limit must be positive.");
        }
        outputRoot = Path.GetFullPath(outputRoot);
        Directory.CreateDirectory(outputRoot);
        var reportPath = Path.Combine(outputRoot, "appearance-preview-report.json");
        var jobsPath = await WritePreviewJobListAsync(manifests, reportPath, cancellationToken);
        var arguments = new List<string>
            {
                "-m", "ffxi_texture_lab.app_worker", "preview-appearances",
                "--job-list", jobsPath,
                "--output", outputRoot,
                "--limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
        if (customModelId is not null)
        {
            arguments.AddRange(["--custom-model-id", customModelId]);
            if (customModelRoot is not null) arguments.AddRange(["--custom-model-root", customModelRoot]);
        }
        if (exactSamples) arguments.Add("--exact-samples");
        if (selectedVariant is not null)
        {
            if (!BuildVariants.IsKnown(selectedVariant))
                throw new ArgumentException("The comparison appearance is not supported.", nameof(selectedVariant));
            arguments.AddRange(["--selected-variant", selectedVariant]);
        }
        if (modelRecipe is not null)
        {
            if (customModelId is not null) throw new ArgumentException("Choose one recipe, not another model selection.");
            arguments.AddRange(["--model-recipe", JsonSerializer.Serialize(modelRecipe, CustomModelService.JsonOptions)]);
            if (customModelRoot is not null) arguments.AddRange(["--custom-model-root", customModelRoot]);
        }
        if (RecipesArgument(enhanceRecipes) is { } enhanceRecipesJson)
        {
            if (customModelId is not null || modelRecipe is not null)
                throw new ArgumentException("Enhance recipes cannot be combined with another model selection.");
            arguments.AddRange(["--enhance-recipes", enhanceRecipesJson]);
        }
        await RunWorkerAsync(arguments, progress, cancellationToken);
        var report = await ReadReportAsync<AppearancePreviewReport>(reportPath, cancellationToken);
        if (!report.Status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
            report.SampleCount <= 0 || string.IsNullOrWhiteSpace(report.ReviewReport) ||
            !File.Exists(report.ReviewReport))
        {
            throw new InvalidDataException("Appearance preview did not produce a valid comparison set.");
        }
        return new AppearancePreviewWorkerResult(reportPath, report);
    }

    /// <summary>The Default recipes are passed implicitly so the established worker path is byte-for-byte unchanged.</summary>
    private static string? RecipesArgument(EnhanceRecipes? recipes) =>
        recipes is null || recipes.IsDefault ? null : recipes.ToJson().ToJsonString();

    private async Task<string> WriteJobListAsync(
        IReadOnlyList<JobManifest> manifests,
        string resultPath,
        CancellationToken cancellationToken)
    {
        var path = Path.ChangeExtension(Path.GetFullPath(resultPath), ".jobs.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var jobs = manifests.Select(manifest =>
            Path.GetFullPath(Path.Combine(manifest.WorkspacePath, "job.json"))).ToArray();
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(jobs), cancellationToken);
        return path;
    }

    private static async Task<string> WritePreviewJobListAsync(
        IReadOnlyList<JobManifest> manifests,
        string resultPath,
        CancellationToken cancellationToken)
    {
        var result = Path.GetFullPath(resultPath);
        var directory = Path.Combine(Path.GetDirectoryName(result)!, "preview-jobs");
        Directory.CreateDirectory(directory);
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        };
        var paths = new List<string>(manifests.Count);
        for (var index = 0; index < manifests.Count; index++)
        {
            var path = Path.Combine(directory, $"{index:D2}.json");
            await File.WriteAllTextAsync(
                path,
                JsonSerializer.Serialize(manifests[index], options),
                cancellationToken);
            paths.Add(path);
        }
        var listPath = Path.ChangeExtension(result, ".jobs.json");
        await File.WriteAllTextAsync(listPath, JsonSerializer.Serialize(paths), cancellationToken);
        return listPath;
    }

    private static IReadOnlyDictionary<string, BatchWorkerRow> IndexBatchRows(BatchWorkerReport batch)
    {
        var rows = new Dictionary<string, BatchWorkerRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in batch.Results)
        {
            var path = Path.GetFullPath(row.JobPath);
            if (!rows.TryAdd(path, row))
            {
                throw new InvalidDataException($"The batch worker returned duplicate results for {path}.");
            }
        }
        return rows;
    }

    private static BatchWorkerRow? FindBatchRow(
        IReadOnlyDictionary<string, BatchWorkerRow> batchRows,
        JobManifest manifest)
    {
        var manifestPath = Path.GetFullPath(Path.Combine(manifest.WorkspacePath, "job.json"));
        return batchRows.GetValueOrDefault(manifestPath);
    }

    public async Task<BuildWorkerResult> BuildAsync(
        JobManifest manifest,
        string variant,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var manifestPath = Path.Combine(manifest.WorkspacePath, "job.json");
        await RunWorkerAsync(
            ["-m", "ffxi_texture_lab.app_worker", "build", "--job", manifestPath, "--variant", variant],
            progress,
            cancellationToken);
        var reportPath = Path.Combine(
            manifest.WorkspacePath,
            "artifacts",
            "build",
            "build-report.json");
        var report = await ReadReportAsync<BuildReport>(reportPath, cancellationToken);
        if (!report.Status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
            !report.ValidationPassed ||
            string.IsNullOrWhiteSpace(report.PackRoot) ||
            !Directory.Exists(report.PackRoot) ||
            !File.Exists(report.OutputDat))
        {
            throw new InvalidDataException("Build did not produce a fully validated pack.");
        }

        return new BuildWorkerResult(reportPath, report);
    }

    public async Task<IReadOnlyList<BuildBatchWorkerResult>> BuildManyAsync(
        IReadOnlyList<JobManifest> manifests,
        string resultPath,
        string variant,
        IProgress<string>? progress = null,
        IProgress<WorkerProgressEvent>? batchProgress = null,
        CancellationToken cancellationToken = default,
        bool directBuild = false)
    {
        if (manifests.Count == 0)
        {
            return [];
        }
        if (!BuildVariants.IsKnown(variant))
        {
            throw new ArgumentException($"Unknown build appearance: {variant}", nameof(variant));
        }
        var jobsPath = await WriteJobListAsync(manifests, resultPath, cancellationToken);
        var arguments = new List<string>
        {
                "-m", "ffxi_texture_lab.app_worker", "build-many",
                "--job-list", jobsPath,
                "--result", Path.GetFullPath(resultPath),
                "--variant", variant,
        };
        if (directBuild)
        {
            arguments.Add("--direct-build");
        }
        await RunWorkerAsync(arguments, progress, cancellationToken, batchProgress);
        var batch = await ReadReportAsync<BatchWorkerReport>(resultPath, cancellationToken);
        var batchRows = IndexBatchRows(batch);
        var rows = new List<BuildBatchWorkerResult>();
        foreach (var manifest in manifests)
        {
            var row = FindBatchRow(batchRows, manifest);
            var completed = row is not null &&
                row.Status.Equals("completed", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(row.ReportPath) &&
                !string.IsNullOrWhiteSpace(row.PackRoot) &&
                !string.IsNullOrWhiteSpace(row.Variant) &&
                !string.IsNullOrWhiteSpace(row.StatusSummary);
            rows.Add(new BuildBatchWorkerResult(
                manifest,
                completed,
                row?.ReportPath,
                row?.PackRoot,
                row?.Variant,
                row?.StatusSummary,
                completed ? null : row?.Error ?? "The batch worker did not return a completed build for this DAT."));
        }
        return rows;
    }

    public async Task<IReadOnlyList<BuildBatchWorkerResult>> RepairAlphaManyAsync(
        IReadOnlyList<AlphaRepairRequest> requests,
        string resultPath,
        string variant,
        IProgress<WorkerProgressEvent>? batchProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (requests.Count == 0) return [];
        resultPath = Path.GetFullPath(resultPath);
        var repairsPath = Path.ChangeExtension(resultPath, ".jobs.json");
        Directory.CreateDirectory(Path.GetDirectoryName(repairsPath)!);
        await File.WriteAllTextAsync(repairsPath, JsonSerializer.Serialize(requests.Select(request => new
        {
            job = Path.GetFullPath(Path.Combine(request.Manifest.WorkspacePath, "job.json")),
            savedDat = request.Saved.ObjectPath,
            savedDatSha256 = request.Saved.ObjectSha256,
            savedReport = request.Saved.ReportPath,
            savedReportSha256 = request.Saved.ReportSha256,
        })), cancellationToken);
        await RunWorkerAsync(
            ["-m", "ffxi_texture_lab.app_worker", "repair-alpha-many", "--repairs", repairsPath,
                "--result", resultPath, "--variant", variant],
            null, cancellationToken, batchProgress);
        var rows = IndexBatchRows(await ReadReportAsync<BatchWorkerReport>(resultPath, cancellationToken));
        return requests.Select(request =>
        {
            var row = FindBatchRow(rows, request.Manifest);
            return new BuildBatchWorkerResult(request.Manifest,
                row?.Status == "completed" && !string.IsNullOrWhiteSpace(row.ReportPath),
                row?.ReportPath, row?.PackRoot, row?.Variant, row?.StatusSummary, row?.Error);
        }).ToArray();
    }

    public async Task CarryOverNormalMapsAsync(
        string storeRoot,
        IReadOnlyList<SupersededBuild> builds,
        string jobPath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Without a store no map was ever made.
        if (builds.Count == 0 || !Directory.Exists(storeRoot)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(jobPath)!);
        await File.WriteAllTextAsync(jobPath, JsonSerializer.Serialize(new
        {
            outputRoot = Path.GetFullPath(storeRoot),
            builds = builds.Select(build => new
            {
                path = build.CurrentObjectPath,
                sha256 = build.CurrentObjectSha256,
                olderSha256 = build.ObjectSha256,
            }),
        }), cancellationToken);
        try
        {
            await RunWorkerAsync(
                ["-m", "ffxi_texture_lab.app_worker", "normal-maps-carry", "--job", jobPath], progress, cancellationToken);
        }
        finally
        {
            File.Delete(jobPath);
        }
    }

    /// <summary>Makes the missing normal and height maps for <paramref name="job"/>'s sources, then refreshes the
    /// link folders and, when asked, the XIris pack; or, with Prune, removes the maps no source uses. Maps
    /// already made are kept; cancelling loses at most the texture in progress.</summary>
    public async Task MakeNormalMapsAsync(
        NormalMapJob job,
        string jobPath,
        string? gpuControlPath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await WriteNormalMapJobAsync(job, jobPath, cancellationToken);
        try
        {
            var arguments = new List<string> { "-m", "ffxi_texture_lab.app_worker", "normal-maps", "--job", jobPath };
            if (gpuControlPath is not null)
            {
                arguments.AddRange(["--gpu-control", gpuControlPath]);
            }
            if (job.Prune)
            {
                arguments.Add("--prune");
            }
            await RunWorkerAsync(arguments, progress, cancellationToken);
        }
        finally
        {
            File.Delete(jobPath);
        }
    }

    private static async Task WriteNormalMapJobAsync(NormalMapJob job, string jobPath, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(jobPath)!);
        var payload = new
        {
            outputRoot = Path.GetFullPath(job.StoreRoot),
            viewsRoot = Path.GetFullPath(job.ViewRoot),
            xiris = job.Xiris,
            remakeOlder = job.RemakeOlder,
            sets = job.Sets ?? [],
            missing = job.Missing ?? [],
            generate = job.Generate,
            colors = job.Colors,
            sources = job.Sources.Select(source => new
            {
                path = source.Path,
                relativePath = source.RelativePath,
                sha256 = source.Sha256,
                view = source.View,
            }),
        };
        await File.WriteAllTextAsync(jobPath, JsonSerializer.Serialize(payload), cancellationToken);
    }

    /// <summary>How many maps the store holds, its size, and how many of the maps <paramref name="job"/>'s sources
    /// use were made with an older recipe.</summary>
    public async Task<NormalMapStatus> NormalMapStatusAsync(
        NormalMapJob job, string jobPath, CancellationToken cancellationToken = default)
    {
        var resultPath = Path.ChangeExtension(jobPath, ".result.json");
        try
        {
            await WriteNormalMapJobAsync(job, jobPath, cancellationToken);
            await RunWorkerAsync(
                ["-m", "ffxi_texture_lab.app_worker", "normal-maps-status", "--job", jobPath, "--result", resultPath],
                null,
                cancellationToken);
            return await ReadReportAsync<NormalMapStatus>(resultPath, cancellationToken);
        }
        finally
        {
            File.Delete(jobPath);
            File.Delete(resultPath);
        }
    }

    /// <summary>Whether this installation runs on DirectML, decided as the worker does (inference_settings.py):
    /// a developer's choice, otherwise the installed build (a CUDA PyTorch is named torch-...+cu...).</summary>
    public bool UsesDirectMl
    {
        get
        {
            if (EngineSettings.SessionBackend != ProcessingEngineSettings.DefaultBackend)
                return EngineSettings.SessionBackend == "directml";
            var packages = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_pythonPath)!, "..", "Lib", "site-packages"));
            return Directory.Exists(packages) && !Directory.EnumerateDirectories(packages, "torch-*+cu*.dist-info").Any();
        }
    }

    /// <summary>The normal-map model's main file: PBRFusion 4 itself (CUDA) or its converted weights (DirectML).</summary>
    public string NormalMapModelPath => UsesDirectMl
        ? Path.Combine(_projectRoot, "models", "pbrfusion4", "pbrfusion4-depth-fp16.onnx.data")
        : Path.Combine(_projectRoot, "models", "pbrfusion4", "PBRFusion4.safetensors");

    /// <summary>Downloads the pinned normal-map model (4.3 GB, or 1.9 GB converted for DirectML) and checks its hash.</summary>
    public Task DownloadNormalMapModelAsync(IProgress<string>? progress, CancellationToken cancellationToken) =>
        RunWorkerAsync(["-m", "ffxi_texture_lab.app_worker", "normal-maps-download"], progress, cancellationToken);

    /// <summary>The graphics card's memory and how many of these DATs' textures it has too little for: an estimate
    /// from the scan cache, without loading any model. Null when the card's memory can't be read.</summary>
    public async Task<GpuCapacity?> CheckGpuCapacityAsync(
        IReadOnlyCollection<string> inventorySha256s,
        string workDirectory,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(workDirectory);
        var id = Guid.NewGuid().ToString("N");
        var datsPath = Path.Combine(workDirectory, $"gpu-capacity-{id}.json");
        var resultPath = Path.Combine(workDirectory, $"gpu-capacity-{id}.result.json");
        try
        {
            await File.WriteAllTextAsync(datsPath, JsonSerializer.Serialize(inventorySha256s), cancellationToken);
            await RunWorkerAsync(
                [
                    "-m", "ffxi_texture_lab.app_worker", "gpu-capacity",
                    "--structural-cache", Path.Combine(ProjectLocator.UserCacheRoot(), "catalog-structural-v1.json"),
                    "--dats", datsPath,
                    "--result", resultPath,
                ],
                null,
                cancellationToken);
            var capacity = await ReadReportAsync<GpuCapacity>(resultPath, cancellationToken);
            // No textures counted (nothing scanned yet) would read as "enough for everything": say nothing instead.
            return capacity is { CardBytes: > 0, TextureCount: > 0 } ? capacity : null;
        }
        finally
        {
            File.Delete(datsPath);
            File.Delete(resultPath);
        }
    }

    public async Task<CatalogPreviewResult> GenerateCatalogPreviewAsync(
        string sourceDatPath,
        string outputDirectory,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(sourceDatPath);
        var output = Path.GetFullPath(outputDirectory);
        progress?.Report("Extracting this DAT's textures for preview…");
        await RunWorkerAsync(
            ["-m", "ffxi_texture_lab.extract_dat", source, "--output", output],
            progress,
            cancellationToken);
        var contactSheet = Path.Combine(output, "contact-sheet.png");
        if (!File.Exists(contactSheet))
        {
            throw new InvalidDataException("No previewable textures were produced for this DAT.");
        }

        return new CatalogPreviewResult(output, contactSheet);
    }


    public async Task<DatCatalog> BuildStarterCatalogAsync(
        string gameRootPath,
        string outputPath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        DiscoveryInventorySnapshot? inventory = null,
        string? previousCatalogPath = null)
    {
        var gameRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRootPath));
        var output = Path.GetFullPath(outputPath);
        var identities = Path.Combine(_projectRoot, "config", "dat_identities.json");
        var identityIndex = Path.Combine(_projectRoot, "config", "catalog_identity_index.json");
        var definitions = Path.Combine(_projectRoot, "config", "collection_definitions.json");
        var exclusions = Path.Combine(_projectRoot, "config", "ui_map_dat_exclusions.json");
        var structuralCache = Path.Combine(
            ProjectLocator.UserCacheRoot(), "catalog-structural-v1.json");
        progress?.Report("Preparing a read-only catalog scan…");
        var arguments = new List<string>
            {
                "-m", "ffxi_texture_lab.catalog_bootstrap",
                "--game-root", gameRoot,
                "--output", output,
                "--verified-identities", identities,
                "--identity-index", identityIndex,
                "--collection-definitions", definitions,
                "--excluded-dats", exclusions,
                "--structural-cache", structuralCache,
            };
        var manifestPath = output + ".inventory.json";
        try
        {
            if (inventory is not null)
            {
                var context = CatalogDiscoveryContext(_projectRoot, inventory.TableFingerprint);
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                await Task.Run(() => File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
                {
                    inventory.GameRoot, inventory.Files,
                    InspectionVersion = CatalogInspectionVersion,
                    PolicySha256 = context.PolicySha256,
                    DiscoveryContext = context.Context,
                }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })), cancellationToken);
                arguments.AddRange(["--inventory-manifest", manifestPath]);
                if (previousCatalogPath is not null)
                {
                    arguments.AddRange(["--previous-catalog", previousCatalogPath]);
                }
            }
            await RunWorkerAsync(arguments, progress, cancellationToken);
        }
        finally
        {
            try
            {
                File.Delete(manifestPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // This disposable transport file is not published state. Cleanup must not
                // replace a worker failure or reject an otherwise complete valid catalog.
            }
        }
        if (!File.Exists(output))
        {
            throw new InvalidDataException("The catalog scan finished without producing a catalog.");
        }
        return await Task.Run(() => DatCatalog.Load(output, gameRoot), cancellationToken);
    }

    bool IInstallationCatalogProvider.IsCurrent(string catalogPath, string tableFingerprint) =>
        CatalogDiscoveryIsCurrent(catalogPath, CatalogDiscoveryContext(_projectRoot, tableFingerprint).Context);

    string IInstallationCatalogProvider.CreateCandidatePath(string gameRoot)
    {
        var stablePath = DatCatalogLocator.StarterCatalogPath(_projectRoot, gameRoot);
        return Path.Combine(Path.GetDirectoryName(stablePath)!,
            $"{Path.GetFileNameWithoutExtension(stablePath)}.candidate-{Guid.NewGuid():N}.json");
    }

    Task<DatCatalog> IInstallationCatalogProvider.BuildAsync(
        DiscoveryInventorySnapshot inventory,
        string outputPath,
        string? previousCatalogPath,
        IProgress<string>? progress,
        CancellationToken cancellationToken) =>
        BuildStarterCatalogAsync(inventory.GameRoot, outputPath, progress, cancellationToken,
            inventory, previousCatalogPath);

    /// <summary>UTF-8 on both sides: with the Windows code page, printing a path it lacks crashes Python.</summary>
    internal static void SetPythonEnvironment(ProcessStartInfo start, string projectRoot)
    {
        start.Environment["PYTHONPATH"] = Path.Combine(projectRoot, "src");
        start.Environment.Remove("PYTHONHOME");
        start.Environment["PYTHONNOUSERSITE"] = "1";
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.StandardOutputEncoding = Encoding.UTF8;
        start.StandardErrorEncoding = Encoding.UTF8;
    }

    private async Task RunWorkerAsync(
        IReadOnlyList<string> arguments,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        IProgress<WorkerProgressEvent>? eventProgress = null)
    {
        if (!File.Exists(_pythonPath))
        {
            throw new FileNotFoundException("The project Python environment is missing.", _pythonPath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _pythonPath,
            WorkingDirectory = _projectRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        SetPythonEnvironment(startInfo, _projectRoot);
        EngineSettings.ApplyTo(startInfo);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("The analysis worker could not be started.");
        }

        using var cancellationRegistration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or
                                               System.ComponentModel.Win32Exception or
                                               AggregateException)
            {
                // Cancellation is best effort. The worker may have exited between the check and
                // termination, or Windows may already be tearing down part of its process tree.
            }
        });

        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        string? workerError = null;
        var progressCadence = new WorkerProgressCadence();
        while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
                var message = root.TryGetProperty("message", out var messageElement)
                    ? messageElement.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(message))
                {
                    int? current = root.TryGetProperty("current", out var currentElement) &&
                        currentElement.TryGetInt32(out var currentValue) ? currentValue : null;
                    int? total = root.TryGetProperty("total", out var totalElement) &&
                        totalElement.TryGetInt32(out var totalValue) ? totalValue : null;
                    var phase = root.TryGetProperty("phase", out var phaseElement)
                        ? phaseElement.GetString()
                        : null;
                    var sourcePath = root.TryGetProperty("source_path", out var sourceElement)
                        ? sourceElement.GetString()
                        : null;
                    var gpuWorkloadMode = root.TryGetProperty("gpu_mode", out var gpuModeElement)
                        ? gpuModeElement.GetString()
                        : null;
                    var publish = progressCadence.ShouldPublish(
                        type,
                        phase,
                        current,
                        total,
                        sourcePath,
                        DateTimeOffset.UtcNow);
                    if (publish)
                    {
                        progress?.Report(message);
                        if (eventProgress is not null && current is not null && total is not null)
                        {
                            eventProgress.Report(new WorkerProgressEvent(
                                type ?? "progress",
                                message,
                                phase,
                                current,
                                total,
                                sourcePath,
                                gpuWorkloadMode));
                        }
                    }
                    if (type == "error")
                    {
                        workerError = message;
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore non-protocol output; stderr and the exit code still surface failures.
            }
        }

        await process.WaitForExitAsync(cancellationToken);
        var standardError = await errorTask;
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                workerError ?? WorkerFailureMessage(process.ExitCode, standardError, "Worker"));
        }

    }

    /// <summary>
    /// A native crash (an NTSTATUS exit such as 0xC0000005) is named as such; otherwise the last
    /// readable stderr line. onnxruntime writes UTF-16 with colour codes, which read as UTF-8 start
    /// with ESC and NUL and showed as a blank message (GitHub #5).
    /// </summary>
    internal static string WorkerFailureMessage(int exitCode, string? standardError, string worker)
    {
        var code = unchecked((uint)exitCode);
        if (code is >= 0xC0000000 and <= 0xCFFFFFFF)
            return $"The processing worker crashed (Windows error 0x{code:X8}). This usually comes from the " +
                "graphics driver. Enhance again to continue; if it keeps happening, update the graphics driver.";
        var lastLine = System.Text.RegularExpressions.Regex.Replace(
                (standardError ?? "").Replace("\0", ""), "\x1b\\[[0-9;]*m", "")
            .Split('\n').Select(line => line.Trim()).LastOrDefault(line => line.Length > 0);
        return lastLine ?? $"{worker} failed with exit code {exitCode}.";
    }

    private sealed class PersistentProcessSession : IAsyncDisposable
    {
        private readonly PythonWorker _owner;
        private Process? _process;
        private Task? _standardErrorDrain;
        private string? _lastStandardError;
        private string? _recipesJson;
        private bool _disposed;
        private int _requestActive;

        public PersistentProcessSession(PythonWorker owner)
        {
            _owner = owner;
        }

        public async Task ProcessManyAsync(
            string jobsPath,
            string resultPath,
            string variant,
            string gpuWorkloadMode,
            string? gpuWorkloadControlPath,
            string? stopAfterCurrentDatControlPath,
            bool directBuild,
            string? recipesJson,
            IProgress<string>? progress,
            IProgress<WorkerProgressEvent>? eventProgress,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Interlocked.Exchange(ref _requestActive, 1) != 0)
            {
                throw new InvalidOperationException("The persistent processing worker already has an active request.");
            }
            try
            {
                EnsureStarted(recipesJson);
                var process = _process!;
                var requestId = Guid.NewGuid().ToString("N");
                var request = JsonSerializer.Serialize(new
                {
                    command = "process-many",
                    request_id = requestId,
                    job_list = Path.GetFullPath(jobsPath),
                    result = Path.GetFullPath(resultPath),
                    variant,
                    gpu_mode = gpuWorkloadMode,
                    gpu_mode_control = string.IsNullOrWhiteSpace(gpuWorkloadControlPath)
                        ? null
                        : Path.GetFullPath(gpuWorkloadControlPath),
                    stop_after_current_dat_control = string.IsNullOrWhiteSpace(stopAfterCurrentDatControlPath)
                        ? null
                        : Path.GetFullPath(stopAfterCurrentDatControlPath),
                    direct_build = directBuild,
                });
                using var cancellationRegistration = cancellationToken.Register(Kill);
                string? workerError = null;
                try
                {
                    await process.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken);
                    await process.StandardInput.FlushAsync(cancellationToken);
                    var cadence = new WorkerProgressCadence();
                    while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
                    {
                        var protocol = PublishProtocolLine(line, progress, eventProgress, cadence);
                        if (protocol.Type == "error")
                        {
                            workerError = protocol.Message;
                        }
                        if (protocol.Type == "request-complete" && protocol.RequestId == requestId)
                        {
                            return;
                        }
                    }
                    await process.WaitForExitAsync(CancellationToken.None);
                    if (_standardErrorDrain is not null)
                    {
                        await _standardErrorDrain;
                    }
                    throw new InvalidOperationException(
                        workerError ?? WorkerFailureMessage(process.ExitCode, _lastStandardError, "Persistent worker"));
                }
                catch
                {
                    Kill();
                    throw;
                }
            }
            finally
            {
                Volatile.Write(ref _requestActive, 0);
            }
        }

        private void EnsureStarted(string? recipesJson)
        {
            if (_process is { HasExited: false })
            {
                // The model recipes were captured when this run's worker started; a later Models change
                // must never reach resident weights mid-run.
                if (!string.Equals(_recipesJson, recipesJson, StringComparison.Ordinal))
                    throw new InvalidOperationException("The Enhance model recipes changed during this run.");
                return;
            }
            if (!File.Exists(_owner._pythonPath))
            {
                throw new FileNotFoundException("The project Python environment is missing.", _owner._pythonPath);
            }
            _process?.Dispose();
            var startInfo = new ProcessStartInfo
            {
                FileName = _owner._pythonPath,
                WorkingDirectory = _owner._projectRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            SetPythonEnvironment(startInfo, _owner._projectRoot);
            _owner.EngineSettings.ApplyTo(startInfo);
            foreach (var argument in new[] { "-m", "ffxi_texture_lab.app_worker", "process-service" })
            {
                startInfo.ArgumentList.Add(argument);
            }
            if (recipesJson is not null)
            {
                startInfo.ArgumentList.Add("--enhance-recipes");
                startInfo.ArgumentList.Add(recipesJson);
            }
            _recipesJson = recipesJson;
            _process = new Process { StartInfo = startInfo };
            if (!_process.Start())
            {
                _process.Dispose();
                _process = null;
                throw new InvalidOperationException("The persistent processing worker could not be started.");
            }
            _process.StandardInput.AutoFlush = true;
            _lastStandardError = null;
            _standardErrorDrain = DrainStandardErrorAsync(_process);
        }

        private async Task DrainStandardErrorAsync(Process process)
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line.Replace("\0", "")))
                {
                    _lastStandardError = line;
                }
            }
        }

        private static (string? Type, string? RequestId, string? Message) PublishProtocolLine(
            string line,
            IProgress<string>? progress,
            IProgress<WorkerProgressEvent>? eventProgress,
            WorkerProgressCadence cadence)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
                var requestId = root.TryGetProperty("request_id", out var requestElement)
                    ? requestElement.GetString()
                    : null;
                var message = root.TryGetProperty("message", out var messageElement)
                    ? messageElement.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(message) &&
                    type is not "request-complete" and not "service-stopped")
                {
                    int? current = root.TryGetProperty("current", out var currentElement) &&
                                   currentElement.TryGetInt32(out var currentValue) ? currentValue : null;
                    int? total = root.TryGetProperty("total", out var totalElement) &&
                                 totalElement.TryGetInt32(out var totalValue) ? totalValue : null;
                    var phase = root.TryGetProperty("phase", out var phaseElement)
                        ? phaseElement.GetString()
                        : null;
                    var sourcePath = root.TryGetProperty("source_path", out var sourceElement)
                        ? sourceElement.GetString()
                        : null;
                    var gpuMode = root.TryGetProperty("gpu_mode", out var gpuModeElement)
                        ? gpuModeElement.GetString()
                        : null;
                    if (cadence.ShouldPublish(type, phase, current, total, sourcePath, DateTimeOffset.UtcNow))
                    {
                        progress?.Report(message);
                        if (eventProgress is not null && current is not null && total is not null)
                        {
                            eventProgress.Report(new WorkerProgressEvent(
                                type ?? "progress", message, phase, current, total, sourcePath, gpuMode));
                        }
                    }
                }
                return (type, requestId, message);
            }
            catch (JsonException)
            {
                return (null, null, null);
            }
        }

        private void Kill()
        {
            try
            {
                if (_process is { HasExited: false } process)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or
                                               System.ComponentModel.Win32Exception or
                                               AggregateException)
            {
                // The worker may already be exiting or Windows may be tearing down its process tree.
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _owner._persistentProcessSession = null;
            var process = _process;
            if (process is null)
            {
                return;
            }
            try
            {
                if (!process.HasExited)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var requestId = Guid.NewGuid().ToString("N");
                    var request = JsonSerializer.Serialize(new { command = "shutdown", request_id = requestId });
                    await process.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token);
                    await process.StandardInput.FlushAsync(timeout.Token);
                    while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                    {
                        try
                        {
                            using var document = JsonDocument.Parse(line);
                            var root = document.RootElement;
                            if (root.TryGetProperty("type", out var type) &&
                                type.GetString() == "service-stopped" &&
                                root.TryGetProperty("request_id", out var responseId) &&
                                responseId.GetString() == requestId)
                            {
                                break;
                            }
                        }
                        catch (JsonException)
                        {
                            // Ignore unrelated native-library output during shutdown.
                        }
                    }
                    await process.WaitForExitAsync(timeout.Token);
                    if (_standardErrorDrain is not null)
                    {
                        await _standardErrorDrain.WaitAsync(timeout.Token);
                    }
                }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or
                                               OperationCanceledException or ObjectDisposedException)
            {
                Kill();
            }
            finally
            {
                if (!process.HasExited)
                {
                    Kill();
                }
                process.Dispose();
                _process = null;
                _standardErrorDrain = null;
                _lastStandardError = null;
            }
        }
    }

    private async Task<T> ReadReportAsync<T>(string reportPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(reportPath))
        {
            throw new InvalidDataException("The worker completed without creating its report.");
        }

        return JsonSerializer.Deserialize<T>(
            await File.ReadAllTextAsync(reportPath, cancellationToken),
            _jsonOptions) ?? throw new InvalidDataException("The worker report is empty.");
    }

    private sealed class BatchWorkerReport
    {
        [JsonPropertyName("results")]
        public List<BatchWorkerRow> Results { get; init; } = [];
    }

    private sealed class BatchWorkerRow
    {
        [JsonPropertyName("job_path")]
        public string JobPath { get; init; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; init; } = string.Empty;

        [JsonPropertyName("report_path")]
        public string? ReportPath { get; init; }

        [JsonPropertyName("error")]
        public string? Error { get; init; }

        [JsonPropertyName("status_summary")]
        public string? StatusSummary { get; init; }

        [JsonPropertyName("process_allowed")]
        public bool ProcessAllowed { get; init; }

        [JsonPropertyName("gallery")]
        public string? GalleryPath { get; init; }

        [JsonPropertyName("pack_root")]
        public string? PackRoot { get; init; }

        [JsonPropertyName("variant")]
        public string? Variant { get; init; }
    }
}
