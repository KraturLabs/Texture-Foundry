using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class XirisIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xiris-integration-" + Guid.NewGuid().ToString("N"));
    private readonly string _ours;
    private readonly string _xiris;

    public XirisIntegrationTests()
    {
        _ours = Path.Combine(_root, "store", "xiris");
        _xiris = Path.Combine(_root, "PlayOnlineViewer");
        Directory.CreateDirectory(_ours);
        Directory.CreateDirectory(_xiris);
    }

    [Fact]
    public void SetsUpAnEmptyInstallAndUndoesIt()
    {
        var install = XirisIntegration.Inspect(_xiris, _ours);
        Assert.Equal(XirisLinkState.NotSetUp, install.State);
        Assert.Equal(Path.Combine(_xiris, "materials"), install.PackPath);

        XirisIntegration.SetUp(install, _ours, replaceTheirs: false);
        Assert.Equal(XirisLinkState.Ours, XirisIntegration.Inspect(_xiris, _ours).State);

        XirisIntegration.Remove(install, _ours);
        Assert.Equal(XirisLinkState.NotSetUp, XirisIntegration.Inspect(_xiris, _ours).State);
        Assert.True(Directory.Exists(_ours));
    }

    [Fact]
    public void SomeoneElsesFolderIsOnlyRenamedWhenAskedAndPutBack()
    {
        var theirs = Path.Combine(_xiris, "materials");
        Directory.CreateDirectory(theirs);
        File.WriteAllText(Path.Combine(theirs, "index.bin"), "their maps");
        var install = XirisIntegration.Inspect(_xiris, _ours);
        Assert.Equal(XirisLinkState.Theirs, install.State);

        Assert.Throws<InvalidOperationException>(() => XirisIntegration.SetUp(install, _ours, replaceTheirs: false));
        Assert.Equal("their maps", File.ReadAllText(Path.Combine(theirs, "index.bin")));

        XirisIntegration.SetUp(install, _ours, replaceTheirs: true);
        Assert.Equal(XirisLinkState.Ours, XirisIntegration.Inspect(_xiris, _ours).State);
        var backup = Path.Combine(_xiris, XirisIntegration.BackupName);
        Assert.Equal("their maps", File.ReadAllText(Path.Combine(backup, "index.bin")));

        XirisIntegration.Remove(install, _ours);
        Assert.Equal("their maps", File.ReadAllText(Path.Combine(theirs, "index.bin")));
        Assert.False(Directory.Exists(backup));
    }

    [Fact]
    public void AFailedSetUpPutsTheirFolderBack()
    {
        var folder = Path.Combine(_root, "100%a%", "PlayOnlineViewer");   // a path mklink can't be given
        var theirs = Path.Combine(folder, "materials");
        Directory.CreateDirectory(theirs);
        File.WriteAllText(Path.Combine(theirs, "index.bin"), "their maps");

        Assert.Throws<InvalidDataException>(() =>
            XirisIntegration.SetUp(XirisIntegration.Inspect(folder, _ours), _ours, replaceTheirs: true));

        Assert.Equal("their maps", File.ReadAllText(Path.Combine(theirs, "index.bin")));
        Assert.False(Directory.Exists(Path.Combine(folder, XirisIntegration.BackupName)));
    }

    [Fact]
    public void AChainToAnotherInstallsLinkIsFollowedNotBroken()
    {
        var retail = XirisIntegration.Inspect(_xiris, _ours);
        XirisIntegration.SetUp(retail, _ours, replaceTheirs: false);
        var ascension = Path.Combine(_root, "Ascension", "bootloader");
        Directory.CreateDirectory(ascension);
        // A junction to retail's materials junction, the way it is on the owner's machine.
        Link(Path.Combine(ascension, "materials"), Path.Combine(_xiris, "materials"));

        var chained = XirisIntegration.Inspect(ascension, _ours);
        Assert.Equal(XirisLinkState.ThroughOther, chained.State);

        XirisIntegration.SetUp(chained, _ours, replaceTheirs: true);   // nothing to do: it already leads here
        Assert.Equal(XirisLinkState.ThroughOther, XirisIntegration.Inspect(ascension, _ours).State);
        Assert.False(Directory.Exists(Path.Combine(ascension, XirisIntegration.BackupName)));
    }

    [Fact]
    public void ALinkToTheEnhancedTexturesIsCorrectedWithoutABackup()
    {
        // Issue #6: materials linked by hand to the XIPivot overlay, itself a link into the Library's packs.
        var textures = Path.Combine(_root, "packs", "textures");
        var overlay = Path.Combine(_root, "Texture Foundry - Game");
        Directory.CreateDirectory(textures);
        File.WriteAllText(Path.Combine(textures, "1.DAT"), "texture");
        Link(overlay, textures);
        Link(Path.Combine(_xiris, "materials"), overlay);
        var install = XirisIntegration.Inspect(_xiris, _ours);
        Assert.Equal(XirisLinkState.WrongFolder, install.State);

        XirisIntegration.SetUp(install, _ours, replaceTheirs: false);
        Assert.Equal(XirisLinkState.Ours, XirisIntegration.Inspect(_xiris, _ours).State);
        Assert.False(Directory.Exists(Path.Combine(_xiris, XirisIntegration.BackupName)));
        Assert.Equal("texture", File.ReadAllText(Path.Combine(textures, "1.DAT")));
    }

    [Fact]
    public void ALinkOutsideTextureFoundryStaysTheirs()
    {
        var outside = Directory.CreateDirectory(_root + "-other").FullName;
        try
        {
            Link(Path.Combine(_xiris, "materials"), outside);
            Assert.Equal(XirisLinkState.Theirs, XirisIntegration.Inspect(_xiris, _ours).State);
            Directory.Delete(Path.Combine(_xiris, "materials"));
        }
        finally
        {
            Directory.Delete(outside);
        }
    }

    private static void Link(string link, string target)
    {
        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        mklink.WaitForExit();
        Assert.Equal(0, mklink.ExitCode);
    }

    [Fact]
    public void XirisIniCanMoveThePack()
    {
        File.WriteAllLines(Path.Combine(_xiris, "xiris.ini"),
            ["; settings", "native.backend = native", " native.material_pack = ..\\shared-materials\\ "]);
        Assert.Equal(Path.Combine(_root, "shared-materials"), XirisIntegration.PackPath(_xiris));
        Assert.False(XirisIntegration.IsXirisFolder(_xiris));   // no XIris DLL here
    }

    public void Dispose()
    {
        foreach (var link in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories)
                     .Where(path => new DirectoryInfo(path).LinkTarget is not null).ToArray())
        {
            Directory.Delete(link, recursive: false);
        }
        Directory.Delete(_root, recursive: true);
    }
}
