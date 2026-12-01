using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class ReviewCurationTests
{
    [Fact]
    public void ProjectSourcesPreferExactResearchedComparisons()
    {
        var project = new PackProject
        {
            Id = "review",
            Name = "Review",
            GameRootPath = Path.GetTempPath(),
            WorkspacePath = Path.GetTempPath(),
            Entries =
            [
                Entry("random", "ROM/300/1.DAT"),
                Entry("face", "ROM/27/87.DAT"),
                Entry("bastok", "ROM/1/35.DAT"),
            ],
        };

        var selected = ReviewCuration.SelectProjectSources(project, null, 2);

        Assert.Equal(["face", "bastok"], selected.Select(row => row.Entry.EntryId));
        Assert.Equal([5], selected[0].PreferredBlockIndices);
        Assert.StartsWith("Curated • Hume Male face", selected[0].Label);
    }

    [Fact]
    public void TextureSampleUsesExactBlocksThenRejectsUselessPlaceholders()
    {
        ReviewTextureCandidate[] candidates =
        [
            new("curated", 0, 5, 0, 128, 128, "tim hm_hed11", true, true),
            new("general", 100, 0, null, 512, 512, "dummy", true, true),
            new("general", 100, 1, null, 128, 128, "model stone wall", true, true),
            new("fallback", 101, 2, null, 768, 768, "model cloth", false, true),
        ];

        var selected = ReviewCuration.SelectTextures(candidates, 3);

        Assert.Equal(("curated", 5), (selected[0].SourceKey, selected[0].BlockIndex));
        Assert.Contains(selected, row => row.SourceKey == "general" && row.BlockIndex == 1);
        Assert.Contains(selected, row => row.SourceKey == "fallback" && row.BlockIndex == 2);
        Assert.DoesNotContain(selected, row => row.SourceKey == "general" && row.BlockIndex == 0);
    }

    private static PackEntry Entry(string id, string relativePath) => new()
    {
        EntryId = id,
        SourceDatPath = Path.Combine(Path.GetTempPath(), relativePath.Replace('/', Path.DirectorySeparatorChar)),
        SourceRelativePath = relativePath,
        SourceBytes = 1,
        SourceSha256 = new string('a', 64),
        WorkspacePath = Path.Combine(Path.GetTempPath(), id),
        AddedAtUtc = DateTimeOffset.UtcNow,
    };
}
