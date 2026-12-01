using System.Security.Cryptography;
using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class GameTargetTests : IDisposable
{
    [Fact]
    public void PreferredGameRootUsesActiveThenMostRecentExistingProject()
    {
        var olderActive = Project("active", DateTimeOffset.Parse("2026-08-20T00:00:00Z"), active: true);
        var newer = Project("newer", DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var missing = Project("missing", DateTimeOffset.Parse("2026-08-23T00:00:00Z"));

        var selected = GameRootPreference.Select(
            [newer, missing, olderActive],
            path => path != "missing");

        Assert.Equal("active", selected);
        olderActive.InstalledActive = false;
        selected = GameRootPreference.Select([olderActive, newer, missing], path => path != "missing");
        Assert.Equal("newer", selected);
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-target-tests-{Guid.NewGuid():N}");

    [Fact]
    public void RetargetKeepsWorkOnlyWhenEverySourceDatMatches()
    {
        var projectRoot = Path.Combine(_root, "project");
        var firstRoot = Path.Combine(_root, "first", "FINAL FANTASY XI");
        var matchingRoot = Path.Combine(_root, "matching", "FINAL FANTASY XI");
        var mismatchedRoot = Path.Combine(_root, "mismatched", "FINAL FANTASY XI");
        WriteDat(firstRoot, "ROM/1/35.DAT", [1, 2, 3, 4]);
        WriteDat(matchingRoot, "ROM/1/35.DAT", [1, 2, 3, 4]);
        WriteDat(mismatchedRoot, "ROM/1/35.DAT", [9, 9, 9, 9]);

        var store = new PackProjectStore(projectRoot);
        var project = store.Create("Target test", firstRoot);
        var entry = store.AddEntry(project, Path.Combine(firstRoot, "ROM", "1", "35.DAT"));
        project.ApprovedVariant = BuildVariants.Enhanced3X;
        project.BuildReportPath = Path.Combine(project.WorkspacePath, "build.json");
        project.BuiltPackRoot = Path.Combine(project.WorkspacePath, "pack");
        project.InstalledPackRoot = Path.Combine(_root, "old-overlay");
        project.InstalledOverlayName = "texturelab-old";
        store.Save(project);

        store.RetargetGameRoot(project, matchingRoot);

        Assert.Equal(Path.GetFullPath(matchingRoot), project.GameRootPath, ignoreCase: true);
        Assert.Equal(Path.Combine(Path.GetFullPath(matchingRoot), "ROM", "1", "35.DAT"),
            entry.SourceDatPath, ignoreCase: true);
        Assert.Equal(BuildVariants.Enhanced3X, project.ApprovedVariant);
        Assert.NotNull(project.BuildReportPath);
        Assert.Null(project.InstalledPackRoot);
        Assert.Null(project.InstalledOverlayName);
        Assert.Equal(SourceFreshnessStatus.Current, entry.SourceFreshness);

        var rootBeforeMismatch = project.GameRootPath;
        var sourceBeforeMismatch = entry.SourceDatPath;
        Assert.Throws<InvalidDataException>(() => store.RetargetGameRoot(project, mismatchedRoot));
        Assert.Equal(rootBeforeMismatch, project.GameRootPath);
        Assert.Equal(sourceBeforeMismatch, entry.SourceDatPath);
    }

    [Fact]
    public void RetargetRejectsAnActiveProject()
    {
        var firstRoot = Path.Combine(_root, "active-first", "FINAL FANTASY XI");
        var secondRoot = Path.Combine(_root, "active-second", "FINAL FANTASY XI");
        Directory.CreateDirectory(firstRoot);
        Directory.CreateDirectory(secondRoot);
        var store = new PackProjectStore(Path.Combine(_root, "active-project"));
        var project = store.Create("Active target", firstRoot);
        project.InstalledActive = true;

        Assert.Throws<InvalidOperationException>(() => store.RetargetGameRoot(project, secondRoot));
        Assert.Equal(Path.GetFullPath(firstRoot), project.GameRootPath, ignoreCase: true);
    }

    [Fact]
    public void XipivotLocatorSupportsDirectAndSiblingAshitaLayouts()
    {
        var directGameRoot = Path.Combine(_root, "direct", "Game", "FINAL FANTASY XI");
        var directPivot = Path.Combine(_root, "direct", "Game", "config", "pivot", "pivot.ini");
        Directory.CreateDirectory(directGameRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(directPivot)!);
        File.WriteAllText(directPivot, "[settings]");

        var ashitaGameRoot = Path.Combine(_root, "ashita-client", "Game", "FINAL FANTASY XI");
        var ashitaPivot = Path.Combine(_root, "ashita-client", "Ashita", "config", "pivot", "pivot.ini");
        Directory.CreateDirectory(ashitaGameRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(ashitaPivot)!);
        File.WriteAllText(ashitaPivot, "[settings]");

        Assert.Equal(directPivot, XipivotInstaller.LocatePivotIni(directGameRoot), ignoreCase: true);
        Assert.Equal(ashitaPivot, XipivotInstaller.LocatePivotIni(ashitaGameRoot), ignoreCase: true);
    }

    [Fact]
    public void DeactivateRemovesOnlyTheRecordedOverlayAndBacksUpPivot()
    {
        var gameRoot = Path.Combine(_root, "deactivate", "Game", "FINAL FANTASY XI");
        var pivotPath = Path.Combine(_root, "deactivate", "Game", "config", "pivot", "pivot.ini");
        Directory.CreateDirectory(gameRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(pivotPath)!);
        File.WriteAllText(pivotPath,
            $"[settings]{Environment.NewLine}root_path=overlays{Environment.NewLine}" +
            $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}1=texturelab-target-abc123{Environment.NewLine}");
        var store = new PackProjectStore(Path.Combine(_root, "deactivate-project"));
        var project = store.Create("Deactivate target", gameRoot);
        project.InstalledOverlayName = "texturelab-target-abc123";
        project.InstalledActive = true;
        store.Save(project);

        var result = new XipivotInstaller().Deactivate(project);

        var updated = File.ReadAllText(pivotPath);
        Assert.True(result.Changed);
        Assert.NotNull(result.PivotBackup);
        Assert.True(File.Exists(result.PivotBackup));
        Assert.True(File.Exists(result.ReportPath));
        Assert.Contains("0=server-base", updated);
        Assert.DoesNotContain("texturelab-target-abc123", updated, StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteDat(string gameRoot, string relativePath, byte[] bytes)
    {
        var path = Path.Combine(gameRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
        GC.SuppressFinalize(this);
    }

    private static PackProject Project(string gameRoot, DateTimeOffset updatedAt, bool active = false) => new()
    {
        Id = gameRoot,
        Name = gameRoot,
        GameRootPath = gameRoot,
        WorkspacePath = gameRoot + "-workspace",
        CreatedAtUtc = updatedAt,
        UpdatedAtUtc = updatedAt,
        InstalledActive = active,
    };
}
