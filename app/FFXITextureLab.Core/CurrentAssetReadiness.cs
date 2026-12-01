using System.Text.Json;
using System.Text.RegularExpressions;

namespace FFXITextureLab.Core;

public sealed record CurrentAssetEntryAssessment(
    string EntryId,
    string SourceRelativePath,
    bool ProcessCompleted,
    bool NeedsCurrentAssetUpdate,
    bool HasRequiredThreeXAssets,
    bool IsInProjectProcessScope,
    string Reason);

public sealed record CurrentAssetProjectAssessment(
    IReadOnlyList<CurrentAssetEntryAssessment> Entries)
{
    public IReadOnlyList<CurrentAssetEntryAssessment> ProcessScope =>
        Entries.Where(entry => entry.IsInProjectProcessScope).ToArray();

    public IReadOnlyList<CurrentAssetEntryAssessment> MissingThreeX =>
        Entries.Where(entry => !entry.HasRequiredThreeXAssets).ToArray();

    public bool HasRequiredThreeXAssets =>
        Entries.Count > 0 && Entries.All(entry => entry.HasRequiredThreeXAssets);

    public bool NeedsCurrentAssetUpdate =>
        Entries.Any(entry => entry.NeedsCurrentAssetUpdate);
}

public static class CurrentAssetReadiness
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Regex Sha256Hex = new(
        "^[0-9a-fA-F]{64}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static CurrentAssetProjectAssessment Assess(PackProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return new CurrentAssetProjectAssessment(
            project.Entries.Select(AssessEntry).ToArray());
    }

    /// <summary>
    /// Produces the same workflow shape using manifest metadata only. Presentation code should
    /// use this path; approval and build actions retain the disk-backed cryptographic audit.
    /// </summary>
    public static CurrentAssetProjectAssessment AssessForPresentation(PackProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return new CurrentAssetProjectAssessment(
            project.Entries.Select(AssessEntryForPresentation).ToArray());
    }

    public static CurrentAssetEntryAssessment AssessEntryForPresentation(PackEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var sourceUsable = entry.SourceFreshness is not SourceFreshnessStatus.Changed
            and not SourceFreshnessStatus.Missing;
        var process = Stage(entry, "Process");
        var processCompleted = process.Status == JobStageStatus.Completed;
        var unfinishedProcess = sourceUsable && process.Status is JobStageStatus.Ready
            or JobStageStatus.Failed or JobStageStatus.Running;
        var metadataReady = processCompleted &&
            string.Equals(entry.ProcessedVariant, entry.RequestedVariant, StringComparison.OrdinalIgnoreCase) &&
            !HasCurrentAssetUpdateError(entry);
        var needsUpdate = sourceUsable && processCompleted && !metadataReady;
        var reason = metadataReady
            ? "The saved completion metadata matches the selected appearance."
            : processCompleted
                ? "The completed output needs current selected-output metadata or a deep asset audit."
                : process.Summary;
        return new CurrentAssetEntryAssessment(
            entry.EntryId,
            entry.SourceRelativePath,
            processCompleted,
            needsUpdate,
            metadataReady,
            unfinishedProcess || needsUpdate,
            reason);
    }

    public static CurrentAssetEntryAssessment AssessEntry(PackEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var sourceUsable = entry.SourceFreshness is not SourceFreshnessStatus.Changed
            and not SourceFreshnessStatus.Missing;
        var process = Stage(entry, "Process");
        var processCompleted = process.Status == JobStageStatus.Completed;
        var unfinishedProcess = sourceUsable && process.Status is JobStageStatus.Ready
            or JobStageStatus.Failed or JobStageStatus.Running;
        var inspection = InspectRequiredAssets(entry);
        var hasThreeX = inspection.Ready;
        var needsUpdate = sourceUsable && processCompleted && !hasThreeX;
        return new CurrentAssetEntryAssessment(
            entry.EntryId,
            entry.SourceRelativePath,
            processCompleted,
            needsUpdate,
            hasThreeX,
            unfinishedProcess || needsUpdate,
            inspection.Reason);
    }

    public static bool HasRequiredThreeXAssets(PackEntry entry) => AssessEntry(entry).HasRequiredThreeXAssets;

    public static bool HasRequiredThreeXAssets(PackProject project) => Assess(project).HasRequiredThreeXAssets;

    public static bool NeedsCurrentAssetUpdate(PackEntry entry) => AssessEntry(entry).NeedsCurrentAssetUpdate;

    public static bool IsInProjectProcessScope(PackEntry entry) => AssessEntry(entry).IsInProjectProcessScope;

    public static IReadOnlyList<PackEntry> ProjectProcessScope(PackProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.Entries.Where(IsInProjectProcessScope).ToArray();
    }

    public static IReadOnlyList<PackEntry> ProjectProcessScopeForPresentation(PackProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var assessment = AssessForPresentation(project);
        var scopedIds = assessment.ProcessScope.Select(entry => entry.EntryId).ToHashSet(StringComparer.Ordinal);
        return project.Entries.Where(entry => scopedIds.Contains(entry.EntryId)).ToArray();
    }

    public static bool NeedsCurrentAssetUpdateForPresentation(PackEntry entry) =>
        AssessEntryForPresentation(entry).NeedsCurrentAssetUpdate;

    public static bool HasPresentationAssetsForVariant(
        PackProject project,
        CurrentAssetProjectAssessment assessment,
        string variant)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(assessment);
        if (BuildVariants.IsThreeX(variant) || BuildVariants.IsFourX(variant))
        {
            return assessment.HasRequiredThreeXAssets;
        }

        var byId = assessment.Entries.ToDictionary(entry => entry.EntryId, StringComparer.Ordinal);
        return project.Entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.ProcessedVariant))
            .All(entry => byId.GetValueOrDefault(entry.EntryId)?.HasRequiredThreeXAssets == true);
    }

    public static string ProjectProcessActionLabel(PackProject project) =>
        ProjectProcessActionLabel(project, Assess(project));

    public static string ProjectProcessActionLabel(PackProject project, CurrentAssetProjectAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(project);
        var total = project.Entries.Count;
        if (total == 0)
        {
            return "Add content to enhance";
        }

        var scope = assessment.ProcessScope;
        if (scope.Count == 0)
        {
            return $"All {total} project DAT{(total == 1 ? "" : "s")} enhanced";
        }

        if (scope.All(entry => entry.NeedsCurrentAssetUpdate))
        {
            return $"Prepare current review choices for {scope.Count} DAT{(scope.Count == 1 ? "" : "s")}. Finished work will be reused.";
        }

        return $"Enhance {scope.Count} remaining DAT{(scope.Count == 1 ? "" : "s")} ({total} total)";
    }

    public static string ProjectProcessStatusText(PackProject project) =>
        ProjectProcessStatusText(project, Assess(project));

    public static string ProjectProcessStatusText(PackProject project, CurrentAssetProjectAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(project);
        var total = project.Entries.Count;
        if (total == 0)
        {
            return "Add content before Enhance.";
        }

        var scope = assessment.ProcessScope;
        if (scope.Count == 0)
        {
            return "Project Enhance is complete.";
        }

        if (scope.All(entry => entry.NeedsCurrentAssetUpdate))
        {
            return $"{scope.Count} DAT{(scope.Count == 1 ? "" : "s")} need current review choices. Finished work will be reused.";
        }

        return $"{scope.Count} DAT{(scope.Count == 1 ? "" : "s")} remain. Finished work will be reused.";
    }

    public static string ThreeXUnavailableMessage(PackProject project, string action) =>
        ThreeXUnavailableMessage(Assess(project), action);

    public static string ThreeXUnavailableMessage(CurrentAssetProjectAssessment assessment, string action)
    {
        var missing = assessment.MissingThreeX;
        if (missing.Count == 0)
        {
            return string.Empty;
        }

        var paths = string.Join(", ", missing.Select(entry => entry.SourceRelativePath));
        return $"Cannot {action} 3x because {missing.Count} project DAT{(missing.Count == 1 ? "" : "s")} lack required 3x review assets: {paths}. Use the project-wide Enhance action to prepare the missing current review choices; finished work will be reused.";
    }

    public static string VariantUnavailableMessage(PackProject project, string variant, string action) =>
        VariantUnavailableMessage(Assess(project), variant, action);

    public static string VariantUnavailableMessage(
        CurrentAssetProjectAssessment assessment, string variant, string action)
    {
        if (BuildVariants.IsThreeX(variant))
        {
            return ThreeXUnavailableMessage(assessment, action);
        }
        var missing = assessment.MissingThreeX;
        if (missing.Count == 0)
        {
            return string.Empty;
        }
        var paths = string.Join(", ", missing.Select(entry => entry.SourceRelativePath));
        if (!BuildVariants.IsFourX(variant))
        {
            return $"Cannot {action} the selected appearance because {missing.Count} project DAT" +
                $"{(missing.Count == 1 ? "" : "s")} lack current selected review assets: {paths}. " +
                "Use the project-wide Enhance action to recreate the current choice.";
        }
        return $"Cannot {action} refined 4x because {missing.Count} project DAT" +
            $"{(missing.Count == 1 ? "" : "s")} lack current refined-4x review assets: {paths}. " +
            "Use the project-wide Enhance action to prepare them; direct-4x work and cached masters will be reused where valid.";
    }

    public static bool HasCurrentAssetUpdateError(PackEntry entry) =>
        !string.IsNullOrEmpty(entry.CurrentAssetUpdateError);

    public static int ProjectUpdateFailureCount(PackProject project) =>
        project.Entries.Count(HasCurrentAssetUpdateError);

    public static (int DistinctCount, int StageFailedCount, int UpdateFailedCount) ProjectFailureCounts(PackProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var stageFailed = 0;
        var updateFailed = 0;
        var distinctFailed = 0;
        foreach (var entry in project.Entries)
        {
            var hasStageFail = entry.Stages.Any(stage => stage.Status == JobStageStatus.Failed);
            var hasUpdateFail = HasCurrentAssetUpdateError(entry);
            if (hasStageFail) stageFailed++;
            if (hasUpdateFail) updateFailed++;
            if (hasStageFail || hasUpdateFail) distinctFailed++;
        }
        return (distinctFailed, stageFailed, updateFailed);
    }

    public static (string Text, bool IsError) ProjectEnhanceStatus(PackProject project) =>
        ProjectEnhanceStatus(project, Assess(project));

    public static (string Text, bool IsError) ProjectEnhanceStatus(
        PackProject project, CurrentAssetProjectAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(project);
        var updateFailures = ProjectUpdateFailureCount(project);
        if (updateFailures > 0)
        {
            var firstError = project.Entries
                .First(HasCurrentAssetUpdateError).CurrentAssetUpdateError;
            return (
                $"{updateFailures} DAT{(updateFailures == 1 ? "" : "s")} failed to prepare current review choices: {firstError}. Use the project Enhance action to retry.",
                true);
        }
        return (ProjectProcessStatusText(project, assessment), false);
    }

    public static string EntryEnhanceWarning(PackEntry entry)
    {
        if (HasCurrentAssetUpdateError(entry))
            return "Enhance update failed — existing 2x/4x choices are preserved";
        return string.Empty;
    }

    public static string EntryEnhanceDetail(PackEntry entry)
    {
        var process = Stage(entry, "Process");
        if (process.Status == JobStageStatus.Completed)
        {
            if (HasCurrentAssetUpdateError(entry))
                return $"Review update failed: {entry.CurrentAssetUpdateError}";
            if (AssessEntryForPresentation(entry).HasRequiredThreeXAssets)
                return process.Summary;
            return "Finished work can be reused to prepare current review choices.";
        }
        if (process.Status == JobStageStatus.Failed)
            return entry.LastError ?? "Enhance stopped.";
        return "Waiting to enhance.";
    }

    public static void RequireThreeXAssets(PackProject project, string variant, string action)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!BuildVariants.IsKnown(variant))
        {
            throw new ArgumentException($"Unknown project appearance: {variant}", nameof(variant));
        }
        if (!BuildVariants.IsThreeX(variant))
        {
            return;
        }
        if (HasRequiredThreeXAssets(project))
        {
            return;
        }

        throw new InvalidOperationException(ThreeXUnavailableMessage(project, action));
    }

    public static void RequireVariantAssets(PackProject project, string variant, string action)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!BuildVariants.IsKnown(variant))
        {
            throw new ArgumentException($"Unknown project appearance: {variant}", nameof(variant));
        }
        if (BuildVariants.IsThreeX(variant))
        {
            RequireThreeXAssets(project, variant, action);
            return;
        }
        if (BuildVariants.IsFourX(variant))
        {
            if (HasRequiredThreeXAssets(project))
            {
                return;
            }
            throw new InvalidOperationException(VariantUnavailableMessage(project, variant, action));
        }

        var assessment = Assess(project);
        var byId = assessment.Entries.ToDictionary(entry => entry.EntryId, StringComparer.Ordinal);
        var invalidSelectedOutputs = project.Entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.ProcessedVariant) &&
                byId.GetValueOrDefault(entry.EntryId)?.HasRequiredThreeXAssets != true)
            .ToArray();
        if (invalidSelectedOutputs.Length == 0)
        {
            return;
        }

        var paths = string.Join(", ", invalidSelectedOutputs.Select(entry => entry.SourceRelativePath));
        throw new InvalidOperationException(
            $"Cannot {action} {variant} because {invalidSelectedOutputs.Length} project DAT" +
            $"{(invalidSelectedOutputs.Length == 1 ? "" : "s")} lack a valid selected review output: {paths}. " +
            "Use the project-wide Enhance action to recreate the current choice.");
    }

    public static void RequireVariantAssets(
        IReadOnlyList<JobManifest> manifests,
        string variant,
        string action)
    {
        ArgumentNullException.ThrowIfNull(manifests);
        if (!BuildVariants.IsKnown(variant))
        {
            throw new ArgumentException($"Unknown enhancement appearance: {variant}", nameof(variant));
        }
        var invalid = manifests
            .Select(manifest => (Manifest: manifest, Inspection: InspectRequiredAssets(ManifestEntry(manifest, variant))))
            .Where(item => !item.Inspection.Ready)
            .ToArray();
        if (invalid.Length == 0)
        {
            return;
        }
        var paths = string.Join(", ", invalid.Select(item => item.Manifest.SourceRelativePath));
        throw new InvalidOperationException(
            $"Cannot {action} {variant} because {invalid.Length} batch DAT" +
            $"{(invalid.Length == 1 ? "" : "s")} lack valid current review assets: {paths}.");
    }

    private static PackEntry ManifestEntry(JobManifest manifest, string variant) => new()
    {
        EntryId = manifest.Id,
        SourceDatPath = manifest.SourceDatPath,
        SourceRelativePath = manifest.SourceRelativePath,
        SourceBytes = manifest.SourceBytes,
        SourceSha256 = manifest.SourceSha256,
        WorkspacePath = manifest.WorkspacePath,
        AddedAtUtc = manifest.CreatedAtUtc,
        Stages = manifest.Stages.Where(stage => stage.Name != "Install").Select(stage => new JobStageState
        {
            Name = stage.Name,
            Status = stage.Status,
            Summary = stage.Summary,
            CompletedAtUtc = stage.CompletedAtUtc,
        }).ToList(),
        AnalysisReportPath = manifest.AnalysisReportPath,
        ProcessReportPath = manifest.ProcessReportPath,
        ReviewGalleryPath = manifest.ReviewGalleryPath,
        ReviewDecisionsPath = manifest.ReviewDecisionsPath,
        RequestedVariant = variant,
        ProcessedVariant = variant,
        PendingTextureIntents = manifest.PendingTextureIntents.ToList(),
        SourceFreshness = SourceFreshnessStatus.Current,
    };

    private static ThreeXInspection InspectThreeX(PackEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ProcessReportPath) || !File.Exists(entry.ProcessReportPath))
        {
            return ThreeXInspection.Fail("The Process report is missing.");
        }

        if (!TryRead<ProcessReport>(entry.ProcessReportPath, out var process) || process is null)
        {
            return ThreeXInspection.Fail("The Process report is unreadable.");
        }

        if (!process.Status.Equals("completed", StringComparison.OrdinalIgnoreCase))
        {
            return ThreeXInspection.Fail("The Process report is not completed.");
        }

        var processTextures = process.Textures ?? [];
        if (processTextures.Count == 0)
        {
            return ThreeXInspection.Fail("The Process report has no texture rows.");
        }

        if (process.EligibleTextureCount <= 0 || processTextures.Count != process.EligibleTextureCount)
        {
            return ThreeXInspection.Fail("The Process report texture count does not match the eligible set.");
        }

        if (process.CompletedTextureCount <= 0 || processTextures.Count != process.CompletedTextureCount)
        {
            return ThreeXInspection.Fail("The Process report texture count does not match the completed set.");
        }

        if (HasDuplicateBlocks(processTextures.Select(texture => texture.BlockIndex)))
        {
            return ThreeXInspection.Fail("The Process report repeats a texture block.");
        }

        if (processTextures.Any(texture => texture.BlockIndex < 0 || string.IsNullOrWhiteSpace(texture.TextureName)))
        {
            return ThreeXInspection.Fail("The Process report contains an invalid texture identity.");
        }

        var reviewPath = ResolveReviewReportPath(entry, process);
        if (string.IsNullOrWhiteSpace(reviewPath) || !File.Exists(reviewPath))
        {
            return ThreeXInspection.Fail("The Review report is missing.");
        }

        if (!TryRead<ReviewReport>(reviewPath, out var review) || review is null)
        {
            return ThreeXInspection.Fail("The Review report is unreadable.");
        }

        var reviewTextures = review.Textures ?? [];
        if (reviewTextures.Count == 0)
        {
            return ThreeXInspection.Fail("The Review report has no texture rows.");
        }

        if (HasDuplicateBlocks(reviewTextures.Select(texture => texture.BlockIndex)))
        {
            return ThreeXInspection.Fail("The Review report repeats a texture block.");
        }

        var processByBlock = processTextures.ToDictionary(texture => texture.BlockIndex);
        var reviewByBlock = reviewTextures.ToDictionary(texture => texture.BlockIndex);
        if (processByBlock.Count != reviewByBlock.Count ||
            processByBlock.Keys.Any(block => !reviewByBlock.ContainsKey(block)))
        {
            return ThreeXInspection.Fail("Process and Review texture identities do not match.");
        }

        foreach (var (block, processTexture) in processByBlock)
        {
            var reviewTexture = reviewByBlock[block];
            if (!string.Equals(
                    processTexture.TextureName.Trim(),
                    reviewTexture.TextureName.Trim(),
                    StringComparison.Ordinal))
            {
                return ThreeXInspection.Fail($"Process and Review names differ for block {block}.");
            }
        }

        var workspace = string.IsNullOrWhiteSpace(entry.WorkspacePath)
            ? Path.GetDirectoryName(entry.ProcessReportPath)!
            : entry.WorkspacePath;
        try
        {
            foreach (var processTexture in processTextures)
            {
                if (!IsContainedExistingFile(processTexture.Prepared3x, workspace))
                {
                    return ThreeXInspection.Fail($"Prepared 3x is missing for block {processTexture.BlockIndex}.");
                }

                if (!IsSha256Hex(processTexture.Prepared3xSha256))
                {
                    return ThreeXInspection.Fail($"Prepared 3x hash is missing or malformed for block {processTexture.BlockIndex}.");
                }

                if (!TrySha256(processTexture.Prepared3x, out var actualHash))
                {
                    return ThreeXInspection.Fail($"Prepared 3x is unreadable for block {processTexture.BlockIndex}.");
                }

                if (!actualHash.Equals(processTexture.Prepared3xSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return ThreeXInspection.Fail($"Prepared 3x hash does not match the file for block {processTexture.BlockIndex}.");
                }
            }

            foreach (var reviewTexture in reviewTextures)
            {
                var paths = new[]
                {
                    reviewTexture.Current3x,
                    reviewTexture.PaletteLocked3x,
                    reviewTexture.ColorPop3x,
                    reviewTexture.PaletteLocked3xPreview,
                    reviewTexture.ColorPop3xPreview,
                };
                if (paths.Any(path => !IsContainedExistingFile(path, workspace)))
                {
                    return ThreeXInspection.Fail($"Required 3x Review assets are missing for block {reviewTexture.BlockIndex}.");
                }
            }
        }
        catch (Exception)
        {
            return ThreeXInspection.Fail("Required 3x assets are unreadable.");
        }

        return ThreeXInspection.Pass();
    }

    private static ThreeXInspection InspectRequiredAssets(PackEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ProcessReportPath) || !File.Exists(entry.ProcessReportPath) ||
            !TryRead<ProcessReport>(entry.ProcessReportPath, out var process) || process is null)
        {
            return ThreeXInspection.Fail("The Process report is missing or unreadable.");
        }
        if (!string.IsNullOrWhiteSpace(process.SelectedVariant))
        {
            return InspectSelectedOutput(entry, process);
        }
        if (BuildVariants.IsFourX(entry.RequestedVariant))
        {
            return ThreeXInspection.Fail(
                "The completed 4x output predates the refined 4x restoration recipe.");
        }
        return InspectThreeX(entry);
    }

    private static ThreeXInspection InspectSelectedOutput(PackEntry entry, ProcessReport process)
    {
        if (!process.Status.Equals("completed", StringComparison.OrdinalIgnoreCase))
        {
            return ThreeXInspection.Fail("The selected-output Process report is not completed.");
        }
        if (!string.Equals(process.SelectedVariant, entry.RequestedVariant, StringComparison.OrdinalIgnoreCase))
        {
            return ThreeXInspection.Fail("The completed output uses a different appearance choice.");
        }
        if (!process.RestorationRecipe.Equals(
                ProcessReport.RefinedFourXRecipe,
                StringComparison.OrdinalIgnoreCase))
        {
            return ThreeXInspection.Fail("The completed output predates the routed restoration recipe.");
        }
        var textures = process.Textures ?? [];
        if (textures.Count == 0 || textures.Count != process.EligibleTextureCount ||
            textures.Count != process.CompletedTextureCount ||
            HasDuplicateBlocks(textures.Select(texture => texture.BlockIndex)))
        {
            return ThreeXInspection.Fail("The selected-output Process texture set is incomplete.");
        }
        var workspace = string.IsNullOrWhiteSpace(entry.WorkspacePath)
            ? Path.GetDirectoryName(entry.ProcessReportPath!)!
            : entry.WorkspacePath;
        foreach (var texture in textures)
        {
            if (texture.SelectedActualScale is not (>= 1 and <= 4) ||
                !IsContainedExistingFile(texture.SelectedOutput, workspace) ||
                !IsSha256Hex(texture.SelectedOutputSha256) ||
                !TrySha256(texture.SelectedOutput, out var actualHash) ||
                !actualHash.Equals(texture.SelectedOutputSha256, StringComparison.OrdinalIgnoreCase))
            {
                return ThreeXInspection.Fail(
                    $"The selected review output is missing or invalid for block {texture.BlockIndex}.");
            }
        }
        var reviewPath = ResolveReviewReportPath(entry, process);
        if (string.IsNullOrWhiteSpace(reviewPath) || !File.Exists(reviewPath) ||
            !TryRead<ReviewReport>(reviewPath, out var review) || review is null ||
            !string.Equals(review.SelectedVariant, process.SelectedVariant, StringComparison.OrdinalIgnoreCase))
        {
            return ThreeXInspection.Fail("The selected-output Review report is missing or inconsistent.");
        }
        var reviewTextures = review.Textures ?? [];
        if (reviewTextures.Count != textures.Count ||
            reviewTextures.Any(texture => !IsContainedExistingFile(texture.SelectedPreview, workspace)))
        {
            return ThreeXInspection.Fail("The selected-output Review images are incomplete.");
        }
        return ThreeXInspection.Pass();
    }

    private static string ResolveReviewReportPath(PackEntry entry, ProcessReport process)
    {
        if (!string.IsNullOrWhiteSpace(process.ReviewReport))
        {
            return process.ReviewReport;
        }

        var processDirectory = Path.GetDirectoryName(entry.ProcessReportPath);
        return processDirectory is null
            ? string.Empty
            : Path.Combine(processDirectory, "review", "report.json");
    }

    private static bool HasDuplicateBlocks(IEnumerable<int> blocks)
    {
        var seen = new HashSet<int>();
        return blocks.Any(block => !seen.Add(block));
    }

    private static bool IsContainedExistingFile(string? path, string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            PathGuard.EnsureInside(path, workspaceRoot, "3x asset is outside the DAT workspace.");
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsSha256Hex(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Sha256Hex.IsMatch(value);

    private static bool TrySha256(string path, out string hash)
    {
        try
        {
            hash = FileHash.Sha256(path);
            return true;
        }
        catch (Exception)
        {
            hash = string.Empty;
            return false;
        }
    }

    private static bool TryRead<T>(string path, out T? value)
    {
        value = default;
        try
        {
            value = JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions);
            return value is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static JobStageState Stage(PackEntry entry, string name) =>
        entry.Stages.Single(stage => stage.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private sealed record ThreeXInspection(bool Ready, string Reason)
    {
        public static ThreeXInspection Pass() => new(true, "Current 3x review assets are present.");

        public static ThreeXInspection Fail(string reason) => new(false, reason);
    }
}
