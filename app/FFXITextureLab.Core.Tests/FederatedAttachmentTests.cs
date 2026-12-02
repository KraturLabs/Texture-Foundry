using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class FederatedAttachmentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-federated-attach-{Guid.NewGuid():N}");

    [Fact]
    public void AttachOrdersDeltaBeforeSharedAndDetachPreservesAllTargetSentinels()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        var service = CreateService();

        var attachment = service.Attach(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot);

        Assert.True(service.IsAttachedToGeneration(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot));

        var active = OverlayValues(File.ReadAllText(fixture.PivotIni));
        Assert.Equal("server-base", active[0]);
        Assert.Equal("Texture Foundry - AltanaXI", active[^2]);
        Assert.Equal("Texture Foundry - Shared", active[^1]);
        Assert.All(attachment.JunctionPaths, path =>
            Assert.True((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0));
        Assert.Equal("delta-sentinel", File.ReadAllText(fixture.DeltaSentinel));
        Assert.Equal("shared-sentinel", File.ReadAllText(fixture.SharedSentinel));

        service.Detach(attachment);

        Assert.False(service.IsAttachedToGeneration(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot));
        Assert.Equal(["server-base"], OverlayValues(File.ReadAllText(fixture.PivotIni)));
        Assert.All(attachment.JunctionPaths, path => Assert.False(Directory.Exists(path)));
        Assert.Equal("delta-sentinel", File.ReadAllText(fixture.DeltaSentinel));
        Assert.Equal("shared-sentinel", File.ReadAllText(fixture.SharedSentinel));
        Assert.Equal("outside-sentinel", File.ReadAllText(fixture.OutsideSentinel));
    }

    [Fact]
    public void CollisionAfterFirstJunctionRollsBackLeafAndLeavesPivotAndTargetsUnchanged()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        var pivotBefore = File.ReadAllBytes(fixture.PivotIni);
        var sharedCollision = Path.Combine(fixture.OverlayRoot, "Texture Foundry - Shared");
        Directory.CreateDirectory(sharedCollision);

        Assert.Throws<IOException>(() => CreateService().Attach(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot));

        var deltaLink = Path.Combine(fixture.OverlayRoot, "Texture Foundry - AltanaXI");
        Assert.False(Directory.Exists(deltaLink));
        Assert.True(Directory.Exists(sharedCollision));
        Assert.Equal(pivotBefore, File.ReadAllBytes(fixture.PivotIni));
        Assert.Equal("delta-sentinel", File.ReadAllText(fixture.DeltaSentinel));
        Assert.Equal("shared-sentinel", File.ReadAllText(fixture.SharedSentinel));
        Assert.Equal("outside-sentinel", File.ReadAllText(fixture.OutsideSentinel));
    }

    [Fact]
    public void AttachReplacesLegacyHashNamesWithFriendlyJunctionNames()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        var junctions = new ManagedJunctionService();
        var legacyDelta = Path.Combine(fixture.OverlayRoot, "texture-lab-abcdefgh-delta-oldpack1");
        var legacyShared = Path.Combine(fixture.OverlayRoot, "texture-lab-abcdefgh-shared-oldpack1");
        junctions.Create(legacyDelta, Path.Combine(fixture.GenerationRoot, "Texture Lab - AltanaXI"));
        junctions.Create(legacyShared, Path.Combine(fixture.GenerationRoot, "Texture Lab Upscale"));
        File.WriteAllText(fixture.PivotIni,
            $"[settings]{Environment.NewLine}root_path={fixture.OverlayRoot}{Environment.NewLine}" +
            $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}" +
            $"1={Path.GetFileName(legacyDelta)}{Environment.NewLine}2={Path.GetFileName(legacyShared)}{Environment.NewLine}");

        var service = CreateService(junctions);
        var attachment = service.Attach(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot);

        Assert.False(Directory.Exists(legacyDelta));
        Assert.False(Directory.Exists(legacyShared));
        Assert.Equal(["server-base", "Texture Foundry - AltanaXI", "Texture Foundry - Shared"],
            OverlayValues(File.ReadAllText(fixture.PivotIni)));
        Assert.All(attachment.JunctionPaths, path => Assert.True(Directory.Exists(path)));

        service.Detach(attachment);
    }

    [Fact]
    public void AttachRenamesRelease100TextureLabOverlaysInPlace()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        var junctions = new ManagedJunctionService();
        var oldDelta = Path.Combine(fixture.OverlayRoot, "Texture Lab - AltanaXI");
        var oldShared = Path.Combine(fixture.OverlayRoot, "Texture Lab - Shared");
        junctions.Create(oldDelta, Path.Combine(fixture.GenerationRoot, "Texture Lab - AltanaXI"));
        junctions.Create(oldShared, Path.Combine(fixture.GenerationRoot, "Texture Lab Upscale"));
        File.WriteAllText(fixture.PivotIni,
            $"[settings]{Environment.NewLine}root_path={fixture.OverlayRoot}{Environment.NewLine}" +
            $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}" +
            $"1=Texture Lab - AltanaXI{Environment.NewLine}2=Texture Lab - Shared{Environment.NewLine}");
        var service = CreateService(junctions);

        // A 1.0.0 connection still loads, so it reads as attached, but synchronization must not
        // accept it as current.
        Assert.True(service.HasManagedAttachment(fixture.LocationId, fixture.LocationName, fixture.GameRoot));
        Assert.True(service.HasCurrentManagedJunction(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot));
        Assert.True(service.IsAttachedToGeneration(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot));
        Assert.False(service.IsAttachedToGeneration(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot,
            allowLegacyNames: false));

        var attachment = service.Attach(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot);

        Assert.Equal(["server-base", "Texture Foundry - AltanaXI", "Texture Foundry - Shared"],
            OverlayValues(File.ReadAllText(fixture.PivotIni)));
        Assert.False(Directory.Exists(oldDelta));
        Assert.False(Directory.Exists(oldShared));
        Assert.Equal(
            [Path.Combine(fixture.OverlayRoot, "Texture Foundry - AltanaXI"),
             Path.Combine(fixture.OverlayRoot, "Texture Foundry - Shared")],
            attachment.JunctionPaths);
        Assert.True(service.IsAttachedToGeneration(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot,
            allowLegacyNames: false));
        Assert.Equal("delta-sentinel", File.ReadAllText(fixture.DeltaSentinel));
        Assert.Equal("shared-sentinel", File.ReadAllText(fixture.SharedSentinel));

        service.Detach(attachment);
        Assert.Equal(["server-base"], OverlayValues(File.ReadAllText(fixture.PivotIni)));
    }

    [Fact]
    public void LeftoverRelease100OverlayBesideCurrentNamesIsNotAttached()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        var service = CreateService();
        var attachment = service.Attach(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot);
        File.WriteAllText(fixture.PivotIni,
            $"[settings]{Environment.NewLine}root_path={fixture.OverlayRoot}{Environment.NewLine}" +
            $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}" +
            $"1=Texture Foundry - AltanaXI{Environment.NewLine}2=Texture Foundry - Shared{Environment.NewLine}" +
            $"3=Texture Lab - Shared{Environment.NewLine}");

        Assert.False(service.IsAttachedToGeneration(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot));

        var repaired = service.Attach(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot);

        Assert.Equal(["server-base", "Texture Foundry - AltanaXI", "Texture Foundry - Shared"],
            OverlayValues(File.ReadAllText(fixture.PivotIni)));
        Assert.True(service.IsAttachedToGeneration(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot,
            allowLegacyNames: false));
        Assert.Equal(attachment.JunctionPaths, repaired.JunctionPaths);

        service.Detach(repaired);
    }

    [Fact]
    public void AttachRepairsOwnedJunctionLeftInactiveByLauncherRewrite()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        var service = CreateService();
        service.Attach(fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot);
        var deltaLink = Path.Combine(fixture.OverlayRoot, "Texture Foundry - AltanaXI");
        var sharedLink = Path.Combine(fixture.OverlayRoot, "Texture Foundry - Shared");

        File.WriteAllText(fixture.PivotIni,
            $"[settings]{Environment.NewLine}root_path={fixture.OverlayRoot}{Environment.NewLine}" +
            $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}");

        Assert.False(service.HasManagedAttachment(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot));
        Assert.True(service.HasCurrentManagedJunction(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot));
        Assert.True(Directory.Exists(deltaLink));
        Assert.True(Directory.Exists(sharedLink));

        var attachment = service.Attach(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot);

        Assert.True(service.IsAttachedToGeneration(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot));
        Assert.Equal(["server-base", "Texture Foundry - AltanaXI", "Texture Foundry - Shared"],
            OverlayValues(File.ReadAllText(fixture.PivotIni)));
        Assert.All(attachment.JunctionPaths, path => Assert.True(Directory.Exists(path)));
        Assert.Equal("delta-sentinel", File.ReadAllText(fixture.DeltaSentinel));
        Assert.Equal("shared-sentinel", File.ReadAllText(fixture.SharedSentinel));

        service.Detach(attachment);
    }

    [Fact]
    public void AttachRepairsManagedOverlayNamedInPivotWhenJunctionLeafIsMissing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        File.WriteAllText(fixture.PivotIni,
            $"[settings]{Environment.NewLine}root_path={fixture.OverlayRoot}{Environment.NewLine}" +
            $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}" +
            $"1=Texture Foundry - AltanaXI{Environment.NewLine}2=Texture Foundry - Shared{Environment.NewLine}");

        var service = CreateService();
        var attachment = service.Attach(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot);

        Assert.True(service.IsAttachedToGeneration(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot));
        Assert.Equal(["server-base", "Texture Foundry - AltanaXI", "Texture Foundry - Shared"],
            OverlayValues(File.ReadAllText(fixture.PivotIni)));
        Assert.All(attachment.JunctionPaths, path =>
            Assert.True((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0));

        service.Detach(attachment);
    }

    [Fact]
    public void AttachDoesNotTakeOverForeignJunctionNamedInPivot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        var junctions = new ManagedJunctionService();
        var foreignRoot = Path.Combine(_root, "foreign-library", "generation0001");
        Directory.CreateDirectory(foreignRoot);
        var foreignSentinel = Path.Combine(foreignRoot, "foreign-sentinel.txt");
        File.WriteAllText(foreignSentinel, "foreign");
        var friendlyLink = Path.Combine(fixture.OverlayRoot, "Texture Foundry - AltanaXI");
        junctions.Create(friendlyLink, foreignRoot);
        File.WriteAllText(fixture.PivotIni,
            $"[settings]{Environment.NewLine}root_path={fixture.OverlayRoot}{Environment.NewLine}" +
            $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}" +
            $"1=Texture Foundry - AltanaXI{Environment.NewLine}");
        var pivotBefore = File.ReadAllBytes(fixture.PivotIni);

        Assert.Throws<InvalidOperationException>(() => CreateService(junctions).Attach(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot));

        Assert.Equal(pivotBefore, File.ReadAllBytes(fixture.PivotIni));
        Assert.True((File.GetAttributes(friendlyLink) & FileAttributes.ReparsePoint) != 0);
        Assert.Equal("foreign", File.ReadAllText(foreignSentinel));
        junctions.RemoveLeaf(friendlyLink, foreignRoot);
    }

    [Fact]
    public void MovingToAnIndependentLocationPackRemovesTheOldSharedOverlay()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        var service = CreateService();
        service.Attach(fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot);
        var independentRoot = Path.Combine(
            _root, "library", "views", "generations", fixture.LocationId, "generation0002");
        var independentView = Path.Combine(independentRoot, "Texture Lab - AltanaXI");
        Directory.CreateDirectory(independentView);
        File.WriteAllText(Path.Combine(independentView, "independent-sentinel.txt"), "independent");

        var attachment = service.Attach(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, independentRoot);

        Assert.Equal(["server-base", "Texture Foundry - AltanaXI"],
            OverlayValues(File.ReadAllText(fixture.PivotIni)));
        Assert.False(Directory.Exists(Path.Combine(fixture.OverlayRoot, "Texture Foundry - Shared")));
        Assert.True(service.IsAttachedToGeneration(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, independentRoot));
        Assert.Equal("shared-sentinel", File.ReadAllText(fixture.SharedSentinel));

        service.Detach(attachment);
    }

    [Fact]
    public void DetachLocationRemovesFriendlyAndLegacyManagedOverlaysWithoutDeletingTargets()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        var junctions = new ManagedJunctionService();
        var legacyDelta = Path.Combine(fixture.OverlayRoot, "texture-lab-abcdefgh-delta-oldpack1");
        var friendlyShared = Path.Combine(fixture.OverlayRoot, "Texture Lab - Shared");
        junctions.Create(legacyDelta, Path.Combine(fixture.GenerationRoot, "Texture Lab - AltanaXI"));
        junctions.Create(friendlyShared, Path.Combine(fixture.GenerationRoot, "Texture Lab Upscale"));
        File.WriteAllText(fixture.PivotIni,
            $"[settings]{Environment.NewLine}root_path={fixture.OverlayRoot}{Environment.NewLine}" +
            $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}" +
            $"1={Path.GetFileName(legacyDelta)}{Environment.NewLine}2={Path.GetFileName(friendlyShared)}{Environment.NewLine}");

        var service = CreateService(junctions);
        Assert.True(service.HasManagedAttachment(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot));

        var removed = service.DetachLocation(
            fixture.LocationId,
            fixture.LocationName,
            fixture.GameRoot,
            Path.Combine(_root, "library", "views"));

        Assert.Equal(2, removed);
        Assert.Equal(["server-base"], OverlayValues(File.ReadAllText(fixture.PivotIni)));
        Assert.False(Directory.Exists(legacyDelta));
        Assert.False(Directory.Exists(friendlyShared));
        Assert.Equal("delta-sentinel", File.ReadAllText(fixture.DeltaSentinel));
        Assert.Equal("shared-sentinel", File.ReadAllText(fixture.SharedSentinel));
        Assert.Equal("outside-sentinel", File.ReadAllText(fixture.OutsideSentinel));
        Assert.False(service.HasManagedAttachment(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot));
    }

    [Fact]
    public void DetachRemovesConfigurationWhenOneManagedJunctionLeafIsAlreadyMissing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        var junctions = new ManagedJunctionService();
        var service = CreateService(junctions);
        var attachment = service.Attach(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot);
        junctions.RemoveLeaf(attachment.JunctionPaths[0], attachment.TargetPaths[0]);

        service.Detach(attachment);

        Assert.Equal(["server-base"], OverlayValues(File.ReadAllText(fixture.PivotIni)));
        Assert.All(attachment.JunctionPaths, path => Assert.False(Directory.Exists(path)));
        Assert.Equal("delta-sentinel", File.ReadAllText(fixture.DeltaSentinel));
        Assert.Equal("shared-sentinel", File.ReadAllText(fixture.SharedSentinel));
    }

    [Fact]
    public void DetachLocationRemovesStaleConfigurationWhenManagedJunctionLeavesAreMissing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        File.WriteAllText(fixture.PivotIni,
            $"[settings]{Environment.NewLine}root_path={fixture.OverlayRoot}{Environment.NewLine}" +
            $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}" +
            $"1=Texture Lab - AltanaXI{Environment.NewLine}2=Texture Lab - Shared{Environment.NewLine}");

        var service = CreateService();
        var removed = service.DetachLocation(
            fixture.LocationId,
            fixture.LocationName,
            fixture.GameRoot,
            Path.Combine(_root, "library", "views"));

        Assert.Equal(2, removed);
        Assert.Equal(["server-base"], OverlayValues(File.ReadAllText(fixture.PivotIni)));
        Assert.False(service.HasManagedAttachment(
            fixture.LocationId, fixture.LocationName, fixture.GameRoot));
        Assert.Equal("delta-sentinel", File.ReadAllText(fixture.DeltaSentinel));
        Assert.Equal("shared-sentinel", File.ReadAllText(fixture.SharedSentinel));
    }

    [Fact]
    public void LockContentionFailsBeforeAnyJunctionOrPivotMutation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var fixture = CreateFixture();
        var pivotBefore = File.ReadAllBytes(fixture.PivotIni);
        using (new FileStream(fixture.PivotIni + ".texturelab-federated.lock",
                   FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => CreateService().Attach(
                fixture.LocationId, fixture.LocationName, fixture.GameRoot, fixture.GenerationRoot));
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.OverlayRoot));
        Assert.Equal(pivotBefore, File.ReadAllBytes(fixture.PivotIni));
        Assert.Equal("outside-sentinel", File.ReadAllText(fixture.OutsideSentinel));
    }

    private Fixture CreateFixture()
    {
        var gameRoot = Path.Combine(_root, "client", "Game", "FINAL FANTASY XI");
        Directory.CreateDirectory(Path.Combine(gameRoot, "ROM"));
        var overlayRoot = Path.Combine(_root, "client", "Game", "overlays");
        Directory.CreateDirectory(overlayRoot);
        var pivotIni = Path.Combine(_root, "client", "Game", "config", "pivot", "pivot.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(pivotIni)!);
        File.WriteAllText(pivotIni,
            $"[settings]{Environment.NewLine}root_path={overlayRoot}{Environment.NewLine}" +
            $"[overlays]{Environment.NewLine}0=server-base{Environment.NewLine}");
        var generationRoot = Path.Combine(_root, "library", "views", "generations", "generation0001");
        var delta = Path.Combine(generationRoot, "Texture Lab - AltanaXI");
        var shared = Path.Combine(generationRoot, "Texture Lab Upscale");
        Directory.CreateDirectory(delta);
        Directory.CreateDirectory(shared);
        var deltaSentinel = Path.Combine(delta, "delta-sentinel.txt");
        var sharedSentinel = Path.Combine(shared, "shared-sentinel.txt");
        var outsideSentinel = Path.Combine(_root, "outside-sentinel.txt");
        File.WriteAllText(deltaSentinel, "delta-sentinel");
        File.WriteAllText(sharedSentinel, "shared-sentinel");
        File.WriteAllText(outsideSentinel, "outside-sentinel");
        return new Fixture(
            "abcdefgh12345678", "AltanaXI", gameRoot, overlayRoot, pivotIni, generationRoot,
            deltaSentinel, sharedSentinel, outsideSentinel);
    }

    private static FederatedAttachmentService CreateService(ManagedJunctionService? junctions = null) =>
        new(junctions, (_, _) => { });

    private static IReadOnlyList<string> OverlayValues(string text)
    {
        var inOverlays = false;
        var values = new List<string>();
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Trim().Equals("[overlays]", StringComparison.OrdinalIgnoreCase))
            {
                inOverlays = true;
                continue;
            }
            if (inOverlays && line.TrimStart().StartsWith('['))
            {
                break;
            }
            var equals = line.IndexOf('=');
            if (inOverlays && equals > 0 && int.TryParse(line[..equals], out _))
            {
                values.Add(line[(equals + 1)..].Trim());
            }
        }
        return values;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
        GC.SuppressFinalize(this);
    }

    private sealed record Fixture(
        string LocationId,
        string LocationName,
        string GameRoot,
        string OverlayRoot,
        string PivotIni,
        string GenerationRoot,
        string DeltaSentinel,
        string SharedSentinel,
        string OutsideSentinel);
}
