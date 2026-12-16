using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class AppearancePreviewWorkspaceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"texture-foundry-preview-tests-{Guid.NewGuid():N}");

    [Fact]
    public void ActiveWorkspaceIsSkippedAndDisposeRemovesIt()
    {
        var libraryRoot = Path.Combine(_root, "library");
        var gameRoot = Path.Combine(_root, "game");
        Directory.CreateDirectory(gameRoot);
        string workspacePath;

        using (var workspace = AppearancePreviewWorkspace.Create(libraryRoot, gameRoot))
        {
            workspacePath = workspace.Project.WorkspacePath;
            Assert.True(Directory.Exists(workspacePath));
            Assert.Equal(0, AppearancePreviewWorkspace.SweepStale(libraryRoot));
            Assert.True(Directory.Exists(workspacePath));
        }

        Assert.False(Directory.Exists(workspacePath));
    }

    [Fact]
    public void SweepRemovesAbandonedPreviewProject()
    {
        var libraryRoot = Path.Combine(_root, "stale-library");
        var gameRoot = Path.Combine(_root, "stale-game");
        Directory.CreateDirectory(gameRoot);
        var store = new PackProjectStore(Path.Combine(libraryRoot, "appearance-preview-runtime"));
        var project = store.Create("Abandoned preview", gameRoot);
        File.WriteAllBytes(Path.Combine(project.WorkspacePath, "artifacts", "preview.bin"), [1, 2, 3]);

        Assert.Equal(1, AppearancePreviewWorkspace.SweepStale(libraryRoot));

        Assert.False(Directory.Exists(project.WorkspacePath));
    }

    [Fact]
    public void SweepSkipsAPreviewAnotherProgramHolds()
    {
        var libraryRoot = Path.Combine(_root, "held-library");
        var gameRoot = Path.Combine(_root, "held-game");
        Directory.CreateDirectory(gameRoot);
        var project = new PackProjectStore(Path.Combine(libraryRoot, "appearance-preview-runtime"))
            .Create("Abandoned preview", gameRoot);
        using var held = new FileStream(
            Path.Combine(project.WorkspacePath, "held.bin"), FileMode.Create, FileAccess.Write, FileShare.None);

        Assert.Equal(0, AppearancePreviewWorkspace.SweepStale(libraryRoot));
    }

    [Fact]
    public void WorkspaceLeavesRoomForDeepestPreviewFileUnderMaxPath()
    {
        // GitHub #4: a 100-character release root gives a 113-character library (+ "\work\storage"); the worker's
        // deepest preview file is 95 characters below the workspace (model-comparison\default\review\rgb-preview\
        // alpha-protected-color-pop-4x-single\0000_sample.png). Windows without long paths allows 259.
        var gameRoot = Path.Combine(_root, "game");
        Directory.CreateDirectory(gameRoot);
        var libraryRoot = _root.PadRight(113 - "\\library".Length, 'x') + "\\library";
        Assert.Equal(113, libraryRoot.Length);

        using var workspace = AppearancePreviewWorkspace.Create(libraryRoot, gameRoot);

        Assert.True(workspace.Project.WorkspacePath.Length + 1 + 95 <= 259,
            $"{workspace.Project.WorkspacePath.Length}: {workspace.Project.WorkspacePath}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
        GC.SuppressFinalize(this);
    }
}
