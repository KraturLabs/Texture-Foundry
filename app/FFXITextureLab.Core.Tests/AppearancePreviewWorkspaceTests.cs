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

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
        GC.SuppressFinalize(this);
    }
}
