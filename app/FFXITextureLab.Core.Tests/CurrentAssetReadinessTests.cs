using System.Text.Json;
using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class CurrentAssetReadinessTests
{
    [Fact]
    public void SelectedOnlyReportIsReadyWithoutUnchosenScalesOrTreatment()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        var entry = fixture.Entries[0];
        entry.RequestedVariant = BuildVariants.Standard4X;
        fixture.WriteSelectedReports(entry, BuildVariants.Standard4X, blockCount: 2);

        var assessment = CurrentAssetReadiness.AssessEntry(entry);

        Assert.True(assessment.HasRequiredThreeXAssets);
        Assert.False(assessment.NeedsCurrentAssetUpdate);
        Assert.False(assessment.IsInProjectProcessScope);

        entry.RequestedVariant = BuildVariants.Enhanced2X;
        Assert.True(CurrentAssetReadiness.NeedsCurrentAssetUpdate(entry));
    }

    [Fact]
    public void PresentationAssessmentUsesCompletionMetadataWithoutOpeningArtifacts()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        var entry = fixture.Entries[0];
        entry.RequestedVariant = BuildVariants.Standard4X;
        fixture.WriteSelectedReports(entry, BuildVariants.Standard4X, blockCount: 1);
        entry.ProcessedVariant = BuildVariants.Standard4X;
        File.Delete(entry.ProcessReportPath!);

        var presentation = CurrentAssetReadiness.AssessEntryForPresentation(entry);

        Assert.True(presentation.HasRequiredThreeXAssets);
        Assert.False(presentation.NeedsCurrentAssetUpdate);
        Assert.False(presentation.IsInProjectProcessScope);
        Assert.False(CurrentAssetReadiness.AssessEntry(entry).HasRequiredThreeXAssets);
    }

    [Fact]
    public void PresentationAssessmentInvalidatesAChangedAppearance()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        var entry = fixture.Entries[0];
        fixture.WriteSelectedReports(entry, BuildVariants.Enhanced4X, blockCount: 1);
        entry.ProcessedVariant = BuildVariants.Enhanced4X;
        entry.RequestedVariant = BuildVariants.Standard4X;

        var presentation = CurrentAssetReadiness.AssessEntryForPresentation(entry);

        Assert.True(presentation.NeedsCurrentAssetUpdate);
        Assert.True(presentation.IsInProjectProcessScope);
    }

    [Fact]
    public void SelectedTwoXStillReceivesTheDeepPreApprovalAudit()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        var entry = fixture.Entries[0];
        entry.RequestedVariant = BuildVariants.Enhanced2X;
        entry.ProcessedVariant = BuildVariants.Enhanced2X;
        fixture.WriteSelectedReports(entry, BuildVariants.Enhanced2X, blockCount: 1);
        var selectedOutput = JsonSerializer.Deserialize<ProcessReport>(
            File.ReadAllText(entry.ProcessReportPath!))!.Textures[0].SelectedOutput;
        File.Delete(selectedOutput);

        var error = Assert.Throws<InvalidOperationException>(() =>
            CurrentAssetReadiness.RequireVariantAssets(
                fixture.Project, BuildVariants.Enhanced2X, "approve"));

        Assert.Contains("valid selected review output", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DirectFourXSelectedReportIsInvalidatedForRefinedFourX()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        var entry = fixture.Entries[0];
        entry.RequestedVariant = BuildVariants.Enhanced4X;
        fixture.WriteSelectedReports(entry, BuildVariants.Enhanced4X, blockCount: 1, recipe: "");

        var assessment = CurrentAssetReadiness.AssessEntry(entry);

        Assert.True(assessment.NeedsCurrentAssetUpdate);
        Assert.Contains("routed restoration", assessment.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OldDirectFourXSelectedReportIsInvalidatedForSinglePassFourX()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        var entry = fixture.Entries[0];
        entry.RequestedVariant = BuildVariants.Enhanced4XSinglePass;
        fixture.WriteSelectedReports(
            entry,
            BuildVariants.Enhanced4XSinglePass,
            blockCount: 1,
            recipe: "direct-4x-v1");

        var assessment = CurrentAssetReadiness.AssessEntry(entry);

        Assert.True(assessment.NeedsCurrentAssetUpdate);
        Assert.Contains("routed restoration", assessment.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LegacyCompletedReportsWithoutThreeXNeedCurrentAssetUpdate()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);

        var assessment = CurrentAssetReadiness.AssessEntry(fixture.Entries[0]);

        Assert.True(assessment.ProcessCompleted);
        Assert.True(assessment.NeedsCurrentAssetUpdate);
        Assert.False(assessment.HasRequiredThreeXAssets);
        Assert.True(assessment.IsInProjectProcessScope);
        Assert.Equal(
            "Prepare current review choices for 1 DAT. Finished work will be reused.",
            CurrentAssetReadiness.ProjectProcessActionLabel(fixture.Project));
    }

    [Fact]
    public void CompleteCurrentReportsAreNotSelectedForRedundantUpdate()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteCurrentThreeXReports(fixture.Entries[0], blockCount: 2);

        var assessment = CurrentAssetReadiness.AssessEntry(fixture.Entries[0]);

        Assert.True(assessment.HasRequiredThreeXAssets);
        Assert.False(assessment.NeedsCurrentAssetUpdate);
        Assert.False(assessment.IsInProjectProcessScope);
        Assert.Empty(CurrentAssetReadiness.ProjectProcessScope(fixture.Project));
        Assert.Equal(
            "All 1 project DAT enhanced",
            CurrentAssetReadiness.ProjectProcessActionLabel(fixture.Project));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unreadable")]
    [InlineData("partial")]
    [InlineData("duplicate")]
    [InlineData("mismatched")]
    [InlineData("missing-counts")]
    [InlineData("zero-counts")]
    public void BrokenThreeXRowsFailClosed(string defect)
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteCurrentThreeXReports(fixture.Entries[0], blockCount: 2);
        fixture.ApplyDefect(fixture.Entries[0], defect);

        Assert.False(CurrentAssetReadiness.HasRequiredThreeXAssets(fixture.Entries[0]));
        Assert.True(CurrentAssetReadiness.NeedsCurrentAssetUpdate(fixture.Entries[0]));
    }

    [Fact]
    public void TwoEntryLegacyProjectYieldsOneScopeContainingBoth()
    {
        using var fixture = new ReadinessFixture(entryCount: 2);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);
        fixture.WriteLegacyReports(fixture.Entries[1], blockCount: 3);

        var scope = CurrentAssetReadiness.ProjectProcessScope(fixture.Project);

        Assert.Equal(2, scope.Count);
        Assert.Equal(
            ["ROM/1/35.DAT", "ROM/1/31.DAT"],
            scope.Select(entry => entry.SourceRelativePath).ToArray());
        Assert.Equal(
            "Prepare current review choices for 2 DATs. Finished work will be reused.",
            CurrentAssetReadiness.ProjectProcessActionLabel(fixture.Project));
        Assert.Contains("Finished work will be reused", CurrentAssetReadiness.ProjectProcessStatusText(fixture.Project));
    }

    [Fact]
    public void ThreeXApprovalIsRejectedEarlyAndDoesNotPersist()
    {
        using var fixture = new ReadinessFixture(entryCount: 2);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);
        fixture.WriteLegacyReports(fixture.Entries[1], blockCount: 2);
        fixture.Project.ApprovedVariant = BuildVariants.Enhanced2X;
        var approver = new ProjectReviewApprover();

        var twoX = approver.Approve(fixture.Project, BuildVariants.Standard2X);
        Assert.Equal(2, twoX.Count);
        Assert.Equal(BuildVariants.Enhanced2X, fixture.Project.ApprovedVariant);
        var priorDecisions = File.ReadAllText(fixture.Entries[0].ReviewDecisionsPath!);

        var error = Assert.Throws<InvalidOperationException>(
            () => approver.Approve(fixture.Project, BuildVariants.Enhanced3X));
        Assert.Contains("2 project DATs", error.Message);
        Assert.Contains("ROM/1/35.DAT", error.Message);
        Assert.Contains("ROM/1/31.DAT", error.Message);
        Assert.Contains("project-wide Enhance action", error.Message);
        Assert.Equal(BuildVariants.Enhanced2X, fixture.Project.ApprovedVariant);
        Assert.Equal(priorDecisions, File.ReadAllText(fixture.Entries[0].ReviewDecisionsPath!));
        Assert.Equal(
            JobStageStatus.Completed,
            fixture.Entries[0].Stages.Single(stage => stage.Name == "Review").Status);
    }

    [Fact]
    public void LegacyTwoXRemainsUsableButLegacyFourXRequiresRefinedAssets()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);
        var approver = new ProjectReviewApprover();

        var standard = approver.Approve(fixture.Project, BuildVariants.Standard2X);
        fixture.Entries[0].RequestedVariant = BuildVariants.Enhanced4X;
        var error = Assert.Throws<InvalidOperationException>(
            () => approver.Approve(fixture.Project, BuildVariants.Enhanced4X));

        Assert.Single(standard);
        Assert.Contains("refined 4x", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StandardAndEnhancedThreeXApprovalSucceedAfterCurrentAssetsExist()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteCurrentThreeXReports(fixture.Entries[0], blockCount: 2);
        var approver = new ProjectReviewApprover();

        var standard = approver.Approve(fixture.Project, BuildVariants.Standard3X);
        var enhanced = approver.Approve(fixture.Project, BuildVariants.Enhanced3X);

        Assert.Single(standard);
        Assert.Single(enhanced);
        Assert.Equal(2, enhanced[0].IncludedCount);
    }

    [Fact]
    public void DefensivePreBuildGateRejectsMissingThreeXAfterApprovalDrift()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteCurrentThreeXReports(fixture.Entries[0], blockCount: 2);
        var approver = new ProjectReviewApprover();
        approver.Approve(fixture.Project, BuildVariants.Enhanced3X);
        fixture.Project.ApprovedVariant = BuildVariants.Enhanced3X;
        File.Delete(Path.Combine(fixture.Entries[0].WorkspacePath, "artifacts", "process", "review",
            "protected-color-pop-3x", "block-4.png"));

        var error = Assert.Throws<InvalidOperationException>(
            () => CurrentAssetReadiness.RequireThreeXAssets(fixture.Project, BuildVariants.Enhanced3X, "build"));
        Assert.Contains("Cannot build 3x", error.Message);
        Assert.Contains("ROM/1/35.DAT", error.Message);
        Assert.False(CurrentAssetReadiness.HasRequiredThreeXAssets(fixture.Project));
        CurrentAssetReadiness.RequireThreeXAssets(fixture.Project, BuildVariants.Enhanced2X, "build");
    }

    [Fact]
    public void ProjectEnhanceStatusShowsErrorWhenUpdateFailed()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);
        fixture.Entries[0].CurrentAssetUpdateError = "Worker timeout during 3x preparation.";

        var (text, isError) = CurrentAssetReadiness.ProjectEnhanceStatus(fixture.Project);

        Assert.True(isError);
        Assert.Contains("Worker timeout during 3x preparation.", text);
        Assert.Contains("retry", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProjectEnhanceStatusIsNormalWhenNoUpdateError()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);

        var (text, isError) = CurrentAssetReadiness.ProjectEnhanceStatus(fixture.Project);

        Assert.False(isError);
        Assert.Contains("current review choices", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EntryEnhanceWarningShowsErrorAndPreservesLegacyNote()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);
        fixture.Entries[0].CurrentAssetUpdateError = "Connection lost.";

        var warning = CurrentAssetReadiness.EntryEnhanceWarning(fixture.Entries[0]);
        Assert.Contains("Enhance update failed", warning);
        Assert.Contains("2x/4x", warning);
    }

    [Fact]
    public void EntryEnhanceWarningIsEmptyWithoutError()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);

        Assert.Equal(string.Empty, CurrentAssetReadiness.EntryEnhanceWarning(fixture.Entries[0]));
    }

    [Fact]
    public void EntryEnhanceDetailShowsErrorInsteadOfGenericReuse()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);
        fixture.Entries[0].CurrentAssetUpdateError = "Hash mismatch on block 4.";

        var detail = CurrentAssetReadiness.EntryEnhanceDetail(fixture.Entries[0]);
        Assert.Contains("Hash mismatch on block 4.", detail);
        Assert.DoesNotContain("reused", detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EntryEnhanceDetailShowsGenericReuseWithoutError()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);

        var detail = CurrentAssetReadiness.EntryEnhanceDetail(fixture.Entries[0]);
        Assert.Contains("reused", detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MixedTwoDatProjectCountsAndPathsAreCorrect()
    {
        using var fixture = new ReadinessFixture(entryCount: 2);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);
        fixture.WriteLegacyReports(fixture.Entries[1], blockCount: 3);
        fixture.Entries[0].CurrentAssetUpdateError = "Entry 0 failed.";

        Assert.Equal(1, CurrentAssetReadiness.ProjectUpdateFailureCount(fixture.Project));
        Assert.True(CurrentAssetReadiness.HasCurrentAssetUpdateError(fixture.Entries[0]));
        Assert.False(CurrentAssetReadiness.HasCurrentAssetUpdateError(fixture.Entries[1]));

        var (text, isError) = CurrentAssetReadiness.ProjectEnhanceStatus(fixture.Project);
        Assert.True(isError);
        Assert.Contains("1 DAT", text);
        Assert.Contains("Entry 0 failed.", text);

        var scope = CurrentAssetReadiness.ProjectProcessScope(fixture.Project);
        Assert.Equal(2, scope.Count);
        Assert.Equal(
            "Prepare current review choices for 2 DATs. Finished work will be reused.",
            CurrentAssetReadiness.ProjectProcessActionLabel(fixture.Project));
    }

    [Fact]
    public void TwoXRemainsAvailableWhileThreeXAndRefinedFourXAreBlockedAfterUpdateFailure()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);
        fixture.Entries[0].CurrentAssetUpdateError = "Update crashed.";
        var approver = new ProjectReviewApprover();

        Assert.Single(approver.Approve(fixture.Project, BuildVariants.Standard2X));
        fixture.Entries[0].RequestedVariant = BuildVariants.Enhanced4X;
        var error4x = Assert.Throws<InvalidOperationException>(
            () => approver.Approve(fixture.Project, BuildVariants.Enhanced4X));
        Assert.Contains("refined 4x", error4x.Message, StringComparison.OrdinalIgnoreCase);

        fixture.Entries[0].RequestedVariant = BuildVariants.Enhanced3X;
        var error3x = Assert.Throws<InvalidOperationException>(
            () => approver.Approve(fixture.Project, BuildVariants.Enhanced3X));
        Assert.Contains("project-wide Enhance action", error3x.Message);
    }

    [Fact]
    public void SuccessfulRetryRestoresNormalPresentationState()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteCurrentThreeXReports(fixture.Entries[0], blockCount: 2);
        fixture.Entries[0].CurrentAssetUpdateError = null;

        var (text, isError) = CurrentAssetReadiness.ProjectEnhanceStatus(fixture.Project);
        Assert.False(isError);
        Assert.Contains("complete", text, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(string.Empty, CurrentAssetReadiness.EntryEnhanceWarning(fixture.Entries[0]));
        Assert.Equal(0, CurrentAssetReadiness.ProjectUpdateFailureCount(fixture.Project));
    }

    [Fact]
    public void ProjectFailureCountsDoesNotDoubleCountSameEntry()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);
        fixture.Entries[0].CurrentAssetUpdateError = "Update failed.";
        fixture.Entries[0].Stages.Single(s => s.Name == "Build").Status = JobStageStatus.Failed;

        var (distinct, stageFailed, updateFailed) = CurrentAssetReadiness.ProjectFailureCounts(fixture.Project);

        Assert.Equal(1, distinct);
        Assert.Equal(1, stageFailed);
        Assert.Equal(1, updateFailed);
    }

    [Fact]
    public void ProjectFailureCountsTwoDatsMixedFailures()
    {
        using var fixture = new ReadinessFixture(entryCount: 2);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);
        fixture.WriteLegacyReports(fixture.Entries[1], blockCount: 2);
        fixture.Entries[0].CurrentAssetUpdateError = "Update failed.";
        fixture.Entries[1].Stages.Single(s => s.Name == "Build").Status = JobStageStatus.Failed;

        var (distinct, stageFailed, updateFailed) = CurrentAssetReadiness.ProjectFailureCounts(fixture.Project);

        Assert.Equal(2, distinct);
        Assert.Equal(1, stageFailed);
        Assert.Equal(1, updateFailed);
    }

    [Fact]
    public void ProjectFailureCountsNoFailuresReturnsZero()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteCurrentThreeXReports(fixture.Entries[0], blockCount: 2);

        var (distinct, stageFailed, updateFailed) = CurrentAssetReadiness.ProjectFailureCounts(fixture.Project);

        Assert.Equal(0, distinct);
        Assert.Equal(0, stageFailed);
        Assert.Equal(0, updateFailed);
    }

    [Fact]
    public void PostInvalidationEntryIsExcludedFromFailureCountsAndProcessScope()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteLegacyReports(fixture.Entries[0], blockCount: 2);
        fixture.Entries[0].SourceFreshness = SourceFreshnessStatus.Changed;
        fixture.Entries[0].Stages.Single(s => s.Name == "Analyze").Status = JobStageStatus.Blocked;
        fixture.Entries[0].Stages.Single(s => s.Name == "Process").Status = JobStageStatus.Ready;
        fixture.Entries[0].CurrentAssetUpdateError = null;

        Assert.False(CurrentAssetReadiness.HasCurrentAssetUpdateError(fixture.Entries[0]));
        Assert.Equal(0, CurrentAssetReadiness.ProjectUpdateFailureCount(fixture.Project));
        var (distinct, _, _) = CurrentAssetReadiness.ProjectFailureCounts(fixture.Project);
        Assert.Equal(0, distinct);
        var assessment = CurrentAssetReadiness.AssessEntry(fixture.Entries[0]);
        Assert.False(assessment.ProcessCompleted);
        Assert.False(assessment.NeedsCurrentAssetUpdate);
        Assert.False(assessment.IsInProjectProcessScope);
    }

    [Fact]
    public void UnreadablePreparedThreeXFileFailsClosed()
    {
        using var fixture = new ReadinessFixture(entryCount: 1);
        fixture.WriteCurrentThreeXReports(fixture.Entries[0], blockCount: 2);
        var prepared = Path.Combine(
            fixture.Entries[0].WorkspacePath,
            "artifacts",
            "process",
            "prepared-3x",
            "block-4.png");
        using var locked = new FileStream(prepared, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.False(CurrentAssetReadiness.HasRequiredThreeXAssets(fixture.Entries[0]));
        Assert.True(CurrentAssetReadiness.NeedsCurrentAssetUpdate(fixture.Entries[0]));
        Assert.Contains(
            "unreadable",
            CurrentAssetReadiness.AssessEntry(fixture.Entries[0]).Reason,
            StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ReadinessFixture : IDisposable
    {
        public ReadinessFixture(int entryCount)
        {
            Root = Path.Combine(Path.GetTempPath(), $"ffxi-current-assets-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
            Project = new PackProject
            {
                Id = "project-readiness",
                Name = "Readiness",
                GameRootPath = Root,
                WorkspacePath = Path.Combine(Root, "project"),
            };
            Directory.CreateDirectory(Project.WorkspacePath);
            var relativePaths = new[] { "ROM/1/35.DAT", "ROM/1/31.DAT" };
            for (var index = 0; index < entryCount; index++)
            {
                var relative = relativePaths[index];
                var source = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                File.WriteAllBytes(source, [(byte)(index + 1)]);
                var workspace = Path.Combine(Project.WorkspacePath, "entries", $"entry-{index}");
                Directory.CreateDirectory(workspace);
                var entry = new PackEntry
                {
                    EntryId = $"entry-{index}",
                    SourceDatPath = source,
                    SourceRelativePath = relative,
                    SourceBytes = 1,
                    SourceSha256 = FileHash.Sha256(source),
                    WorkspacePath = workspace,
                    SourceFreshness = SourceFreshnessStatus.Current,
                    Stages =
                    [
                        new JobStageState { Name = "Setup", Status = JobStageStatus.Completed },
                        new JobStageState { Name = "Analyze", Status = JobStageStatus.Completed },
                        new JobStageState { Name = "Process", Status = JobStageStatus.Completed },
                        new JobStageState { Name = "Review", Status = JobStageStatus.Completed },
                        new JobStageState { Name = "Build", Status = JobStageStatus.Completed },
                    ],
                };
                Project.Entries.Add(entry);
            }
        }

        public string Root { get; }
        public PackProject Project { get; }
        public IReadOnlyList<PackEntry> Entries => Project.Entries;

        public void WriteLegacyReports(PackEntry entry, int blockCount)
        {
            entry.RequestedVariant = BuildVariants.Enhanced2X;
            WriteReports(entry, blockCount, includeThreeX: false);
        }

        public void WriteCurrentThreeXReports(PackEntry entry, int blockCount)
        {
            entry.RequestedVariant = BuildVariants.Enhanced3X;
            WriteReports(entry, blockCount, includeThreeX: true);
        }

        public void WriteSelectedReports(
            PackEntry entry,
            string variant,
            int blockCount,
            string? recipe = null)
        {
            var processRoot = Path.Combine(entry.WorkspacePath, "artifacts", "process");
            var reviewRoot = Path.Combine(processRoot, "review");
            Directory.CreateDirectory(reviewRoot);
            var processTextures = new List<ProcessTexture>();
            var reviewTextures = new List<ReviewTexture>();
            for (var index = 0; index < blockCount; index++)
            {
                var block = 4 + index;
                var output = Path.Combine(reviewRoot, "palette-locked-4x", $"block-{block}.png");
                var preview = Path.Combine(reviewRoot, "rgb-preview", "palette-locked-4x", $"block-{block}.png");
                WriteFile(output, $"selected-{block}");
                WriteFile(preview, $"preview-{block}");
                processTextures.Add(new ProcessTexture
                {
                    BlockIndex = block,
                    TextureName = $"model wall {block}",
                    SelectedOutput = output,
                    SelectedOutputSha256 = FileHash.Sha256(output),
                    SelectedActualScale = 4,
                });
                reviewTextures.Add(new ReviewTexture
                {
                    BlockIndex = block,
                    TextureName = $"model wall {block}",
                    SelectedPreview = preview,
                    ActualScale = 4,
                    MaterializedScale = 4,
                });
            }
            var processPath = Path.Combine(processRoot, "process-report.json");
            var reviewPath = Path.Combine(reviewRoot, "report.json");
            File.WriteAllText(processPath, JsonSerializer.Serialize(new ProcessReport
            {
                Status = "completed",
                SelectedVariant = variant,
                RestorationRecipe = recipe ?? ProcessReport.RefinedFourXRecipe,
                EligibleTextureCount = blockCount,
                CompletedTextureCount = blockCount,
                ReviewReport = reviewPath,
                Textures = processTextures,
            }));
            File.WriteAllText(reviewPath, JsonSerializer.Serialize(new ReviewReport
            {
                SelectedVariant = variant,
                Textures = reviewTextures,
            }));
            entry.ProcessReportPath = processPath;
        }

        public void ApplyDefect(PackEntry entry, string defect)
        {
            var processPath = entry.ProcessReportPath!;
            var reviewPath = Path.Combine(Path.GetDirectoryName(processPath)!, "review", "report.json");
            switch (defect)
            {
                case "missing":
                    File.Delete(reviewPath);
                    break;
                case "unreadable":
                    File.WriteAllText(reviewPath, "{ definitely-not-json");
                    break;
                case "partial":
                    var review = JsonSerializer.Deserialize<ReviewReport>(File.ReadAllText(reviewPath))!;
                    review.Textures[0] = new ReviewTexture
                    {
                        BlockIndex = review.Textures[0].BlockIndex,
                        TextureName = review.Textures[0].TextureName,
                        PaletteLocked3x = review.Textures[0].PaletteLocked3x,
                        ColorPop3x = review.Textures[0].ColorPop3x,
                        Current3x = review.Textures[0].Current3x,
                        PaletteLocked3xPreview = review.Textures[0].PaletteLocked3xPreview,
                    };
                    File.WriteAllText(reviewPath, JsonSerializer.Serialize(review));
                    break;
                case "duplicate":
                    var process = JsonSerializer.Deserialize<ProcessReport>(File.ReadAllText(processPath))!;
                    process.Textures.Add(process.Textures[0]);
                    File.WriteAllText(processPath, JsonSerializer.Serialize(process));
                    break;
                case "missing-counts":
                    using (var document = JsonDocument.Parse(File.ReadAllText(processPath)))
                    {
                        var stripped = new Dictionary<string, JsonElement>();
                        foreach (var property in document.RootElement.EnumerateObject())
                        {
                            if (property.Name is "eligible_texture_count" or "completed_texture_count")
                            {
                                continue;
                            }
                            stripped[property.Name] = property.Value.Clone();
                        }
                        File.WriteAllText(processPath, JsonSerializer.Serialize(stripped));
                    }
                    break;
                case "zero-counts":
                    var zeroCounts = JsonSerializer.Deserialize<ProcessReport>(File.ReadAllText(processPath))!;
                    File.WriteAllText(processPath, JsonSerializer.Serialize(new ProcessReport
                    {
                        Status = zeroCounts.Status,
                        EligibleTextureCount = 0,
                        CompletedTextureCount = 0,
                        ReviewReport = zeroCounts.ReviewReport,
                        Textures = zeroCounts.Textures,
                    }));
                    break;
                case "mismatched":
                    var mismatched = JsonSerializer.Deserialize<ReviewReport>(File.ReadAllText(reviewPath))!;
                    mismatched.Textures[0] = new ReviewTexture
                    {
                        BlockIndex = 99,
                        TextureName = "other",
                        Current3x = mismatched.Textures[0].Current3x,
                        PaletteLocked3x = mismatched.Textures[0].PaletteLocked3x,
                        ColorPop3x = mismatched.Textures[0].ColorPop3x,
                        PaletteLocked3xPreview = mismatched.Textures[0].PaletteLocked3xPreview,
                        ColorPop3xPreview = mismatched.Textures[0].ColorPop3xPreview,
                    };
                    File.WriteAllText(reviewPath, JsonSerializer.Serialize(mismatched));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(defect), defect, "Unknown defect.");
            }
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, true);
            }
        }

        private void WriteReports(PackEntry entry, int blockCount, bool includeThreeX)
        {
            var processRoot = Path.Combine(entry.WorkspacePath, "artifacts", "process");
            var reviewRoot = Path.Combine(processRoot, "review");
            Directory.CreateDirectory(reviewRoot);
            Directory.CreateDirectory(Path.Combine(entry.WorkspacePath, "artifacts"));
            var processTextures = new List<ProcessTexture>();
            var reviewTextures = new List<ReviewTexture>();
            for (var index = 0; index < blockCount; index++)
            {
                var block = 4 + index;
                var name = $"model wall {block}";
                var prepared3x = Path.Combine(processRoot, "prepared-3x", $"block-{block}.png");
                var current3x = Path.Combine(reviewRoot, "prepared-3x", $"block-{block}.png");
                var palette3x = Path.Combine(reviewRoot, "palette-locked-3x", $"block-{block}.png");
                var color3x = Path.Combine(reviewRoot, "protected-color-pop-3x", $"block-{block}.png");
                var palettePreview = Path.Combine(reviewRoot, "rgb-preview", "palette-locked-3x", $"block-{block}.png");
                var colorPreview = Path.Combine(reviewRoot, "rgb-preview", "protected-color-pop-3x", $"block-{block}.png");
                if (includeThreeX)
                {
                    WriteFile(prepared3x, $"prepared-{block}");
                    WriteFile(current3x, $"current-{block}");
                    WriteFile(palette3x, $"palette-{block}");
                    WriteFile(color3x, $"color-{block}");
                    WriteFile(palettePreview, $"palette-preview-{block}");
                    WriteFile(colorPreview, $"color-preview-{block}");
                }
                processTextures.Add(new ProcessTexture
                {
                    BlockIndex = block,
                    TextureName = name,
                    Prepared3x = includeThreeX ? prepared3x : string.Empty,
                    Prepared3xSha256 = includeThreeX ? FileHash.Sha256(prepared3x) : string.Empty,
                });
                reviewTextures.Add(new ReviewTexture
                {
                    BlockIndex = block,
                    TextureName = name,
                    Current3x = includeThreeX ? current3x : string.Empty,
                    PaletteLocked3x = includeThreeX ? palette3x : string.Empty,
                    ColorPop3x = includeThreeX ? color3x : string.Empty,
                    PaletteLocked3xPreview = includeThreeX ? palettePreview : string.Empty,
                    ColorPop3xPreview = includeThreeX ? colorPreview : string.Empty,
                });
            }

            var processPath = Path.Combine(processRoot, "process-report.json");
            var reviewPath = Path.Combine(reviewRoot, "report.json");
            File.WriteAllText(processPath, JsonSerializer.Serialize(new ProcessReport
            {
                Status = "completed",
                EligibleTextureCount = blockCount,
                CompletedTextureCount = blockCount,
                ReviewReport = reviewPath,
                Textures = processTextures,
            }));
            File.WriteAllText(reviewPath, JsonSerializer.Serialize(new ReviewReport
            {
                ColorPopAmount = 0.6,
                Textures = reviewTextures,
            }));
            var decisionsPath = Path.Combine(entry.WorkspacePath, "artifacts", "review-decisions.json");
            File.WriteAllText(decisionsPath, JsonSerializer.Serialize(new
            {
                schema_version = 1,
                included_texture_count = blockCount,
                excluded_texture_count = 0,
                textures = reviewTextures.Select(texture => new
                {
                    block_index = texture.BlockIndex,
                    texture_name = texture.TextureName,
                    included = true,
                }).ToArray(),
            }));
            entry.ProcessReportPath = processPath;
            entry.ReviewDecisionsPath = decisionsPath;
        }

        private static void WriteFile(string path, string contents)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
        }
    }
}
