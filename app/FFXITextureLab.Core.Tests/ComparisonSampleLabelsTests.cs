using System.Text.Json.Nodes;
using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class ComparisonSampleLabelsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ffxi-comparison-labels-{Guid.NewGuid():N}");

    [Theory]
    [InlineData("playable-race-section", "Base character", "playable-race", "Hume", "Hume · Base character")]
    [InlineData("zone-scenery", "Metalworks", "region", "Republic of Bastok", "Republic of Bastok · Metalworks")]
    [InlineData("playable-race", "Hume", "family", "Playable characters", "Hume")]
    [InlineData("equipment-slot", "Range equipment appearances", "family", "Equipment", "Range equipment appearances")]
    [InlineData("identity", "NPCs and monsters", "family", "NPCs and monsters", "NPCs and monsters")]
    [InlineData("unclassified-dat", "32/65.DAT", "unclassified-bank", "ROM", "Unclassified")]
    [InlineData("region", "Republic of Bastok", null, null, "Republic of Bastok")]
    [InlineData(null, null, null, null, "")]
    public void SampleCategoryNamesTheSelectGroup(
        string? nodeKind, string? nodeLabel, string? parentKind, string? parentLabel, string expected)
    {
        Assert.Equal(expected, FederatedLibrary.SampleCategoryLabel(nodeKind, nodeLabel, parentKind, parentLabel));
    }

    [Fact]
    public void ApplyLabelsEachSampleBySourceDatAndLeavesOthersAlone()
    {
        Directory.CreateDirectory(_root);
        var report = Path.Combine(_root, "review-report.json");
        File.WriteAllText(report, new JsonObject
        {
            ["selected_variant"] = "4x",
            ["textures"] = new JsonArray(
                Texture("tim hm_hed11 · ROM/32/65.DAT"),
                Texture("model wall01 · ROM/1/37.DAT"),
                Texture("tim other · ROM/9/9.DAT")),
        }.ToJsonString());

        var labelled = ComparisonSampleLabels.Apply(report,
        [
            Source("ROM/32/65.DAT", "Hume · Base character"),
            Source("rom\\1\\37.dat", "Republic of Bastok · Metalworks"),
            Source("ROM/5/5.DAT", ""),
        ]);

        Assert.Equal(2, labelled);
        var textures = JsonNode.Parse(File.ReadAllText(report))!["textures"]!.AsArray();
        Assert.Equal("Hume · Base character", textures[0]!["sample_category"]!.GetValue<string>());
        Assert.Equal("Republic of Bastok · Metalworks", textures[1]!["sample_category"]!.GetValue<string>());
        Assert.Null(textures[2]!["sample_category"]);
        Assert.Equal("unclassified", textures[0]!["asset_class"]!.GetValue<string>());
    }

    [Fact]
    public void ApplyWithoutCategoriesDoesNotRewriteTheReport()
    {
        Directory.CreateDirectory(_root);
        var report = Path.Combine(_root, "review-report.json");
        File.WriteAllText(report, "{\"textures\":[]}");
        var before = File.GetLastWriteTimeUtc(report);

        Assert.Equal(0, ComparisonSampleLabels.Apply(report, [Source("ROM/32/65.DAT", "")]));
        Assert.Equal("{\"textures\":[]}", File.ReadAllText(report));
        Assert.Equal(before, File.GetLastWriteTimeUtc(report));
    }

    private static JsonObject Texture(string name) => new()
    {
        ["texture_name"] = name,
        ["asset_class"] = "unclassified",
    };

    private static RepresentativeSource Source(string relativePath, string category) =>
        new("location", "Game", relativePath, Path.Combine("C:\\Game", relativePath), false, false)
        {
            SampleCategory = category,
        };

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
        GC.SuppressFinalize(this);
    }
}
