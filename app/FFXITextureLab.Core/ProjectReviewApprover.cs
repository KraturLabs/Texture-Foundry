namespace FFXITextureLab.Core;

public sealed record ProjectReviewEntryApproval(
    string EntryId,
    string DecisionsPath,
    int IncludedCount,
    int ExcludedCount);

public sealed class ProjectReviewApprover
{
    private readonly ReviewDecisionStore _decisions = new();

    public IReadOnlyList<ProjectReviewEntryApproval> Approve(PackProject project, string variant)
    {
        if (!BuildVariants.IsKnown(variant))
        {
            throw new ArgumentException($"Unknown project appearance: {variant}", nameof(variant));
        }
        if (project.Entries.Count == 0)
        {
            throw new InvalidOperationException("Add project content before approving Review.");
        }

        foreach (var entry in project.Entries)
        {
            var process = entry.Stages.Single(stage => stage.Name == "Process");
            if (process.Status != JobStageStatus.Completed || entry.ProcessReportPath is null ||
                !File.Exists(entry.ProcessReportPath))
            {
                throw new InvalidOperationException(
                    $"{entry.SourceRelativePath} must finish Enhance before project approval.");
            }
        }

        CurrentAssetReadiness.RequireVariantAssets(project, variant, "approve");

        var entries = project.Entries.ToArray();
        var approvals = new ProjectReviewEntryApproval[entries.Length];
        Parallel.For(
            0,
            entries.Length,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            },
            index =>
        {
            var entry = entries[index];
            var reportPath = Path.Combine(Path.GetDirectoryName(entry.ProcessReportPath)!, "review", "report.json");
            var decisionsPath = Path.Combine(entry.WorkspacePath, "artifacts", "review-decisions.json");
            var summary = _decisions.EnsureComplete(reportPath, decisionsPath);
            approvals[index] = new ProjectReviewEntryApproval(
                entry.EntryId,
                summary.DecisionsPath,
                summary.IncludedCount,
                summary.ExcludedCount);
        });
        return approvals;
    }

    public IReadOnlyList<ProjectReviewEntryApproval> Approve(
        IReadOnlyList<JobManifest> manifests,
        string variant)
    {
        ArgumentNullException.ThrowIfNull(manifests);
        if (!BuildVariants.IsKnown(variant))
        {
            throw new ArgumentException($"Unknown enhancement appearance: {variant}", nameof(variant));
        }
        if (manifests.Count == 0)
        {
            throw new InvalidOperationException("The batch has no DATs to approve.");
        }
        foreach (var manifest in manifests)
        {
            var process = manifest.Stages.Single(stage => stage.Name == "Process");
            if (process.Status != JobStageStatus.Completed || manifest.ProcessReportPath is null ||
                !File.Exists(manifest.ProcessReportPath))
            {
                throw new InvalidOperationException(
                    $"{manifest.SourceRelativePath} must finish Enhance before batch approval.");
            }
        }

        CurrentAssetReadiness.RequireVariantAssets(manifests, variant, "approve");
        var entries = manifests.ToArray();
        var approvals = new ProjectReviewEntryApproval[entries.Length];
        Parallel.For(
            0,
            entries.Length,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            },
            index =>
            {
                var manifest = entries[index];
                var reportPath = Path.Combine(
                    Path.GetDirectoryName(manifest.ProcessReportPath)!, "review", "report.json");
                var decisionsPath = Path.Combine(manifest.WorkspacePath, "artifacts", "review-decisions.json");
                var summary = _decisions.EnsureComplete(reportPath, decisionsPath);
                approvals[index] = new ProjectReviewEntryApproval(
                    manifest.Id,
                    summary.DecisionsPath,
                    summary.IncludedCount,
                    summary.ExcludedCount);
            });
        return approvals;
    }
}
