using System.Security.Cryptography;
using System.Text.Json;
using FFXITextureLab.Core;
using FFXITextureLab.SmokeTests;

var testRoot = Path.Combine(Path.GetTempPath(), $"ffxi-texture-lab-{Guid.NewGuid():N}");
try
{
    Directory.CreateDirectory(testRoot);
    File.WriteAllText(Path.Combine(testRoot, "FFXITextureLab.slnx"), "test");
    File.WriteAllText(Path.Combine(testRoot, "pyproject.toml"), "test");
    var gameRoot = Path.Combine(testRoot, "game");
    var datDirectory = Path.Combine(gameRoot, "ROM", "1");
    Directory.CreateDirectory(datDirectory);
    var sourceDat = Path.Combine(datDirectory, "35.DAT");
    var sourceBytes = Enumerable.Range(0, 1024).Select(index => (byte)(index % 251)).ToArray();
    File.WriteAllBytes(sourceDat, sourceBytes);

    var unknownDat = Path.Combine(datDirectory, "36.DAT");
    File.WriteAllBytes(unknownDat, [1, 2, 3, 4]);
    var blockedDat = Path.Combine(datDirectory, "37.DAT");
    File.WriteAllBytes(blockedDat, [9, 8, 7]);
    CatalogSmokeTests.Run(
        testRoot,
        gameRoot,
        datDirectory,
        sourceDat,
        sourceBytes,
        unknownDat,
        blockedDat);
    var store = new JobStore(testRoot);
    var job = store.Create("Bastok Test", sourceDat, gameRoot);
    Assert(File.Exists(Path.Combine(job.WorkspacePath, "job.json")), "Job manifest was not saved");
    Assert(Directory.Exists(Path.Combine(job.WorkspacePath, "artifacts")), "Artifacts folder missing");
    Assert(Directory.Exists(Path.Combine(job.WorkspacePath, "logs")), "Logs folder missing");
    Assert(job.SourceRelativePath == "ROM/1/35.DAT", "Source relative path is wrong");
    Assert(job.SourceSha256 == Convert.ToHexString(SHA256.HashData(sourceBytes)).ToLowerInvariant(), "Source hash is wrong");
    Assert(File.ReadAllBytes(sourceDat).SequenceEqual(sourceBytes), "Source DAT was modified");

    var loaded = store.LoadAll();
    Assert(loaded.Count == 1 && loaded[0].Id == job.Id, "Saved job did not reload");
    Assert(loaded[0].Stages.Single(stage => stage.Name == "Setup").Status == JobStageStatus.Completed,
        "Setup stage should be completed");
    Assert(loaded[0].Stages.Single(stage => stage.Name == "Analyze").Status == JobStageStatus.Ready,
        "Analyze stage should be ready");

    store.MarkAnalysisRunning(job);
    Assert(job.Stages.Single(stage => stage.Name == "Analyze").Status == JobStageStatus.Running,
        "Analyze stage should be running");
    var reportPath = Path.Combine(job.WorkspacePath, "artifacts", "analysis-report.json");
    File.WriteAllText(reportPath, "{}");
    store.MarkAnalysisCompleted(job, reportPath, "One texture is ready.", true);
    Assert(job.Stages.Single(stage => stage.Name == "Analyze").Status == JobStageStatus.Completed,
        "Analyze stage should be completed");
    Assert(job.Stages.Single(stage => stage.Name == "Process").Status == JobStageStatus.Ready,
        "Process stage should be ready after successful analysis");
    Assert(job.CurrentStage == "Process" && job.AnalysisReportPath == reportPath,
        "Successful analysis state was not recorded");
    var reloadedAfterAnalysis = store.LoadAll().Single();
    Assert(reloadedAfterAnalysis.CurrentStage == "Process",
        "Completed analysis did not survive reload");

    store.MarkProcessRunning(job);
    Assert(job.Stages.Single(stage => stage.Name == "Process").Status == JobStageStatus.Running,
        "Process stage should be running");
    store.MarkProcessCancelled(job);
    Assert(job.Stages.Single(stage => stage.Name == "Process").Status == JobStageStatus.Ready,
        "Cancelled processing should remain resumable");
    store.MarkProcessRunning(job);
    var processReportPath = Path.Combine(job.WorkspacePath, "artifacts", "process-report.json");
    var galleryPath = Path.Combine(job.WorkspacePath, "artifacts", "review", "index.html");
    File.WriteAllText(processReportPath, "{}");
    Directory.CreateDirectory(Path.GetDirectoryName(galleryPath)!);
    File.WriteAllText(galleryPath, "test");
    store.MarkProcessCompleted(job, processReportPath, galleryPath, "One texture prepared.");
    Assert(job.Stages.Single(stage => stage.Name == "Process").Status == JobStageStatus.Completed,
        "Process stage should be completed");
    Assert(job.Stages.Single(stage => stage.Name == "Review").Status == JobStageStatus.Ready,
        "Review stage should be ready after processing");
    Assert(job.CurrentStage == "Review" && job.ReviewGalleryPath == galleryPath,
        "Successful process state was not recorded");

    var decisionsPath = Path.Combine(job.WorkspacePath, "artifacts", "review-decisions.json");
    File.WriteAllText(decisionsPath, "{}");
    store.MarkReviewCompleted(job, decisionsPath, 1, 0);
    Assert(job.Stages.Single(stage => stage.Name == "Build").Status == JobStageStatus.Ready,
        "Build stage should be ready after review");
    Assert(job.CurrentStage == "Build" && job.ReviewDecisionsPath == decisionsPath,
        "Review choices were not recorded");

    store.MarkBuildRunning(job);
    Assert(job.Stages.Single(stage => stage.Name == "Build").Status == JobStageStatus.Running,
        "Build stage should be running");
    store.MarkBuildCancelled(job);
    Assert(job.Stages.Single(stage => stage.Name == "Build").Status == JobStageStatus.Ready,
        "Cancelled build should return to ready");
    store.MarkBuildRunning(job);
    var buildReportPath = Path.Combine(job.WorkspacePath, "artifacts", "build", "build-report.json");
    var packRoot = Path.Combine(job.WorkspacePath, "artifacts", "build", "xipivot", "test-pack");
    Directory.CreateDirectory(Path.GetDirectoryName(buildReportPath)!);
    var packDat = Path.Combine(packRoot, "ROM", "1", "35.DAT");
    Directory.CreateDirectory(Path.GetDirectoryName(packDat)!);
    File.WriteAllBytes(packDat, [5, 4, 3, 2, 1]);
    File.WriteAllText(buildReportPath, "{}");
    store.MarkBuildCompleted(job, buildReportPath, packRoot, BuildVariants.Enhanced2X, "Validated.");
    Assert(job.Stages.Single(stage => stage.Name == "Build").Status == JobStageStatus.Completed,
        "Build stage should be completed");
    Assert(job.Stages.Single(stage => stage.Name == "Install").Status == JobStageStatus.Ready,
        "Install should be ready after a validated build");
    Assert(job.CurrentStage == "Install" && job.BuiltPackRoot == packRoot,
        "Validated build state was not recorded");

    var overlayRoot = Path.Combine(gameRoot, "overlays");
    var pivotDirectory = Path.Combine(gameRoot, "config", "pivot");
    Directory.CreateDirectory(overlayRoot);
    Directory.CreateDirectory(pivotDirectory);
    var pivotIni = Path.Combine(pivotDirectory, "pivot.ini");
    var originalPivot = $"[settings]{Environment.NewLine}root_path={overlayRoot}{Environment.NewLine}" +
        $"[overlays]{Environment.NewLine}0=promathiaoverrides{Environment.NewLine}" +
        $"1=ffxi-upscaler-colorpop-2x{Environment.NewLine}";
    File.WriteAllText(pivotIni, originalPivot);
    var buildReport = new BuildReport
    {
        Status = "completed",
        Variant = BuildVariants.Enhanced2X,
        Scale = 2,
        Treatment = "Protected color pop",
        IncludedTextureCount = 1,
        PackRoot = packRoot,
        OutputDat = packDat,
        OutputBytes = new FileInfo(packDat).Length,
        OutputSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(packDat))).ToLowerInvariant(),
        ValidationPassed = true,
    };
    var installer = new XipivotInstaller();
    var inactiveInstall = installer.Install(job, buildReport, activate: false);
    Assert(File.ReadAllBytes(Path.Combine(inactiveInstall.InstalledPackRoot, "ROM", "1", "35.DAT"))
        .SequenceEqual(new byte[] { 5, 4, 3, 2, 1 }), "Inactive install did not copy the validated DAT");
    Assert(File.ReadAllText(pivotIni) == originalPivot, "Inactive install changed pivot.ini");
    var obsoleteInstalledDat = Path.Combine(inactiveInstall.InstalledPackRoot, "ROM", "1", "obsolete.DAT");
    File.WriteAllBytes(obsoleteInstalledDat, [9, 9, 9]);

    var activeInstall = installer.Install(job, buildReport, activate: true);
    var activePivot = File.ReadAllText(pivotIni);
    Assert(activePivot.Contains("promathiaoverrides", StringComparison.Ordinal),
        "Activation removed a non-project overlay");
    Assert(!activePivot.Contains("ffxi-upscaler-colorpop-2x", StringComparison.OrdinalIgnoreCase),
        "Activation left an older project variant active");
    Assert(activePivot.Contains(activeInstall.OverlayName, StringComparison.OrdinalIgnoreCase),
        "Activation did not add the installed overlay");
    Assert(activeInstall.PivotBackup is not null && File.Exists(activeInstall.PivotBackup),
        "Activation did not back up pivot.ini");
    Assert(!File.Exists(obsoleteInstalledDat),
        "A replacement install retained an obsolete DAT from the earlier pack");
    Assert(XipivotInstaller.ReadActiveOverlayNames(gameRoot).Contains(activeInstall.OverlayName),
        "The live active-overlay reader did not reflect pivot.ini");
    store.MarkInstallCompleted(job, activeInstall);
    Assert(job.Stages.Single(stage => stage.Name == "Install").Status == JobStageStatus.Completed &&
        job.InstalledActive, "Completed active installation state was not recorded");

    var projectStore = new PackProjectStore(testRoot);
    var migratedProjects = projectStore.LoadAll();
    Assert(migratedProjects.Count == 1, "The legacy job was not migrated exactly once");
    var migrated = migratedProjects.Single();
    Assert(migrated.Id == job.Id && migrated.Entries.Count == 1,
        "The migrated project did not preserve the legacy job identity");
    var migratedEntry = migrated.Entries.Single();
    Assert(migratedEntry.WorkspacePath == job.WorkspacePath &&
        migratedEntry.ReviewDecisionsPath == job.ReviewDecisionsPath &&
        migratedEntry.BuildReportPath == job.BuildReportPath,
        "Migration did not preserve legacy artifacts and review/build records");
    Assert(migrated.InstalledOverlayName == job.InstalledOverlayName && migrated.InstalledActive,
        "Migration did not preserve legacy install state");
    Assert(projectStore.LoadAll().Count == 1, "Legacy migration ran more than once");

    var packProject = projectStore.Create("Multi Test", gameRoot);
    Assert(File.Exists(Path.Combine(packProject.WorkspacePath, "project.json")),
        "Pack project manifest was not saved");
    Assert(packProject.Id.Length <= 50, "New project IDs do not preserve the compact Windows path budget");
    projectStore.Rename(packProject, "Multi City Test");
    Assert(packProject.Name == "Multi City Test" &&
        projectStore.LoadAll(includeArchived: true).Single(project => project.Id == packProject.Id).Name == "Multi City Test",
        "Project rename did not persist");
    projectStore.SetArchived(packProject, true);
    Assert(projectStore.LoadAll().All(project => project.Id != packProject.Id) &&
        projectStore.LoadAll(includeArchived: true).Any(project => project.Id == packProject.Id),
        "Archived project visibility is incorrect");
    projectStore.SetArchived(packProject, false);
    Assert(projectStore.LoadAll().Any(project => project.Id == packProject.Id),
        "Restored project did not return to the active list");
    var lateLegacyJob = store.Create("Late Legacy", sourceDat, gameRoot);
    var storeAfterLateLegacy = new PackProjectStore(testRoot);
    Assert(storeAfterLateLegacy.LoadAll(includeArchived: true).Any(project => project.Id == lateLegacyJob.Id),
        "A legacy job copied after projects already existed was not migrated");
    var packEntry = projectStore.AddEntry(packProject, sourceDat);
    Assert(packEntry.SourceRelativePath == "ROM/1/35.DAT" &&
        Directory.Exists(Path.Combine(packEntry.WorkspacePath, "artifacts")),
        "Pack entry was not created with its independent workspace");
    Assert(packEntry.EntryId.Length <= 17, "New DAT entry IDs do not preserve the compact Windows path budget");
    Assert(File.Exists(Path.Combine(packEntry.WorkspacePath, "job.json")),
        "Pack entry worker adapter was not saved");
    var duplicateRejected = false;
    try
    {
        projectStore.AddEntry(packProject, sourceDat);
    }
    catch (InvalidOperationException error)
    {
        duplicateRejected = error.Message.Contains("ROM/1/35.DAT", StringComparison.OrdinalIgnoreCase);
    }
    Assert(duplicateRejected, "A duplicate ROM-relative path was accepted into a pack project");

    var changingEntry = projectStore.AddEntry(packProject, unknownDat);
    File.AppendAllText(unknownDat, "changed-again");
    var sourceChecks = await projectStore.CheckAllSourcesAsync(packProject);
    Assert(sourceChecks[packEntry.EntryId].Status == SourceFreshnessStatus.Current,
        "An unchanged pack source was reported stale");
    Assert(sourceChecks[changingEntry.EntryId].Status == SourceFreshnessStatus.Changed &&
        changingEntry.SourceFreshnessSummary.Contains("re-analyze", StringComparison.OrdinalIgnoreCase),
        "A changed pack source was not flagged before processing");

    var retainedArtifact = Path.Combine(changingEntry.WorkspacePath, "artifacts", "retained.txt");
    File.WriteAllText(retainedArtifact, "keep");
    projectStore.RemoveEntry(packProject, changingEntry.EntryId);
    Assert(packProject.Entries.Count == 1 && File.Exists(retainedArtifact),
        "Removing an entry deleted its workspace artifacts");

    var secondDat = Path.Combine(datDirectory, "38.DAT");
    File.WriteAllBytes(secondDat, [7, 7, 7, 7]);
    var secondEntry = projectStore.AddEntry(packProject, secondDat);
    var builtEntries = 0;
    var partialPackRejected = false;
    foreach (var entry in packProject.Entries)
    {
        var entryDecisions = Path.Combine(entry.WorkspacePath, "artifacts", "review-decisions.json");
        File.WriteAllText(entryDecisions, "{}");
        projectStore.MarkEntryReviewCompleted(packProject, entry, entryDecisions, 1, 0);
        var entryBuildRoot = Path.Combine(entry.WorkspacePath, "artifacts", "build", "test");
        var entryPackRoot = Path.Combine(entryBuildRoot, "xipivot", "entry-pack");
        var entryOutput = Path.Combine(
            entryPackRoot,
            entry.SourceRelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(entryOutput)!);
        File.WriteAllBytes(entryOutput, entry.EntryId == packEntry.EntryId ? [1, 3, 5] : [2, 4, 6]);
        var entryBuildReportPath = Path.Combine(entryBuildRoot, "build-report.json");
        File.WriteAllText(entryBuildReportPath, JsonSerializer.Serialize(new BuildReport
        {
            Status = "completed",
            Variant = entry.EntryId == packEntry.EntryId ? BuildVariants.Enhanced2X : BuildVariants.Standard4X,
            PackRoot = entryPackRoot,
            OutputDat = entryOutput,
            OutputBytes = new FileInfo(entryOutput).Length,
            OutputSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entryOutput))).ToLowerInvariant(),
            FallbackTextureCount = entry.EntryId == packEntry.EntryId ? 1 : 0,
            ValidationPassed = true,
        }));
        projectStore.MarkEntryBuildCompleted(
            packProject,
            entry,
            entryBuildReportPath,
            entryPackRoot,
            entry.EntryId == packEntry.EntryId ? BuildVariants.Enhanced2X : BuildVariants.Standard4X,
            "Validated.");
        builtEntries++;
        if (builtEntries == 1)
        {
            try
            {
                new ProjectPackBuilder().Build(packProject);
            }
            catch (InvalidOperationException error)
            {
                partialPackRejected = error.Message.Contains("unfinished", StringComparison.OrdinalIgnoreCase);
            }
        }
    }
    Assert(partialPackRejected,
        "A partial project was presented as a complete combined pack");
    var combined = new ProjectPackBuilder().Build(packProject);
    projectStore.MarkProjectBuildCompleted(
        packProject,
        combined.ReportPath,
        combined.PackRoot,
        combined.VariantSummary);
    Assert(combined.ValidationPassed && combined.EntryCount == 2 && combined.VariantSummary == "mixed" &&
        combined.FallbackTextureCount == 1,
        "Project build did not aggregate independently selected entry variants");
    Assert(File.Exists(Path.Combine(combined.PackRoot, "ROM", "1", "35.DAT")) &&
        File.Exists(Path.Combine(combined.PackRoot, "ROM", "1", "38.DAT")),
        "Combined project build did not preserve both ROM-relative paths");
    var stalePartialReport = new ProjectBuildReport
    {
        ValidationPassed = true,
        EntryCount = 1,
        PackRoot = combined.PackRoot,
        VariantSummary = combined.VariantSummary,
        Fingerprint = combined.Fingerprint,
        Entries = [combined.Entries[0]],
    };
    Assert(!ProjectBuildIntegrity.TryValidateOutputMetadata(packProject, stalePartialReport),
        "A stale partial build was not safely treated as unavailable by the UI validation boundary");
    var partialInstallRejected = false;
    try
    {
        installer.Install(packProject, stalePartialReport, activate: false);
    }
    catch (InvalidDataException error)
    {
        partialInstallRejected = error.Message.Contains("every project DAT", StringComparison.OrdinalIgnoreCase);
    }
    Assert(partialInstallRejected, "The installer accepted a partial project build report");
    var pivotBeforeProjectInstall = File.ReadAllText(pivotIni);
    var projectInstall = installer.Install(packProject, combined, activate: false);
    Assert(projectInstall.CopiedFileCount == 2 && File.ReadAllText(pivotIni) == pivotBeforeProjectInstall,
        "Inactive project installation did not preserve pivot.ini or copy all DATs");
    Assert(projectInstall.OverlayName.StartsWith("texturelab-multi-city-test-", StringComparison.Ordinal) &&
        projectInstall.OverlayName.Length <= 48,
        "Project installation did not use the concise stable overlay name");
    projectStore.MarkProjectInstallCompleted(packProject, projectInstall);
    var installedCombinedDat = Path.Combine(
        projectInstall.InstalledPackRoot,
        combined.Entries[0].SourceRelativePath.Replace('/', Path.DirectorySeparatorChar));
    var installedCombinedHash = FileHash.Sha256(installedCombinedDat);
    var tamperedCombinedDat = combined.Entries[0].CombinedOutputDat;
    var validatedCombinedBytes = File.ReadAllBytes(tamperedCombinedDat);
    File.AppendAllText(tamperedCombinedDat, "tampered");
    var tamperedBuildRejected = false;
    try
    {
        installer.Install(packProject, combined, activate: false);
    }
    catch (InvalidDataException error)
    {
        tamperedBuildRejected = error.Message.Contains("changed", StringComparison.OrdinalIgnoreCase) ||
            error.Message.Contains("size", StringComparison.OrdinalIgnoreCase);
    }
    Assert(tamperedBuildRejected && FileHash.Sha256(installedCombinedDat) == installedCombinedHash,
        "A post-validation build change reached or altered the installed overlay");
    File.WriteAllBytes(tamperedCombinedDat, validatedCombinedBytes);

    File.AppendAllText(secondDat, "patched");
    var changedOriginalRejected = false;
    try
    {
        installer.Install(packProject, combined, activate: false);
    }
    catch (InvalidDataException error)
    {
        changedOriginalRejected = error.Message.Contains("original game DAT changed", StringComparison.OrdinalIgnoreCase);
    }
    Assert(changedOriginalRejected,
        "A combined build remained installable after an original game DAT changed");
    await projectStore.CheckAllSourcesAsync(packProject);
    Assert(packProject.BuildReportPath is null && packProject.ApprovedVariant is null &&
        secondEntry.Stages.Single(stage => stage.Name == "Analyze").Status == JobStageStatus.Blocked,
        "A changed source did not invalidate approval and build state");

    var approvalProject = projectStore.Create("Review Approval", gameRoot);
    var approvalDats = new[]
    {
        Path.Combine(datDirectory, "39.DAT"),
        Path.Combine(datDirectory, "40.DAT"),
    };
    File.WriteAllBytes(approvalDats[0], [3, 9, 3, 9]);
    File.WriteAllBytes(approvalDats[1], [4, 0, 4, 0]);
    var approvalEntries = approvalDats.Select(path => projectStore.AddEntry(approvalProject, path)).ToArray();
    foreach (var entry in approvalEntries)
    {
        projectStore.MarkEntryAnalysisRunning(approvalProject, entry);
        var entryAnalysis = Path.Combine(entry.WorkspacePath, "artifacts", "analysis-report.json");
        File.WriteAllText(entryAnalysis, "{}");
        projectStore.MarkEntryAnalysisCompleted(approvalProject, entry, entryAnalysis, "Ready.", true);
        projectStore.MarkEntryProcessRunning(approvalProject, entry);
        var entryProcess = Path.Combine(entry.WorkspacePath, "artifacts", "process", "process-report.json");
        var entryReviewDirectory = Path.Combine(Path.GetDirectoryName(entryProcess)!, "review");
        Directory.CreateDirectory(entryReviewDirectory);
        File.WriteAllText(entryProcess, "{}");
        File.WriteAllText(Path.Combine(entryReviewDirectory, "index.html"), "review");
        File.WriteAllText(Path.Combine(entryReviewDirectory, "report.json"), JsonSerializer.Serialize(new
        {
            color_pop_amount = 0.6,
            textures = new[]
            {
                new { block_index = 4, texture_name = "wall" },
                new { block_index = 5, texture_name = "floor" },
            },
        }));
        projectStore.MarkEntryProcessCompleted(
            approvalProject,
            entry,
            entryProcess,
            Path.Combine(entryReviewDirectory, "index.html"),
            "Two textures prepared.");
    }
    var preservedDecisions = Path.Combine(
        approvalEntries[0].WorkspacePath,
        "artifacts",
        "review-decisions.json");
    var decisionStore = new ReviewDecisionStore();
    var savedChoice = decisionStore.SetIncluded(
        Path.Combine(Path.GetDirectoryName(approvalEntries[0].ProcessReportPath!)!, "review", "report.json"),
        preservedDecisions,
        4,
        false);
    Assert(savedChoice.IncludedCount == 1 && savedChoice.ExcludedCount == 1,
        "Keeping one reviewed texture original did not save a complete DAT decision set");
    var validDecisionsJson = File.ReadAllText(preservedDecisions);
    File.WriteAllText(preservedDecisions, "{ definitely-not-json");
    var corruptDecisionsRejected = false;
    try
    {
        decisionStore.EnsureComplete(
            Path.Combine(Path.GetDirectoryName(approvalEntries[0].ProcessReportPath!)!, "review", "report.json"),
            preservedDecisions);
    }
    catch (InvalidDataException)
    {
        corruptDecisionsRejected = true;
    }
    Assert(corruptDecisionsRejected && File.ReadAllText(preservedDecisions) == "{ definitely-not-json",
        "Unreadable review decisions were silently replaced with all textures included");
    File.WriteAllText(preservedDecisions, validDecisionsJson);
    var reviewApprover = new ProjectReviewApprover();
    var approvals = reviewApprover.Approve(approvalProject, BuildVariants.Enhanced2X);
    projectStore.MarkProjectReviewCompleted(approvalProject, approvals, BuildVariants.Enhanced2X);
    Assert(approvalProject.ApprovedVariant == BuildVariants.Enhanced2X &&
        approvalProject.Entries.All(entry =>
            entry.RequestedVariant == BuildVariants.Enhanced2X &&
            entry.Stages.Single(stage => stage.Name == "Review").Status == JobStageStatus.Completed),
        "One project approval did not advance every enhanced DAT with the chosen appearance");
    Assert(approvals.Single(approval => approval.EntryId == approvalEntries[0].EntryId).ExcludedCount == 1,
        "Project approval did not preserve a prior individual texture exclusion");
    var reloadedApproval = projectStore.LoadAll(includeArchived: true)
        .Single(project => project.Id == approvalProject.Id);
    Assert(reloadedApproval.ApprovedVariant == BuildVariants.Enhanced2X && reloadedApproval.ApprovedAtUtc is not null,
        "Project-wide Review approval did not survive reload");
    var legacyUpdateScope = CurrentAssetReadiness.ProjectProcessScope(approvalProject);
    Assert(legacyUpdateScope.Count == approvalProject.Entries.Count &&
            CurrentAssetReadiness.ProjectProcessActionLabel(approvalProject).Contains("2 DATs", StringComparison.Ordinal) &&
            CurrentAssetReadiness.ProjectProcessActionLabel(approvalProject).Contains("Finished work will be reused", StringComparison.Ordinal),
        "Completed legacy project DATs without 3x assets were not offered as one project-wide update");
    var rejectedThreeX = false;
    var approvalBeforeRejectedThreeX = approvalProject.ApprovedVariant;
    var decisionsBeforeRejectedThreeX = File.ReadAllText(preservedDecisions);
    try
    {
        reviewApprover.Approve(approvalProject, BuildVariants.Enhanced3X);
    }
    catch (InvalidOperationException error)
    {
        rejectedThreeX = error.Message.Contains("project-wide Enhance action", StringComparison.Ordinal) &&
            error.Message.Contains("2 project DATs", StringComparison.Ordinal);
    }
    Assert(rejectedThreeX && approvalProject.ApprovedVariant == approvalBeforeRejectedThreeX &&
            File.ReadAllText(preservedDecisions) == decisionsBeforeRejectedThreeX,
        "3x approval did not fail closed before persisting Review or variant changes");
    foreach (var entry in approvalProject.Entries)
    {
        ThreeXSmokeFixtures.WriteCurrentAssets(entry, [4, 5], ["wall", "floor"]);
    }
    var threeXApprovals = reviewApprover.Approve(approvalProject, BuildVariants.Enhanced3X);
    projectStore.MarkProjectReviewCompleted(approvalProject, threeXApprovals, BuildVariants.Enhanced3X);
    Assert(approvalProject.ApprovedVariant == BuildVariants.Enhanced3X &&
            approvalProject.Entries.All(entry => entry.RequestedVariant == BuildVariants.Enhanced3X),
        "Re-approving as Enhanced color 3x did not replace the previous appearance");
    var reloadedThreeX = projectStore.LoadAll(includeArchived: true)
        .Single(project => project.Id == approvalProject.Id);
    Assert(reloadedThreeX.ApprovedVariant == BuildVariants.Enhanced3X &&
            reloadedThreeX.Entries.All(entry => entry.RequestedVariant == BuildVariants.Enhanced3X),
        "Enhanced color 3x project approval did not survive reload");
    PortableProjectSmokeTests.Run(testRoot, gameRoot, datDirectory, projectStore);

    var outsideDat = Path.Combine(testRoot, "outside.DAT");
    File.WriteAllBytes(outsideDat, [1, 2, 3]);
    var rejected = false;
    try
    {
        store.Create("Unsafe", outsideDat, gameRoot);
    }
    catch (ArgumentException)
    {
        rejected = true;
    }
    Assert(rejected, "A DAT outside the game root was accepted");

    Console.WriteLine("FFXI Texture Foundry core smoke tests passed.");
}
finally
{
    if (Directory.Exists(testRoot))
    {
        Directory.Delete(testRoot, true);
    }
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}
