using System.Security.Cryptography;
using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class XipivotInstallerTests
{
    [Fact]
    public void InactiveInstallCopiesExactPackWithoutChangingPivot()
    {
        using var fixture = new InstallerFixture();
        var pivotBefore = File.ReadAllText(fixture.PivotIni);

        var result = fixture.Installer.Install(fixture.Job, fixture.Build, activate: false);

        Assert.Equal(fixture.PackBytes, File.ReadAllBytes(Path.Combine(
            result.InstalledPackRoot,
            "ROM",
            "1",
            "35.DAT")));
        Assert.Equal(pivotBefore, File.ReadAllText(fixture.PivotIni));
        Assert.False(result.Activated);
    }

    [Fact]
    public void ActiveReplacementIsExactAndPreservesNonProjectOverlays()
    {
        using var fixture = new InstallerFixture();
        var first = fixture.Installer.Install(fixture.Job, fixture.Build, activate: false);
        var obsolete = Path.Combine(first.InstalledPackRoot, "ROM", "1", "obsolete.DAT");
        File.WriteAllBytes(obsolete, [9, 9, 9]);

        var replacement = fixture.ReplaceBuild([6, 6, 6, 6, 6]);
        var result = fixture.Installer.Install(fixture.Job, replacement, activate: true);
        var pivot = File.ReadAllText(fixture.PivotIni);

        Assert.False(File.Exists(obsolete));
        Assert.Equal(new byte[] { 6, 6, 6, 6, 6 }, File.ReadAllBytes(Path.Combine(
            result.InstalledPackRoot,
            "ROM",
            "1",
            "35.DAT")));
        Assert.Contains("server-base", pivot);
        Assert.DoesNotContain("ffxi-upscaler-old", pivot, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(result.OverlayName, pivot, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(result.PivotBackup);
        Assert.True(File.Exists(result.PivotBackup));
    }

    [Fact]
    public void LockedPivotRollsBackReplacementAndKeepsPriorActivation()
    {
        using var fixture = new InstallerFixture();
        var active = fixture.Installer.Install(fixture.Job, fixture.Build, activate: true);
        var installedDat = Path.Combine(active.InstalledPackRoot, "ROM", "1", "35.DAT");
        var installedHash = FileHash.Sha256(installedDat);
        var pivotBefore = File.ReadAllText(fixture.PivotIni);
        var replacement = fixture.ReplaceBuild([7, 7, 7, 7, 7]);

        using (new FileStream(fixture.PivotIni, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<IOException>(() => fixture.Installer.Install(
                fixture.Job,
                replacement,
                activate: true));
        }

        Assert.Equal(pivotBefore, File.ReadAllText(fixture.PivotIni));
        Assert.Equal(installedHash, FileHash.Sha256(installedDat));
    }

    [Fact]
    public void ChangedPackAndActiveInactiveOverwriteFailBeforeMutation()
    {
        using var fixture = new InstallerFixture();
        var pivotBefore = File.ReadAllText(fixture.PivotIni);
        File.WriteAllBytes(fixture.PackDat, [0, 0, 0]);

        Assert.Throws<InvalidDataException>(() => fixture.Installer.Install(
            fixture.Job,
            fixture.Build,
            activate: false));
        Assert.Equal(pivotBefore, File.ReadAllText(fixture.PivotIni));
        Assert.Empty(Directory.EnumerateDirectories(fixture.OverlayRoot));

        fixture.ReplaceBuild(fixture.PackBytes);
        fixture.Installer.Install(fixture.Job, fixture.Build, activate: true);
        var activePivot = File.ReadAllText(fixture.PivotIni);

        var error = Assert.Throws<InvalidOperationException>(() => fixture.Installer.Install(
            fixture.Job,
            fixture.Build,
            activate: false));
        Assert.Contains("currently active", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(activePivot, File.ReadAllText(fixture.PivotIni));
    }

    private sealed class InstallerFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-installer-tests-{Guid.NewGuid():N}");

        public InstallerFixture()
        {
            var gameRoot = Path.Combine(_root, "client", "Game", "FINAL FANTASY XI");
            var sourceDat = Path.Combine(gameRoot, "ROM", "1", "35.DAT");
            Directory.CreateDirectory(Path.GetDirectoryName(sourceDat)!);
            File.WriteAllBytes(sourceDat, [1, 2, 3, 4]);

            OverlayRoot = Path.Combine(_root, "client", "Game", "overlays");
            Directory.CreateDirectory(OverlayRoot);
            PivotIni = Path.Combine(_root, "client", "Game", "config", "pivot", "pivot.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(PivotIni)!);
            File.WriteAllText(PivotIni,
                $"[settings]{Environment.NewLine}root_path={OverlayRoot}{Environment.NewLine}" +
                $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}" +
                $"1=ffxi-upscaler-old{Environment.NewLine}");

            var store = new JobStore(_root);
            Job = store.Create("Installer test", sourceDat, gameRoot);
            PackRoot = Path.Combine(Job.WorkspacePath, "artifacts", "build", "xipivot", "test-pack");
            PackDat = Path.Combine(PackRoot, "ROM", "1", "35.DAT");
            Directory.CreateDirectory(Path.GetDirectoryName(PackDat)!);
            Build = ReplaceBuild(PackBytes);
        }

        public byte[] PackBytes { get; } = [5, 4, 3, 2, 1];
        public JobManifest Job { get; }
        public BuildReport Build { get; private set; }
        public string PackRoot { get; }
        public string PackDat { get; }
        public string PivotIni { get; }
        public string OverlayRoot { get; }
        public XipivotInstaller Installer { get; } = new();

        public BuildReport ReplaceBuild(byte[] bytes)
        {
            File.WriteAllBytes(PackDat, bytes);
            Build = new BuildReport
            {
                Status = "completed",
                Variant = BuildVariants.Enhanced2X,
                Scale = 2,
                Treatment = "Enhanced color",
                IncludedTextureCount = 1,
                PackRoot = PackRoot,
                OutputDat = PackDat,
                OutputBytes = bytes.Length,
                OutputSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                ValidationPassed = true,
            };
            return Build;
        }

        public void Dispose()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
    }
}
