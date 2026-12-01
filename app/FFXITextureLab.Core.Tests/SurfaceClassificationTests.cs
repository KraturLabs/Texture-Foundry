using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class SurfaceClassificationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"ffxi-surface-classification-{Guid.NewGuid():N}");

    [Fact]
    public void HumanClassificationsAreHashBoundResumableAndReplaceOnlyTheirOwnBlock()
    {
        var (project, entry) = Fixture();
        var store = new SurfaceClassificationStore();

        store.Set(project, entry, 4, "model floor", SurfaceClass.DirtGround, "Packed earth");
        var changed = store.Set(project, entry, 4, "model floor", SurfaceClass.StoneBrick, "Cobblestone");
        store.Set(project, entry, 5, "model wall", SurfaceClass.OtherSurface, string.Empty);

        var loaded = store.Load(project);
        Assert.Equal(2, loaded.Records.Count);
        Assert.Equal(SurfaceClass.StoneBrick, store.Find(changed, entry, 4)?.Classification);
        Assert.Equal("Cobblestone", store.Find(loaded, entry, 4)?.Note);
        Assert.Equal("human-review", store.Find(loaded, entry, 5)?.ClassificationSource);
        Assert.True(File.Exists(store.CorpusPath(project)));
    }

    [Fact]
    public void CorruptDuplicateAndSourceDriftedCorpusFailsClosed()
    {
        var (project, entry) = Fixture();
        var store = new SurfaceClassificationStore();
        store.Set(project, entry, 4, "model floor", SurfaceClass.DirtGround, null);
        var path = store.CorpusPath(project);
        var original = File.ReadAllText(path);

        File.WriteAllText(path, "{broken");
        Assert.Throws<InvalidDataException>(() => store.Load(project));

        File.WriteAllText(path, original.Replace(entry.SourceSha256.ToLowerInvariant(), new string('a', 64)));
        Assert.Throws<InvalidDataException>(() => store.Load(project));
    }

    [Fact]
    public void RemovedEntriesRemainAsHistoricalHashBoundEvidence()
    {
        var (project, entry) = Fixture();
        var store = new SurfaceClassificationStore();
        store.Set(project, entry, 4, "model floor", SurfaceClass.Wood, null);

        project.Entries.Clear();

        Assert.Single(store.Load(project).Records);
    }

    private (PackProject Project, PackEntry Entry) Fixture()
    {
        Directory.CreateDirectory(_root);
        var entry = new PackEntry
        {
            EntryId = "entry-1",
            SourceDatPath = Path.Combine(_root, "ROM", "1", "35.DAT"),
            SourceRelativePath = "ROM/1/35.DAT",
            SourceBytes = 100,
            SourceSha256 = new string('1', 64),
            WorkspacePath = Path.Combine(_root, "entries", "entry-1"),
            AddedAtUtc = DateTimeOffset.UtcNow,
        };
        var project = new PackProject
        {
            Id = "project-1",
            Name = "Surface corpus",
            GameRootPath = _root,
            WorkspacePath = _root,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Entries = [entry],
        };
        return (project, entry);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
