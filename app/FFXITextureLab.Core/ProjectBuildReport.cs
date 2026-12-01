using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public sealed class ProjectBuildReport
{
    [JsonIgnore]
    public string ReportPath { get; init; } = string.Empty;

    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = 1;

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("built_at_utc")]
    public DateTimeOffset BuiltAtUtc { get; init; }

    [JsonPropertyName("project_id")]
    public string ProjectId { get; init; } = string.Empty;

    [JsonPropertyName("project_name")]
    public string ProjectName { get; init; } = string.Empty;

    [JsonPropertyName("variant_summary")]
    public string VariantSummary { get; init; } = string.Empty;

    [JsonPropertyName("fingerprint")]
    public string Fingerprint { get; init; } = string.Empty;

    [JsonPropertyName("pack_root")]
    public string PackRoot { get; init; } = string.Empty;

    [JsonPropertyName("entry_count")]
    public int EntryCount { get; init; }

    [JsonPropertyName("total_bytes")]
    public long TotalBytes { get; init; }

    [JsonPropertyName("fallback_texture_count")]
    public int FallbackTextureCount { get; init; }

    [JsonPropertyName("entries")]
    public List<ProjectBuildEntryReport> Entries { get; init; } = [];

    [JsonPropertyName("validation_passed")]
    public bool ValidationPassed { get; init; }
}

public sealed class ProjectBuildEntryReport
{
    [JsonPropertyName("entry_id")]
    public string EntryId { get; init; } = string.Empty;

    [JsonPropertyName("source_relative_path")]
    public string SourceRelativePath { get; init; } = string.Empty;

    [JsonPropertyName("variant")]
    public string Variant { get; init; } = string.Empty;

    [JsonPropertyName("individual_build_report")]
    public string IndividualBuildReport { get; init; } = string.Empty;

    [JsonPropertyName("source_output_dat")]
    public string SourceOutputDat { get; init; } = string.Empty;

    [JsonPropertyName("combined_output_dat")]
    public string CombinedOutputDat { get; init; } = string.Empty;

    [JsonPropertyName("output_bytes")]
    public long OutputBytes { get; init; }

    [JsonPropertyName("output_sha256")]
    public string OutputSha256 { get; init; } = string.Empty;

    [JsonPropertyName("fallback_texture_count")]
    public int FallbackTextureCount { get; init; }
}

public static class ProjectBuildIntegrity
{
    public static void ValidateShape(PackProject project, ProjectBuildReport build)
    {
        var expected = project.Entries.ToDictionary(
            entry => NormalizeRelativePath(entry.SourceRelativePath),
            StringComparer.OrdinalIgnoreCase);
        var built = build.Entries.ToDictionary(
            entry => NormalizeRelativePath(entry.SourceRelativePath),
            StringComparer.OrdinalIgnoreCase);
        if (!build.ValidationPassed || build.EntryCount != project.Entries.Count ||
            expected.Count != built.Count || !expected.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(built.Keys))
        {
            throw new InvalidDataException("The complete project build does not contain every project DAT.");
        }
        if (!build.Status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
            !build.ProjectId.Equals(project.Id, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The build report does not belong to this completed project.");
        }

        var packRoot = Path.GetFullPath(build.PackRoot);
        PathGuard.EnsureInside(packRoot, project.WorkspacePath,
            "The combined pack is outside its owning project workspace.");
        foreach (var (relativePath, row) in built)
        {
            var projectEntry = expected[relativePath];
            if (!row.EntryId.Equals(projectEntry.EntryId, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"The build entry identity changed for {relativePath}.");
            }
            var expectedOutput = Path.GetFullPath(Path.Combine(
                packRoot,
                relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!Path.GetFullPath(row.CombinedOutputDat).Equals(
                    expectedOutput,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"The combined output path changed for {relativePath}.");
            }
        }
    }

    public static void ValidateCurrentSources(PackProject project)
    {
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        Parallel.ForEach(
            project.Entries,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            },
            entry =>
        {
            try
            {
                if (!File.Exists(entry.SourceDatPath))
                {
                    throw new InvalidDataException(
                        $"The original game DAT is missing: {entry.SourceRelativePath}. Restore it before continuing.");
                }
                var info = new FileInfo(entry.SourceDatPath);
                var actualHash = FileHash.Sha256(entry.SourceDatPath);
                if (info.Length != entry.SourceBytes || !actualHash.Equals(
                        entry.SourceSha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"The original game DAT changed after this project recorded it: {entry.SourceRelativePath}. " +
                        "Remove and re-add that DAT, then run the workflow again.");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                failures.Enqueue(error);
            }
        });
        if (failures.TryDequeue(out var failure))
        {
            throw new InvalidDataException(failure.Message, failure);
        }
    }

    public static void ValidateOutputMetadata(PackProject project, ProjectBuildReport build)
    {
        ValidateShape(project, build);
        if (!Directory.Exists(build.PackRoot))
        {
            throw new DirectoryNotFoundException($"The combined pack is missing: {build.PackRoot}");
        }

        var expectedPaths = build.Entries.Select(entry => NormalizeRelativePath(entry.SourceRelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actualPaths = Directory.EnumerateFiles(build.PackRoot, "*", SearchOption.AllDirectories)
            .Select(path => NormalizeRelativePath(Path.GetRelativePath(build.PackRoot, path)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!expectedPaths.SetEquals(actualPaths))
        {
            throw new InvalidDataException("The combined pack contains missing or unexpected files.");
        }
        foreach (var row in build.Entries)
        {
            if (!File.Exists(row.CombinedOutputDat) ||
                new FileInfo(row.CombinedOutputDat).Length != row.OutputBytes)
            {
                throw new InvalidDataException(
                    $"The combined DAT size changed after validation: {row.SourceRelativePath}.");
            }
        }
        if (build.TotalBytes != build.Entries.Sum(entry => entry.OutputBytes))
        {
            throw new InvalidDataException("The combined build byte total no longer matches its report.");
        }
    }

    public static bool TryValidateOutputMetadata(PackProject project, ProjectBuildReport build)
    {
        try
        {
            ValidateOutputMetadata(project, build);
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or InvalidOperationException or
                                           ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static void ValidateForInstall(PackProject project, ProjectBuildReport build)
    {
        ValidateCurrentSources(project);
        ValidateOutputMetadata(project, build);
        foreach (var row in build.Entries)
        {
            var actualHash = FileHash.Sha256(row.CombinedOutputDat);
            if (string.IsNullOrWhiteSpace(row.OutputSha256) || !actualHash.Equals(
                    row.OutputSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"The combined DAT changed after validation: {row.SourceRelativePath}.");
            }
        }

        var actualFingerprint = CalculateFingerprint(build.Entries);
        if (!actualFingerprint.Equals(build.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The combined build fingerprint no longer matches its contents.");
        }
    }

    public static string CalculateFingerprint(IEnumerable<ProjectBuildEntryReport> rows)
    {
        var text = string.Join('\n', rows
            .OrderBy(row => NormalizeRelativePath(row.SourceRelativePath), StringComparer.OrdinalIgnoreCase)
            .Select(row => $"{NormalizeRelativePath(row.SourceRelativePath)}|{row.Variant}|{row.OutputSha256}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
            .ToLowerInvariant()[..12];
    }

    private static string NormalizeRelativePath(string path) =>
        path.Replace('\\', '/');
}

public sealed class ProjectPackBuilder
{
    private readonly JsonSerializerOptions _reportOptions = new()
    {
        WriteIndented = false,
    };

    private readonly JsonSerializerOptions _readOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public ProjectBuildReport Build(PackProject project)
    {
        if (project.Entries.Count == 0)
        {
            throw new InvalidOperationException("Add at least one DAT before creating a pack.");
        }

        var unfinished = project.Entries.Where(entry =>
            entry.Stages.Single(stage => stage.Name == "Build").Status != JobStageStatus.Completed).ToArray();
        if (unfinished.Length > 0)
        {
            throw new InvalidOperationException(
                $"The complete pack is not ready: {unfinished.Length} of {project.Entries.Count} DAT " +
                $"entr{(unfinished.Length == 1 ? "y is" : "ies are")} still unfinished.");
        }

        ProjectBuildIntegrity.ValidateCurrentSources(project);
        var completedEntries = project.Entries.ToArray();

        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var buildRoot = Path.Combine(project.WorkspacePath, "artifacts", "build", $"combined-{stamp}");
        var packRoot = Path.Combine(buildRoot, "xipivot", "combined-pack");
        Directory.CreateDirectory(packRoot);

        var rows = new List<ProjectBuildEntryReport>();
        foreach (var entry in completedEntries)
        {
            if (entry.BuildReportPath is null || !File.Exists(entry.BuildReportPath))
            {
                throw new InvalidDataException($"The build report is missing for {entry.SourceRelativePath}.");
            }
            var report = JsonSerializer.Deserialize<BuildReport>(
                File.ReadAllText(entry.BuildReportPath),
                _readOptions) ?? throw new InvalidDataException(
                $"The build report is empty for {entry.SourceRelativePath}.");
            if (!report.Status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
                !report.ValidationPassed || !File.Exists(report.OutputDat))
            {
                throw new InvalidDataException($"The individual build is not validated for {entry.SourceRelativePath}.");
            }
            PathGuard.EnsureInside(report.OutputDat, entry.WorkspacePath,
                $"The built DAT for {entry.SourceRelativePath} is outside its entry workspace.");

            var relative = entry.SourceRelativePath.Replace('/', Path.DirectorySeparatorChar);
            var destination = Path.GetFullPath(Path.Combine(packRoot, relative));
            PathGuard.EnsureInside(destination, packRoot, "A combined DAT path escaped the project pack root.");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var sourceInfo = new FileInfo(report.OutputDat);
            var sourceHash = FileHash.Sha256(report.OutputDat);
            if (sourceInfo.Length != report.OutputBytes || string.IsNullOrWhiteSpace(report.OutputSha256) ||
                !sourceHash.Equals(report.OutputSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"The individual build changed after validation for {entry.SourceRelativePath}.");
            }
            var linked = MaterializeCombinedDat(report.OutputDat, destination);
            var destinationHash = linked ? sourceHash : FileHash.Sha256(destination);
            if (!sourceHash.Equals(destinationHash, StringComparison.Ordinal))
            {
                throw new IOException($"Combined pack hash verification failed for {entry.SourceRelativePath}.");
            }

            rows.Add(new ProjectBuildEntryReport
            {
                EntryId = entry.EntryId,
                SourceRelativePath = entry.SourceRelativePath,
                Variant = entry.BuiltVariant ?? report.Variant,
                IndividualBuildReport = Path.GetFullPath(entry.BuildReportPath),
                SourceOutputDat = Path.GetFullPath(report.OutputDat),
                CombinedOutputDat = destination,
                OutputBytes = new FileInfo(destination).Length,
                OutputSha256 = destinationHash,
                FallbackTextureCount = report.FallbackTextureCount,
            });
        }

        var variants = rows.Select(row => row.Variant).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var variantSummary = variants.Length == 1 ? variants[0] : "mixed";
        var fingerprint = ProjectBuildIntegrity.CalculateFingerprint(rows);
        var reportPath = Path.Combine(buildRoot, "project-build-report.json");
        var projectReport = new ProjectBuildReport
        {
            ReportPath = reportPath,
            Status = "completed",
            BuiltAtUtc = DateTimeOffset.UtcNow,
            ProjectId = project.Id,
            ProjectName = project.Name,
            VariantSummary = variantSummary,
            Fingerprint = fingerprint,
            PackRoot = packRoot,
            EntryCount = rows.Count,
            TotalBytes = rows.Sum(row => row.OutputBytes),
            FallbackTextureCount = rows.Sum(row => row.FallbackTextureCount),
            Entries = rows,
            ValidationPassed = true,
        };
        AtomicJsonFile.Write(reportPath, projectReport, _reportOptions);
        return projectReport;
    }

    private static bool MaterializeCombinedDat(string source, string destination)
    {
        if (OperatingSystem.IsWindows() && CreateHardLink(destination, source, IntPtr.Zero))
        {
            return true;
        }
        File.Copy(source, destination, false);
        return false;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(
        string fileName,
        string existingFileName,
        IntPtr securityAttributes);
}
