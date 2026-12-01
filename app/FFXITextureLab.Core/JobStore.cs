using System.Text.Json;
using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public sealed class JobStore
{
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public JobStore(string projectRoot)
    {
        ProjectRoot = Path.GetFullPath(projectRoot);
        JobsRoot = Path.Combine(ProjectRoot, "work", "app-jobs");
        Directory.CreateDirectory(JobsRoot);
    }

    public string ProjectRoot { get; }
    public string JobsRoot { get; }

    public JobManifest Create(string name, string sourceDatPath, string gameRootPath)
    {
        name = name.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Give the job a short name.", nameof(name));
        }

        var sourcePath = Path.GetFullPath(sourceDatPath.Trim());
        var gameRoot = Path.GetFullPath(gameRootPath.Trim());
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("The selected DAT does not exist.", sourcePath);
        }

        if (!sourcePath.EndsWith(".DAT", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The source file must be a .DAT file.", nameof(sourceDatPath));
        }

        if (!Directory.Exists(gameRoot))
        {
            throw new DirectoryNotFoundException($"The game root does not exist: {gameRoot}");
        }

        var relativePath = Path.GetRelativePath(gameRoot, sourcePath);
        if (Path.IsPathRooted(relativePath) ||
            relativePath.Equals("..", StringComparison.Ordinal) ||
            relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The source DAT must be inside the selected FINAL FANTASY XI game root.",
                nameof(sourceDatPath));
        }

        var now = DateTimeOffset.UtcNow;
        var rawId = $"{now:yyyyMMdd-HHmmss}-{Slug(name)}-{Guid.NewGuid():N}";
        var id = rawId[..Math.Min(64, rawId.Length)];
        var workspace = Path.Combine(JobsRoot, id);
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(Path.Combine(workspace, "artifacts"));
        Directory.CreateDirectory(Path.Combine(workspace, "logs"));

        var manifest = new JobManifest
        {
            Id = id,
            Name = name,
            SourceDatPath = sourcePath,
            SourceRelativePath = relativePath.Replace(Path.DirectorySeparatorChar, '/'),
            SourceBytes = new FileInfo(sourcePath).Length,
            SourceSha256 = FileHash.Sha256(sourcePath),
            GameRootPath = gameRoot,
            WorkspacePath = workspace,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            CurrentStage = "Analyze",
            Stages =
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
                new JobStageState { Name = "Install", Status = JobStageStatus.NotStarted },
            ],
        };

        Save(manifest);
        return manifest;
    }

    public IReadOnlyList<JobManifest> LoadAll()
    {
        if (!Directory.Exists(JobsRoot))
        {
            return [];
        }

        var jobs = new List<JobManifest>();
        foreach (var path in Directory.EnumerateFiles(JobsRoot, "job.json", SearchOption.AllDirectories))
        {
            var manifest = JsonSerializer.Deserialize<JobManifest>(File.ReadAllText(path), _jsonOptions)
                ?? throw new InvalidDataException($"Job manifest is empty: {path}");
            jobs.Add(manifest);
        }

        return jobs.OrderByDescending(job => job.UpdatedAtUtc).ToArray();
    }

    public void Save(JobManifest manifest)
    {
        manifest.UpdatedAtUtc = DateTimeOffset.UtcNow;
        var path = Path.Combine(manifest.WorkspacePath, "job.json");
        AtomicJsonFile.Write(path, manifest, _jsonOptions);
    }

    public void MarkAnalysisRunning(JobManifest manifest)
    {
        var analyze = Stage(manifest, "Analyze");
        analyze.Status = JobStageStatus.Running;
        analyze.Summary = "Checking DAT structure and enhancement routing.";
        analyze.CompletedAtUtc = null;
        manifest.CurrentStage = "Analyze";
        foreach (var stage in manifest.Stages.Where(stage =>
                     stage.Name is "Process" or "Review" or "Build" or "Install"))
        {
            stage.Status = JobStageStatus.NotStarted;
            stage.Summary = string.Empty;
            stage.CompletedAtUtc = null;
        }
        manifest.ProcessReportPath = null;
        manifest.ReviewGalleryPath = null;
        manifest.ReviewDecisionsPath = null;
        ClearBuild(manifest);
        manifest.LastError = null;
        Save(manifest);
    }

    public void MarkAnalysisCompleted(
        JobManifest manifest,
        string reportPath,
        string summary,
        bool processAllowed)
    {
        var now = DateTimeOffset.UtcNow;
        var analyze = Stage(manifest, "Analyze");
        analyze.Status = JobStageStatus.Completed;
        analyze.Summary = summary;
        analyze.CompletedAtUtc = now;

        var process = Stage(manifest, "Process");
        process.Status = processAllowed ? JobStageStatus.Ready : JobStageStatus.Blocked;
        process.Summary = processAllowed
            ? "Analysis passed; processing can begin."
            : "No textures are eligible for the current proven processing path.";
        process.CompletedAtUtc = null;

        manifest.AnalysisReportPath = Path.GetFullPath(reportPath);
        manifest.LastError = null;
        manifest.CurrentStage = processAllowed ? "Process" : "Analyze";
        Save(manifest);
    }

    public void MarkAnalysisFailed(JobManifest manifest, string error)
    {
        var analyze = Stage(manifest, "Analyze");
        analyze.Status = JobStageStatus.Failed;
        analyze.Summary = error;
        analyze.CompletedAtUtc = null;
        Stage(manifest, "Process").Status = JobStageStatus.Blocked;
        manifest.CurrentStage = "Analyze";
        manifest.LastError = error;
        Save(manifest);
    }

    public void MarkProcessRunning(JobManifest manifest)
    {
        var process = Stage(manifest, "Process");
        process.Status = JobStageStatus.Running;
        process.Summary = "Cleaning eligible textures and preparing review variants.";
        process.CompletedAtUtc = null;
        foreach (var stage in manifest.Stages.Where(stage =>
                     stage.Name is "Review" or "Build" or "Install"))
        {
            stage.Status = JobStageStatus.NotStarted;
            stage.Summary = string.Empty;
            stage.CompletedAtUtc = null;
        }
        manifest.ReviewDecisionsPath = null;
        ClearBuild(manifest);
        manifest.CurrentStage = "Process";
        manifest.LastError = null;
        Save(manifest);
    }

    public void MarkProcessCompleted(
        JobManifest manifest,
        string reportPath,
        string galleryPath,
        string summary)
    {
        var now = DateTimeOffset.UtcNow;
        var process = Stage(manifest, "Process");
        process.Status = JobStageStatus.Completed;
        process.Summary = summary;
        process.CompletedAtUtc = now;
        var review = Stage(manifest, "Review");
        review.Status = JobStageStatus.Ready;
        review.Summary = "Processed textures are ready for visual review.";
        review.CompletedAtUtc = null;
        manifest.ProcessReportPath = Path.GetFullPath(reportPath);
        manifest.ReviewGalleryPath = Path.GetFullPath(galleryPath);
        manifest.CurrentStage = "Review";
        manifest.LastError = null;
        Save(manifest);
    }

    public void MarkProcessCancelled(JobManifest manifest)
    {
        var process = Stage(manifest, "Process");
        process.Status = JobStageStatus.Ready;
        process.Summary = "Stopped safely. Finished textures are saved and will resume.";
        process.CompletedAtUtc = null;
        manifest.CurrentStage = "Process";
        manifest.LastError = null;
        Save(manifest);
    }

    public void MarkProcessFailed(JobManifest manifest, string error)
    {
        var process = Stage(manifest, "Process");
        process.Status = JobStageStatus.Failed;
        process.Summary = error;
        process.CompletedAtUtc = null;
        Stage(manifest, "Review").Status = JobStageStatus.Blocked;
        manifest.CurrentStage = "Process";
        manifest.LastError = error;
        Save(manifest);
    }

    public void MarkReviewCompleted(
        JobManifest manifest,
        string decisionsPath,
        int includedCount,
        int excludedCount)
    {
        var now = DateTimeOffset.UtcNow;
        var review = Stage(manifest, "Review");
        review.Status = JobStageStatus.Completed;
        review.Summary = $"{includedCount} included, {excludedCount} excluded.";
        review.CompletedAtUtc = now;
        var build = Stage(manifest, "Build");
        build.Status = JobStageStatus.Ready;
        build.Summary = "Review choices are saved; validated packs can be built.";
        build.CompletedAtUtc = null;
        var install = Stage(manifest, "Install");
        install.Status = JobStageStatus.NotStarted;
        install.Summary = string.Empty;
        install.CompletedAtUtc = null;
        manifest.ReviewDecisionsPath = Path.GetFullPath(decisionsPath);
        ClearBuild(manifest);
        manifest.CurrentStage = "Build";
        manifest.LastError = null;
        Save(manifest);
    }

    public void MarkBuildRunning(JobManifest manifest)
    {
        var build = Stage(manifest, "Build");
        build.Status = JobStageStatus.Running;
        build.Summary = "Encoding approved textures and running the complete validation suite.";
        build.CompletedAtUtc = null;
        var install = Stage(manifest, "Install");
        install.Status = JobStageStatus.NotStarted;
        install.Summary = string.Empty;
        install.CompletedAtUtc = null;
        ClearBuild(manifest);
        manifest.CurrentStage = "Build";
        manifest.LastError = null;
        Save(manifest);
    }

    public void MarkBuildCompleted(
        JobManifest manifest,
        string reportPath,
        string packRoot,
        string variant,
        string summary)
    {
        var now = DateTimeOffset.UtcNow;
        var build = Stage(manifest, "Build");
        build.Status = JobStageStatus.Completed;
        build.Summary = summary;
        build.CompletedAtUtc = now;
        var install = Stage(manifest, "Install");
        install.Status = JobStageStatus.Ready;
        install.Summary = "A fully validated pack is ready for deliberate installation.";
        install.CompletedAtUtc = null;
        manifest.BuildReportPath = Path.GetFullPath(reportPath);
        manifest.BuiltPackRoot = Path.GetFullPath(packRoot);
        manifest.BuiltVariant = variant;
        manifest.CurrentStage = "Install";
        manifest.LastError = null;
        Save(manifest);
    }

    public void MarkBuildFailed(JobManifest manifest, string error)
    {
        var build = Stage(manifest, "Build");
        build.Status = JobStageStatus.Failed;
        build.Summary = error;
        build.CompletedAtUtc = null;
        Stage(manifest, "Install").Status = JobStageStatus.Blocked;
        ClearBuild(manifest);
        manifest.CurrentStage = "Build";
        manifest.LastError = error;
        Save(manifest);
    }

    public void MarkBuildCancelled(JobManifest manifest)
    {
        var build = Stage(manifest, "Build");
        build.Status = JobStageStatus.Ready;
        build.Summary = "Stopped safely. Choose an output and build again when ready.";
        build.CompletedAtUtc = null;
        Stage(manifest, "Install").Status = JobStageStatus.NotStarted;
        ClearBuild(manifest);
        manifest.CurrentStage = "Build";
        manifest.LastError = null;
        Save(manifest);
    }

    public void MarkInstallCompleted(JobManifest manifest, XipivotInstallResult result)
    {
        var install = Stage(manifest, "Install");
        install.Status = JobStageStatus.Completed;
        install.Summary = result.Activated
            ? $"Installed and activated {result.OverlayName}."
            : $"Installed {result.OverlayName} inactive.";
        install.CompletedAtUtc = DateTimeOffset.UtcNow;
        manifest.InstallReportPath = Path.GetFullPath(result.ReportPath);
        manifest.InstalledPackRoot = Path.GetFullPath(result.InstalledPackRoot);
        manifest.InstalledOverlayName = result.OverlayName;
        manifest.InstalledActive = result.Activated;
        manifest.CurrentStage = "Install";
        manifest.LastError = null;
        Save(manifest);
    }

    public void MarkInstallFailed(JobManifest manifest, string error)
    {
        var install = Stage(manifest, "Install");
        install.Status = JobStageStatus.Failed;
        install.Summary = error;
        install.CompletedAtUtc = null;
        manifest.CurrentStage = "Install";
        manifest.LastError = error;
        Save(manifest);
    }

    private static void ClearBuild(JobManifest manifest)
    {
        manifest.BuildReportPath = null;
        manifest.BuiltPackRoot = null;
        manifest.BuiltVariant = null;
    }

    private static JobStageState Stage(JobManifest manifest, string name) =>
        manifest.Stages.Single(stage => stage.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string Slug(string value)
    {
        var characters = value
            .ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray();
        var slug = string.Join('-', new string(characters).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrWhiteSpace(slug) ? "job" : slug[..Math.Min(slug.Length, 30)];
    }
}
