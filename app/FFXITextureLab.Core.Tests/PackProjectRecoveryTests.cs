using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class PackProjectRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-project-recovery-{Guid.NewGuid():N}");

    [Fact]
    public void CorruptCurrentManifestLoadsLastKnownGoodBackupWithoutOverwritingEvidence()
    {
        var gameRoot = Path.Combine(_root, "game");
        Directory.CreateDirectory(gameRoot);
        var store = new PackProjectStore(_root);
        var project = store.Create("Original name", gameRoot);
        store.Rename(project, "Recovered name");
        store.Save(project);

        var manifest = Path.Combine(project.WorkspacePath, "project.json");
        var backup = Path.Combine(project.WorkspacePath, "project.previous.json");
        Assert.True(File.Exists(backup));
        File.WriteAllText(manifest, "{ corrupt current manifest");

        var recoveryStore = new PackProjectStore(_root);
        var recovered = Assert.Single(recoveryStore.LoadAll(includeArchived: true));

        Assert.Equal("Recovered name", recovered.Name);
        Assert.Contains(recoveryStore.LoadWarnings, warning =>
            warning.Contains("last known-good metadata backup", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("{ corrupt current manifest", File.ReadAllText(manifest));

        recoveryStore.Save(recovered);
        using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
        Assert.Equal("Recovered name", saved.RootElement.GetProperty("name").GetString());
        using var preservedBackup = System.Text.Json.JsonDocument.Parse(File.ReadAllText(backup));
        Assert.Equal("Recovered name", preservedBackup.RootElement.GetProperty("name").GetString());
        Assert.Equal(recovered.Id, preservedBackup.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public void CorruptCurrentAndBackupManifestsRemainSkippedAndVisible()
    {
        var gameRoot = Path.Combine(_root, "broken-game");
        Directory.CreateDirectory(gameRoot);
        var store = new PackProjectStore(_root);
        var project = store.Create("Broken project", gameRoot);
        store.Save(project);
        File.WriteAllText(Path.Combine(project.WorkspacePath, "project.json"), "{ broken");
        File.WriteAllText(Path.Combine(project.WorkspacePath, "project.previous.json"), "{ also broken");

        var recoveryStore = new PackProjectStore(_root);

        Assert.Empty(recoveryStore.LoadAll(includeArchived: true));
        Assert.Contains(recoveryStore.LoadWarnings, warning =>
            warning.Contains("Skipped unreadable project", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NestedGeneratedProjectManifestIsNotDiscoveredAsAProject()
    {
        var gameRoot = Path.Combine(_root, "nested-game");
        Directory.CreateDirectory(gameRoot);
        var store = new PackProjectStore(_root);
        var project = store.Create("Real project", gameRoot);
        var nested = Path.Combine(project.WorkspacePath, "artifacts", "portable-copy", "project.json");
        Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
        File.Copy(Path.Combine(project.WorkspacePath, "project.json"), nested);

        var loaded = store.LoadAll(includeArchived: true);

        Assert.Single(loaded);
        Assert.Equal(project.Id, loaded[0].Id);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void LoadingAutomaticallyReturnsInterruptedAnalysisToReady()
    {
        var gameRoot = Path.Combine(_root, "recovery-game");
        var dat = Path.Combine(gameRoot, "ROM", "1", "34.DAT");
        Directory.CreateDirectory(Path.GetDirectoryName(dat)!);
        File.WriteAllBytes(dat, [1, 2, 3, 4]);
        var store = new PackProjectStore(_root);
        var project = store.Create("Interrupted scan", gameRoot);
        var entry = store.AddEntry(project, dat);
        store.MarkEntryAnalysisRunning(project, entry);

        var recovered = new PackProjectStore(_root).LoadAll().Single(item => item.Id == project.Id);
        var recoveredEntry = Assert.Single(recovered.Entries);

        Assert.Equal(JobStageStatus.Ready, recoveredEntry.Stages.Single(stage => stage.Name == "Analyze").Status);
        Assert.Equal("Analyze", recoveredEntry.CurrentStage);
        Assert.Contains("ready to retry", recoveredEntry.Stages.Single(stage => stage.Name == "Analyze").Summary);
        var persisted = new PackProjectStore(_root).LoadAll().Single(item => item.Id == project.Id);
        Assert.Equal(JobStageStatus.Ready, persisted.Entries[0].Stages.Single(stage => stage.Name == "Analyze").Status);
    }

    [Fact]
    public void NewerEntryCheckpointSurvivesAForcedCloseBeforeTheProjectCheckpoint()
    {
        var gameRoot = Path.Combine(_root, "checkpoint-game");
        var dat = Path.Combine(gameRoot, "ROM", "1", "34.DAT");
        Directory.CreateDirectory(Path.GetDirectoryName(dat)!);
        File.WriteAllBytes(dat, [1, 2, 3, 4]);
        var store = new PackProjectStore(_root);
        var project = store.Create("Checkpoint recovery", gameRoot);
        var entry = store.AddEntry(project, dat);
        _ = store.BeginEntryCheckpointBatch(project); // Deliberately not disposed: simulate process loss.
        store.MarkEntryAnalysisRunning(project, entry);
        var report = Path.Combine(entry.WorkspacePath, "artifacts", "analysis-report.json");
        File.WriteAllText(report, "{}");
        store.MarkEntryAnalysisCompleted(project, entry, report, "Checkpointed scan complete.", true);

        var recovered = new PackProjectStore(_root).LoadAll().Single(item => item.Id == project.Id);
        var recoveredEntry = Assert.Single(recovered.Entries);

        Assert.Equal(JobStageStatus.Completed, recoveredEntry.Stages.Single(stage => stage.Name == "Analyze").Status);
        Assert.Equal(report, recoveredEntry.AnalysisReportPath);
        Assert.Equal("Process", recoveredEntry.CurrentStage);
        Assert.False(File.Exists(Path.Combine(project.WorkspacePath, "logs", "entry-checkpoint-batch.json")));
    }

    [Fact]
    public void CleanBatchCompletionWritesTheProjectOnceAndRemovesTheRecoveryMarker()
    {
        var gameRoot = Path.Combine(_root, "clean-batch-game");
        var dat = Path.Combine(gameRoot, "ROM", "1", "34.DAT");
        Directory.CreateDirectory(Path.GetDirectoryName(dat)!);
        File.WriteAllBytes(dat, [1, 2, 3, 4]);
        var store = new PackProjectStore(_root);
        var project = store.Create("Clean checkpoint", gameRoot);
        var entry = store.AddEntry(project, dat);
        var marker = Path.Combine(project.WorkspacePath, "logs", "entry-checkpoint-batch.json");

        using (store.BeginEntryCheckpointBatch(project))
        {
            store.MarkEntryAnalysisRunning(project, entry);
            Assert.True(File.Exists(marker));
        }

        Assert.False(File.Exists(marker));
        var loaded = new PackProjectStore(_root).LoadAll().Single(item => item.Id == project.Id);
        Assert.Equal(JobStageStatus.Ready, loaded.Entries[0].Stages.Single(stage => stage.Name == "Analyze").Status);
    }
}
