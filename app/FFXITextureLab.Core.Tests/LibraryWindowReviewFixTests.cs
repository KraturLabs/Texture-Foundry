using Xunit;

namespace FFXITextureLab.Core.Tests;

/// <summary>Window behaviour the Core tests can't run, pinned in the source text.</summary>
public sealed class LibraryWindowReviewFixTests
{
    private static string Source(string file)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FFXITextureLab.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory!.FullName, "app", "FFXITextureLab", file)).Replace("\r\n", "\n");
    }

    /// <summary>A method's text, from its signature to the closing brace at member level.</summary>
    private static string Method(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} is missing");
        return source[start..source.IndexOf("\n    }\n", start, StringComparison.Ordinal)];
    }

    private static string Window(string signature) => Method(Source("LibraryWindow.xaml.cs"), signature);

    [Fact]
    public void UnreadableLauncherAsksBeforeItIsForgotten()
    {
        var detach = Window("private async Task<int?> DetachLaunchersAsync(");
        Assert.Contains("when (error.CanForget)", detach);
        Assert.True(detach.IndexOf("FoundryMessageWindow.Confirm", StringComparison.Ordinal) <
                    detach.IndexOf("Detach(forgetUnavailable: true)", StringComparison.Ordinal));
        Assert.Contains("skipOtherFoundry: resetting", detach);
        // Every change that takes links out goes through it.
        Assert.Equal(1, Source("LibraryWindow.xaml.cs").Split(".PreflightLauncherDetach(").Length - 1);
    }

    [Fact]
    public void OneGameThatCannotBeCheckedDoesNotStopTheOthers()
    {
        var check = Window("private async Task ReconcileConfiguredInstallationsAsync(");
        Assert.Contains("Where(item => item.Enabled)", check);
        Assert.Contains("catch (Exception error) when (error is not OperationCanceledException)", check);
        Assert.Contains("_locationCheckProblems.Count == locations.Length", check);
        var toggle = Window("_locationActivity[selected.Id] = selected.Enabled || selected.NeedsDetach");
        Assert.True(toggle.IndexOf("ReconcileInstallationInBackgroundAsync(", StringComparison.Ordinal) is > 0 and var checkedAt &&
                    checkedAt < toggle.IndexOf("SetLocationEnabled(selected.Id, true)", StringComparison.Ordinal));
    }

    [Fact]
    public void EnhanceGoesOnAfterACrashAndStopsAfterThreeInARow()
    {
        var run = Window("RunQueuedEnhancementsAsync(\n        EnhancementQueueSummary queue");
        Assert.Contains("result.CrashError is null ? 0 : crashedInARow + 1", run);
        Assert.Contains("result.StopRun || crashedInARow == 3", run);
        Assert.Contains("processingSession = _pythonWorker.BeginEnhancementProcessSession();\n                }", run);
        // Its own library handle, off the UI thread, and no full recount after every batch.
        Assert.Contains("new CumulativeEnhancementRunner(runLibrary,", run);
        Assert.Contains("await Task.Run(() => runner.RunNextBatchAsync(", run);
        Assert.DoesNotContain("LogicalPathLibraryProgressForNodes", run);
    }

    [Fact]
    public void EnhanceWarnsAboutSpaceAndLetsThePcSleepAfterwards()
    {
        var run = Window("private async Task RunEnhancementAsync(");
        Assert.Contains("if (!ConfirmFreeSpace())", run);
        Assert.Contains("_enhancementCancellation = null;\n            RefreshKeepAwake();", run);
        Assert.Contains("_normalMapCancellation = null;\n            cancellation.Dispose();\n            RefreshKeepAwake();",
            Source("LibraryWindow.NormalMaps.cs"));
    }

    [Fact]
    public void NormalMapsAskedForDuringEnhanceStartWhenItEnds()
    {
        var start = Method(Source("LibraryWindow.NormalMaps.cs"), "internal void StartNormalMaps(");
        Assert.True(start.IndexOf("if (EnhancementRunning)", StringComparison.Ordinal) is > 0 and var waits &&
                    waits < start.IndexOf("MakeNormalMapsAsync(", StringComparison.Ordinal));
        Assert.Contains("if (makeNormalMaps || _normalMapsWaiting) StartNormalMaps();",
            Window("private async Task RunEnhancementAsync("));
    }

    [Fact]
    public void ChangingNormalMapsRestartsTheRunAndEnhanceResumesTheOneItStopped()
    {
        var maps = Source("LibraryWindow.NormalMaps.cs");
        Assert.Contains("RestartNormalMapsAsync()", Method(maps, "private void NormalMapsCheckBox_Changed("));
        Assert.Contains("!imported", Method(maps, "private async Task MakeNormalMapsAsync("));
        Assert.Contains("if (await StopNormalMapsAsync()) _normalMapsWaiting = true;",
            Window("private async Task RunEnhancementAsync("));
    }

    [Fact]
    public void AChangedGameFileIsExplainedInTheWorkersOwnWords()
    {
        // The worker says "The source DAT changed after this job was created; analysis refused."
        var explain = Window("private static string FriendlyEnhancementFailure(");
        Assert.Contains("error.Contains(\"source DAT\", StringComparison.OrdinalIgnoreCase) &&\n            " +
                        "error.Contains(\"changed\", StringComparison.OrdinalIgnoreCase)", explain);
        Assert.Contains("Choose Check installations, then select the content again.", explain);
    }

    [Fact]
    public void AddingAMapFolderSkipsProtectedFolders()
    {
        var window = Source("NormalMapsWindow.xaml.cs");
        Assert.Contains("IgnoreInaccessible = true", window);
        Assert.DoesNotContain("SearchOption.AllDirectories", window);
        Assert.Contains("await Task.Run(() => HasGameFiles(folder)", window);
    }

    [Fact]
    public void PackWorkLocksTheWorkflowAndReportsWhatTheSyncDid()
    {
        Assert.Contains("workflowAvailable &= !_packOperationRunning;", Window("private void SetInstallationWork("));
        Assert.Contains("_installationWorkRunning || _packOperationRunning", Window("private async Task RunEnhancementAsync("));
        var packs = Source("LibraryWindow.Packs.cs");
        Assert.Contains("SetInstallationWork(_installationWorkRunning);", Method(packs, "private void SetPackOperation("));
        Assert.Equal(1, packs.Split("_packOperationRunning = ").Length - 1);
        Assert.Contains("var synchronized = await SynchronizeEnabledLocationsAsync(showErrors: true);", packs);
    }

    [Fact]
    public void CardsKeepReconnectWhileTheGameRunsAndRenameSyncs()
    {
        Assert.Contains("RetryAllowed: IsGameRunningMessage(message)", Source("LibraryWindow.xaml.cs"));
        Assert.Contains("SynchronizeEnabledLocationsAsync(selected.Id)", Window("private async void RenameLocationButton_Click("));
        Assert.Contains("DeepVerifyButton.IsEnabled = idle && enhancementIdle;", Source("LibraryWindow.xaml.cs"));
        Assert.Contains("FileNotFoundException when xipivotOperation", Source("LibraryWindow.xaml.cs"));
        // The refusal the window recognises is the one Core writes.
        var core = Source(Path.Combine("..", "FFXITextureLab.Core", "FederatedAttachmentService.cs"));
        Assert.Contains("before changing its Texture Foundry pack", core);
        Assert.Contains("before changing XIPivot", core);
    }

    [Fact]
    public void UpdatingSavedTexturesNeedsTheGameClosedAndClearsOlderCopiesBeforePacksArePrepared()
    {
        var notice = Source("LibraryWindow.Transparency.cs");
        var click = Method(notice, "private async void UpdateTexturesButton_Click(");
        Assert.True(click.IndexOf("GameUsingTextures()", StringComparison.Ordinal) <
                    click.IndexOf("UpdateTexturesAsync(", StringComparison.Ordinal));
        // Packs are prepared after the older copies are gone; otherwise the old pack folder keeps their disk space.
        foreach (var text in new[]
                 {
                     Method(notice, "private async Task<(string Title, string Detail)> UpdateTexturesAsync("),
                     Window("private async Task RunEnhancementAsync("),
                 })
        {
            var removed = text.IndexOf("RemoveOlderTexturesAsync(", StringComparison.Ordinal);
            Assert.True(removed >= 0);
            Assert.True(removed < text.IndexOf("SynchronizeEnabledLocationsAsync()", removed, StringComparison.Ordinal));
        }
    }
}
