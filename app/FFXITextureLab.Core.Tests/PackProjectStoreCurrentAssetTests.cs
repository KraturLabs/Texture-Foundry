using System.Text.Json;
using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class PackProjectStoreCurrentAssetTests
{
    [Fact]
    public void ChangingRequestedAppearancePreservesProcessAndInvalidatesStaleApprovalAndBuild()
    {
        using var fixture = new StoreFixture();

        fixture.Store.SetProjectRequestedVariant(fixture.Project, BuildVariants.Standard4X);

        Assert.Equal(BuildVariants.Standard4X, fixture.Entry.RequestedVariant);
        Assert.Equal(JobStageStatus.Completed, fixture.Process.Status);
        Assert.Equal(JobStageStatus.NotStarted, fixture.Review.Status);
        Assert.Equal(JobStageStatus.NotStarted, fixture.Build.Status);
        Assert.Null(fixture.Entry.ReviewDecisionsPath);
        Assert.Null(fixture.Entry.BuildReportPath);
        Assert.Null(fixture.Project.ApprovedVariant);
        Assert.Null(fixture.Project.BuildReportPath);
        Assert.Equal("Process", fixture.Entry.CurrentStage);

        var reloaded = fixture.Store.LoadAll().Single(project => project.Id == fixture.Project.Id);
        var reloadedEntry = reloaded.Entries.Single();
        Assert.Equal(BuildVariants.Standard4X, reloadedEntry.RequestedVariant);
        Assert.Equal(JobStageStatus.Completed,
            reloadedEntry.Stages.Single(stage => stage.Name == "Process").Status);
        Assert.Null(reloaded.ApprovedVariant);
        Assert.Null(reloaded.BuildReportPath);
    }

    [Fact]
    public void SuccessfulLegacyUpdatePreservesReviewApprovalAndBuilds()
    {
        using var fixture = new StoreFixture();
        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessCompleted(
            fixture.Project,
            fixture.Entry,
            fixture.Entry.ProcessReportPath!,
            Path.Combine(Path.GetDirectoryName(fixture.Entry.ProcessReportPath!)!, "review", "index.html"),
            "Prepared current review choices.",
            preserveCompletedReview: true);

        fixture.AssertLegacyCapabilityPreserved(expectError: false);
        Assert.Equal(JobStageStatus.Completed, fixture.Process.Status);
        Assert.Null(fixture.Entry.LastError);
        Assert.Single(new ProjectReviewApprover().Approve(fixture.Project, BuildVariants.Enhanced2X));
    }

    [Fact]
    public void CancelledLegacyUpdateRestoresCompletedProcessAndPreservesLegacyState()
    {
        using var fixture = new StoreFixture();
        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessCancelled(fixture.Project, fixture.Entry, preserveCompletedReview: true);

        fixture.AssertLegacyCapabilityPreserved(expectError: false);
        Assert.Equal(JobStageStatus.Completed, fixture.Process.Status);
        Assert.Null(fixture.Entry.LastError);
        Assert.Single(new ProjectReviewApprover().Approve(fixture.Project, BuildVariants.Enhanced2X));
    }

    [Fact]
    public void FailedLegacyUpdateKeepsProcessCompletedAndPreservesLegacyState()
    {
        using var fixture = new StoreFixture();
        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessFailed(
            fixture.Project,
            fixture.Entry,
            "Synthetic current-asset update failure.",
            preserveCompletedReview: true);

        fixture.AssertLegacyCapabilityPreserved(expectError: true);
        Assert.Equal(JobStageStatus.Completed, fixture.Process.Status);
        Assert.Equal("Synthetic current-asset update failure.", fixture.Entry.LastError);
        Assert.Contains("Current review update failed", fixture.Process.Summary, StringComparison.Ordinal);
        Assert.Single(new ProjectReviewApprover().Approve(fixture.Project, BuildVariants.Enhanced2X));
        Assert.True(CurrentAssetReadiness.NeedsCurrentAssetUpdate(fixture.Entry));
    }

    [Fact]
    public void FailedLegacyUpdateStoresCurrentAssetUpdateError()
    {
        using var fixture = new StoreFixture();
        fixture.MarkCurrentAssetUpdateRunning();
        Assert.Null(fixture.Entry.CurrentAssetUpdateError);

        fixture.Store.MarkEntryProcessFailed(
            fixture.Project, fixture.Entry,
            "Worker crashed during 3x preparation.",
            preserveCompletedReview: true);

        Assert.Equal("Worker crashed during 3x preparation.", fixture.Entry.CurrentAssetUpdateError);
        Assert.True(CurrentAssetReadiness.HasCurrentAssetUpdateError(fixture.Entry));
        Assert.Equal(1, CurrentAssetReadiness.ProjectUpdateFailureCount(fixture.Project));
    }

    [Fact]
    public void SuccessfulRetryAfterFailureClearsCurrentAssetUpdateError()
    {
        using var fixture = new StoreFixture();
        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessFailed(
            fixture.Project, fixture.Entry,
            "First attempt failed.",
            preserveCompletedReview: true);
        Assert.NotNull(fixture.Entry.CurrentAssetUpdateError);

        fixture.MarkCurrentAssetUpdateRunning();
        Assert.Null(fixture.Entry.CurrentAssetUpdateError);

        fixture.Store.MarkEntryProcessCompleted(
            fixture.Project, fixture.Entry,
            fixture.Entry.ProcessReportPath!,
            Path.Combine(Path.GetDirectoryName(fixture.Entry.ProcessReportPath!)!, "review", "index.html"),
            "Retry succeeded.",
            preserveCompletedReview: true);

        Assert.Null(fixture.Entry.CurrentAssetUpdateError);
        Assert.False(CurrentAssetReadiness.HasCurrentAssetUpdateError(fixture.Entry));
        Assert.Equal(0, CurrentAssetReadiness.ProjectUpdateFailureCount(fixture.Project));
        fixture.AssertLegacyCapabilityPreserved(expectError: false);
    }

    [Fact]
    public void CancelledRetryAfterFailureClearsCurrentAssetUpdateError()
    {
        using var fixture = new StoreFixture();
        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessFailed(
            fixture.Project, fixture.Entry,
            "First attempt failed.",
            preserveCompletedReview: true);
        Assert.NotNull(fixture.Entry.CurrentAssetUpdateError);

        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessCancelled(fixture.Project, fixture.Entry, preserveCompletedReview: true);

        Assert.Null(fixture.Entry.CurrentAssetUpdateError);
        fixture.AssertLegacyCapabilityPreserved(expectError: false);
    }

    [Fact]
    public void RetryAfterFailureReplacesErrorOnSecondFailure()
    {
        using var fixture = new StoreFixture();
        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessFailed(
            fixture.Project, fixture.Entry,
            "First error.",
            preserveCompletedReview: true);
        Assert.Equal("First error.", fixture.Entry.CurrentAssetUpdateError);

        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessFailed(
            fixture.Project, fixture.Entry,
            "Second error.",
            preserveCompletedReview: true);

        Assert.Equal("Second error.", fixture.Entry.CurrentAssetUpdateError);
        Assert.Equal("Second error.", fixture.Entry.LastError);
    }

    [Fact]
    public void OrdinaryProcessFailureDoesNotSetCurrentAssetUpdateError()
    {
        using var fixture = new StoreFixture();
        var store = fixture.Store;
        var project = store.Create("Ordinary failure", fixture.Root);
        var dat = Path.Combine(fixture.Root, "game", "ROM", "1", "35.DAT");
        var entry = store.AddEntry(project, dat);
        var analysis = Path.Combine(entry.WorkspacePath, "artifacts", "analysis-report.json");
        File.WriteAllText(analysis, "{}");
        store.MarkEntryAnalysisRunning(project, entry);
        store.MarkEntryAnalysisCompleted(project, entry, analysis, "Ready.", true);
        store.MarkEntryProcessRunning(project, entry);

        store.MarkEntryProcessFailed(project, entry, "GPU out of memory.");

        Assert.Equal(JobStageStatus.Failed, entry.Stages.Single(s => s.Name == "Process").Status);
        Assert.Equal("GPU out of memory.", entry.LastError);
        Assert.Null(entry.CurrentAssetUpdateError);
        Assert.False(CurrentAssetReadiness.HasCurrentAssetUpdateError(entry));
    }

    [Fact]
    public void SaveReloadPreservesCurrentAssetUpdateError()
    {
        using var fixture = new StoreFixture();
        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessFailed(
            fixture.Project, fixture.Entry,
            "Persisted update error.",
            preserveCompletedReview: true);

        var reloaded = fixture.Store.LoadAll().Single(p => p.Id == fixture.Project.Id);
        var reloadedEntry = reloaded.Entries.Single();
        Assert.Equal("Persisted update error.", reloadedEntry.CurrentAssetUpdateError);
        Assert.True(CurrentAssetReadiness.HasCurrentAssetUpdateError(reloadedEntry));
    }

    [Fact]
    public async Task SourceMismatchViaCheckAllSourcesClearsCurrentAssetUpdateError()
    {
        using var fixture = new StoreFixture();
        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessFailed(
            fixture.Project, fixture.Entry,
            "Update failed before source changed.",
            preserveCompletedReview: true);
        Assert.NotNull(fixture.Entry.CurrentAssetUpdateError);

        File.WriteAllBytes(fixture.Entry.SourceDatPath, [9, 8, 7, 6, 5]);
        await fixture.Store.CheckAllSourcesAsync(fixture.Project);

        Assert.Null(fixture.Entry.CurrentAssetUpdateError);
        Assert.Equal(SourceFreshnessStatus.Changed, fixture.Entry.SourceFreshness);
        Assert.Equal(JobStageStatus.Blocked,
            fixture.Entry.Stages.Single(s => s.Name == "Analyze").Status);
    }

    [Fact]
    public void AnalysisCompletedClearsCurrentAssetUpdateError()
    {
        using var fixture = new StoreFixture();
        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessFailed(
            fixture.Project, fixture.Entry,
            "Update failed.",
            preserveCompletedReview: true);
        Assert.NotNull(fixture.Entry.CurrentAssetUpdateError);

        var analysis = Path.Combine(fixture.Entry.WorkspacePath, "artifacts", "analysis-report.json");
        fixture.Store.MarkEntryAnalysisRunning(fixture.Project, fixture.Entry);
        fixture.Store.MarkEntryAnalysisCompleted(fixture.Project, fixture.Entry, analysis, "Reanalyzed.", true);

        Assert.Null(fixture.Entry.CurrentAssetUpdateError);
    }

    [Fact]
    public void AnalysisFailedClearsCurrentAssetUpdateError()
    {
        using var fixture = new StoreFixture();
        fixture.MarkCurrentAssetUpdateRunning();
        fixture.Store.MarkEntryProcessFailed(
            fixture.Project, fixture.Entry,
            "Update failed.",
            preserveCompletedReview: true);
        Assert.NotNull(fixture.Entry.CurrentAssetUpdateError);

        fixture.Store.MarkEntryAnalysisRunning(fixture.Project, fixture.Entry);
        fixture.Store.MarkEntryAnalysisFailed(fixture.Project, fixture.Entry, "DAT is corrupt.");

        Assert.Null(fixture.Entry.CurrentAssetUpdateError);
        Assert.Equal("DAT is corrupt.", fixture.Entry.LastError);
    }

    [Fact]
    public void InstallFailureIsPreservedAfterMarkProjectInstallFailed()
    {
        using var fixture = new StoreFixture();
        fixture.Store.MarkProjectInstallFailed(fixture.Project, "Pivot write failed.");

        Assert.Equal("Pivot write failed.", fixture.Project.LastError);
        Assert.Equal("Pivot write failed.", fixture.Project.LastInstallError);

        var reloaded = fixture.Store.LoadAll().Single(p => p.Id == fixture.Project.Id);
        Assert.Equal("Pivot write failed.", reloaded.LastError);
        Assert.Equal("Pivot write failed.", reloaded.LastInstallError);
    }

    [Fact]
    public void BuildFailureIsPreservedOnEntry()
    {
        using var fixture = new StoreFixture();
        fixture.Store.MarkEntryBuildRunning(fixture.Project, fixture.Entry);
        fixture.Store.MarkEntryBuildFailed(fixture.Project, fixture.Entry, "Encoder timed out.");

        Assert.Equal(JobStageStatus.Failed,
            fixture.Entry.Stages.Single(s => s.Name == "Build").Status);
        Assert.Equal("Encoder timed out.", fixture.Entry.LastError);

        var reloaded = fixture.Store.LoadAll().Single(p => p.Id == fixture.Project.Id);
        var reloadedEntry = reloaded.Entries.Single();
        Assert.Equal("Encoder timed out.", reloadedEntry.LastError);
        Assert.Equal(JobStageStatus.Failed,
            reloadedEntry.Stages.Single(s => s.Name == "Build").Status);
    }

    [Fact]
    public void BuildFailureSetsLastBuildErrorWithoutAffectingLastInstallError()
    {
        using var fixture = new StoreFixture();
        fixture.Store.MarkProjectInstallFailed(fixture.Project, "Earlier install failure.");
        fixture.Store.MarkProjectBuildFailed(fixture.Project, "Combine step failed.");

        Assert.Equal("Combine step failed.", fixture.Project.LastBuildError);
        Assert.Equal("Earlier install failure.", fixture.Project.LastInstallError);

        var reloaded = fixture.Store.LoadAll().Single(p => p.Id == fixture.Project.Id);
        Assert.Equal("Combine step failed.", reloaded.LastBuildError);
        Assert.Equal("Earlier install failure.", reloaded.LastInstallError);
    }

    [Fact]
    public void InstallFailureSetsLastInstallErrorWithoutAffectingLastBuildError()
    {
        using var fixture = new StoreFixture();
        fixture.Store.MarkProjectBuildFailed(fixture.Project, "Earlier build failure.");
        fixture.Store.MarkProjectInstallFailed(fixture.Project, "Pivot locked.");

        Assert.Equal("Pivot locked.", fixture.Project.LastInstallError);
        Assert.Equal("Earlier build failure.", fixture.Project.LastBuildError);

        var reloaded = fixture.Store.LoadAll().Single(p => p.Id == fixture.Project.Id);
        Assert.Equal("Pivot locked.", reloaded.LastInstallError);
        Assert.Equal("Earlier build failure.", reloaded.LastBuildError);
    }

    [Fact]
    public void SuccessfulBuildClearsLastBuildErrorButNotLastInstallError()
    {
        using var fixture = new StoreFixture();
        fixture.Store.MarkProjectBuildFailed(fixture.Project, "First build failed.");
        fixture.Store.MarkProjectInstallFailed(fixture.Project, "Install also failed.");

        var combinedReport = Path.Combine(fixture.Project.WorkspacePath, "artifacts", "build", "project-build-report.json");
        var combinedPack = Path.Combine(fixture.Project.WorkspacePath, "artifacts", "build", "combined");
        Directory.CreateDirectory(combinedPack);
        File.WriteAllText(combinedReport, "{}");
        fixture.Store.MarkProjectBuildCompleted(fixture.Project, combinedReport, combinedPack, BuildVariants.Enhanced2X);

        Assert.Null(fixture.Project.LastBuildError);
        Assert.Equal("Install also failed.", fixture.Project.LastInstallError);
    }

    [Fact]
    public void EntryBuildRetryClearsSupersededProjectBuildErrorButNotInstallError()
    {
        using var fixture = new StoreFixture();
        fixture.Store.MarkProjectBuildFailed(fixture.Project, "Earlier combine failed.");
        fixture.Store.MarkProjectInstallFailed(fixture.Project, "Earlier install failed.");

        fixture.Store.MarkEntryBuildRunning(fixture.Project, fixture.Entry);
        fixture.Store.MarkEntryBuildFailed(fixture.Project, fixture.Entry, "Current DAT encode failed.");

        Assert.Null(fixture.Project.LastBuildError);
        Assert.Equal("Earlier install failed.", fixture.Project.LastInstallError);
        Assert.Equal("Current DAT encode failed.", fixture.Entry.LastError);
        Assert.Equal(JobStageStatus.Failed,
            fixture.Entry.Stages.Single(stage => stage.Name == "Build").Status);

        var reloaded = fixture.Store.LoadAll().Single(project => project.Id == fixture.Project.Id);
        Assert.Null(reloaded.LastBuildError);
        Assert.Equal("Earlier install failed.", reloaded.LastInstallError);
        Assert.Equal("Current DAT encode failed.", reloaded.Entries.Single().LastError);
    }

    [Fact]
    public void SuccessfulInstallClearsLastInstallErrorButNotLastBuildError()
    {
        using var fixture = new StoreFixture();
        fixture.Store.MarkProjectBuildFailed(fixture.Project, "Build error.");
        fixture.Store.MarkProjectInstallFailed(fixture.Project, "Install error.");

        var installReport = Path.Combine(fixture.Project.WorkspacePath, "artifacts", "install", "install-report.json");
        var installedPack = Path.Combine(fixture.Project.WorkspacePath, "artifacts", "install", "pack");
        Directory.CreateDirectory(Path.GetDirectoryName(installReport)!);
        Directory.CreateDirectory(installedPack);
        File.WriteAllText(installReport, "{}");
        fixture.Store.MarkProjectInstallCompleted(fixture.Project, new XipivotInstallResult
        {
            ReportPath = installReport,
            PivotIniPath = Path.Combine(fixture.Root, "pivot.ini"),
            OverlayName = "overlay-1",
            InstalledPackRoot = installedPack,
            CopiedFileCount = 1,
            Activated = true,
        });

        Assert.Null(fixture.Project.LastInstallError);
        Assert.Equal("Build error.", fixture.Project.LastBuildError);
    }

    private sealed class StoreFixture : IDisposable
    {
        public StoreFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), $"ffxi-store-current-assets-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, "FFXITextureLab.slnx"), "test");
            var gameRoot = Path.Combine(Root, "game");
            var dat = Path.Combine(gameRoot, "ROM", "1", "35.DAT");
            Directory.CreateDirectory(Path.GetDirectoryName(dat)!);
            File.WriteAllBytes(dat, [1, 2, 3, 4]);
            Store = new PackProjectStore(Root);
            Project = Store.Create("Legacy update", gameRoot);
            Entry = Store.AddEntry(Project, dat);

            var analysis = Path.Combine(Entry.WorkspacePath, "artifacts", "analysis-report.json");
            File.WriteAllText(analysis, "{}");
            Store.MarkEntryAnalysisRunning(Project, Entry);
            Store.MarkEntryAnalysisCompleted(Project, Entry, analysis, "Ready.", true);

            var processPath = Path.Combine(Entry.WorkspacePath, "artifacts", "process", "process-report.json");
            var reviewDir = Path.Combine(Path.GetDirectoryName(processPath)!, "review");
            Directory.CreateDirectory(reviewDir);
            var reviewPath = Path.Combine(reviewDir, "report.json");
            File.WriteAllText(Path.Combine(reviewDir, "index.html"), "review");
            File.WriteAllText(processPath, JsonSerializer.Serialize(new ProcessReport
            {
                Status = "completed",
                EligibleTextureCount = 1,
                CompletedTextureCount = 1,
                ReviewReport = reviewPath,
                Textures = [new ProcessTexture { BlockIndex = 4, TextureName = "wall" }],
            }));
            File.WriteAllText(reviewPath, JsonSerializer.Serialize(new ReviewReport
            {
                Textures = [new ReviewTexture { BlockIndex = 4, TextureName = "wall" }],
            }));
            Store.MarkEntryProcessRunning(Project, Entry);
            Store.MarkEntryProcessCompleted(Project, Entry, processPath, Path.Combine(reviewDir, "index.html"),
                "Prepared 1 texture.");

            var decisions = Path.Combine(Entry.WorkspacePath, "artifacts", "review-decisions.json");
            var approval = new ProjectReviewApprover().Approve(Project, BuildVariants.Enhanced2X).Single();
            Store.MarkProjectReviewCompleted(Project, [approval], BuildVariants.Enhanced2X);
            DecisionsJson = File.ReadAllText(approval.DecisionsPath);

            var entryBuild = Path.Combine(Entry.WorkspacePath, "artifacts", "build", "build-report.json");
            var entryPack = Path.Combine(Entry.WorkspacePath, "artifacts", "build", "pack");
            Directory.CreateDirectory(entryPack);
            File.WriteAllText(entryBuild, "{}");
            Store.MarkEntryBuildRunning(Project, Entry);
            Store.MarkEntryBuildCompleted(
                Project,
                Entry,
                entryBuild,
                entryPack,
                BuildVariants.Enhanced2X,
                "Built.");
            var combinedReport = Path.Combine(Project.WorkspacePath, "artifacts", "build", "project-build-report.json");
            var combinedPack = Path.Combine(Project.WorkspacePath, "artifacts", "build", "combined");
            Directory.CreateDirectory(combinedPack);
            File.WriteAllText(combinedReport, "{}");
            Store.MarkProjectBuildCompleted(Project, combinedReport, combinedPack, BuildVariants.Enhanced2X);

            Snapshot();
        }

        public string Root { get; }
        public PackProjectStore Store { get; }
        public PackProject Project { get; }
        public PackEntry Entry { get; }
        public string DecisionsJson { get; }
        public string? ApprovedVariant { get; private set; }
        public string? EntryBuildReportPath { get; private set; }
        public string? EntryBuiltPackRoot { get; private set; }
        public string? EntryBuiltVariant { get; private set; }
        public string? ProjectBuildReportPath { get; private set; }
        public string? ProjectBuiltPackRoot { get; private set; }
        public string? ProjectBuildVariant { get; private set; }
        public string? ReviewDecisionsPath { get; private set; }

        public JobStageState Process => Entry.Stages.Single(stage => stage.Name == "Process");
        public JobStageState Review => Entry.Stages.Single(stage => stage.Name == "Review");
        public JobStageState Build => Entry.Stages.Single(stage => stage.Name == "Build");

        public void MarkCurrentAssetUpdateRunning() =>
            Store.MarkEntryProcessRunning(Project, Entry, preserveCompletedReview: true);

        public void AssertLegacyCapabilityPreserved(bool expectError)
        {
            Assert.Equal(JobStageStatus.Completed, Review.Status);
            Assert.Equal(JobStageStatus.Completed, Build.Status);
            Assert.Equal(BuildVariants.Enhanced2X, Project.ApprovedVariant);
            Assert.Equal(ApprovedVariant, Project.ApprovedVariant);
            Assert.Equal(ReviewDecisionsPath, Entry.ReviewDecisionsPath);
            Assert.Equal(DecisionsJson, File.ReadAllText(Entry.ReviewDecisionsPath!));
            Assert.Equal(EntryBuildReportPath, Entry.BuildReportPath);
            Assert.Equal(EntryBuiltPackRoot, Entry.BuiltPackRoot);
            Assert.Equal(EntryBuiltVariant, Entry.BuiltVariant);
            Assert.Equal(ProjectBuildReportPath, Project.BuildReportPath);
            Assert.Equal(ProjectBuiltPackRoot, Project.BuiltPackRoot);
            Assert.Equal(ProjectBuildVariant, Project.BuildVariant);
            if (!expectError)
            {
                Assert.Null(Entry.LastError);
            }
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, true);
            }
        }

        private void Snapshot()
        {
            ApprovedVariant = Project.ApprovedVariant;
            ReviewDecisionsPath = Entry.ReviewDecisionsPath;
            EntryBuildReportPath = Entry.BuildReportPath;
            EntryBuiltPackRoot = Entry.BuiltPackRoot;
            EntryBuiltVariant = Entry.BuiltVariant;
            ProjectBuildReportPath = Project.BuildReportPath;
            ProjectBuiltPackRoot = Project.BuiltPackRoot;
            ProjectBuildVariant = Project.BuildVariant;
        }
    }
}
