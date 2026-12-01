using FFXITextureLab.Core;
using System.Text.Json;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class CoreContractTests
{
    [Fact]
    public void PolicyRoutingReportsRemainOptionalButDeserializeFullProvenance()
    {
        const string analysisJson = """
            {
              "analysis_succeeded": true,
              "process_allowed": true,
              "counts": { "recognized_textures": 2, "eligible": 1, "protected": 1 },
              "policy_routing": {
                "profile_set_id": "ffxi-restoration-foundation",
                "profile_set_version": 1,
                "profile_set_sha256": "abc",
                "action_counts": { "enhance": 1, "keep-original": 1 },
                "asset_class_counts": { "zone-material": 1, "effects-particles": 1 },
                "profile_counts": { "faithful-zone-material": 1 },
                "profile_labels": { "faithful-zone-material": "Faithful restoration" },
                "creative_enabled": false
              }
            }
            """;
        const string reviewJson = """
            {
              "textures": [{
                "block_index": 4,
                "texture_name": "model wall",
                "asset_class": "zone-material",
                "policy_id": "faithful-zone-material",
                "policy_version": 1,
                "policy_label": "Faithful restoration",
                "policy_reason": "Proven route",
                "creative_enabled": false
              }]
            }
            """;

        var analysis = JsonSerializer.Deserialize<AnalysisReport>(analysisJson);
        var review = JsonSerializer.Deserialize<ReviewReport>(reviewJson);

        Assert.NotNull(analysis?.PolicyRouting);
        Assert.Equal(1, analysis.PolicyRouting.ActionCounts["enhance"]);
        Assert.False(analysis.PolicyRouting.CreativeEnabled);
        Assert.Equal("zone-material", review?.Textures.Single().AssetClass);
        Assert.Equal("Faithful restoration", review?.Textures.Single().PolicyLabel);

        var legacy = JsonSerializer.Deserialize<AnalysisReport>(
            "{\"analysis_succeeded\":true,\"counts\":{}}"
        );
        Assert.Null(legacy?.PolicyRouting);
    }

    [Theory]
    [InlineData(false, 2, BuildVariants.Standard2X)]
    [InlineData(true, 2, BuildVariants.Enhanced2X)]
    [InlineData(false, 3, BuildVariants.Standard3X)]
    [InlineData(true, 3, BuildVariants.Enhanced3X)]
    [InlineData(false, 4, BuildVariants.Standard4X)]
    [InlineData(true, 4, BuildVariants.Enhanced4X)]
    public void AppearanceMappingUsesKnownVariants(bool enhanced, int scale, string expected)
    {
        var variant = BuildVariants.FromAppearance(enhanced, scale);

        Assert.Equal(expected, variant);
        Assert.True(BuildVariants.IsKnown(variant));
        Assert.Equal(scale, BuildVariants.RequestedScale(variant));
        Assert.Equal(enhanced, BuildVariants.IsEnhancedColor(variant));
    }

    [Theory]
    [InlineData(BuildVariants.Standard2X, 2, "2x / Standard Color")]
    [InlineData(BuildVariants.Enhanced2X, 2, "2x / Enhanced Color")]
    [InlineData(BuildVariants.Standard3X, 3, "3x / Standard Color")]
    [InlineData(BuildVariants.Enhanced3X, 3, "3x / Enhanced Color")]
    [InlineData(BuildVariants.Standard4X, 4, "4x Double / Standard Color")]
    [InlineData(BuildVariants.Enhanced4X, 4, "4x Double / Enhanced Color")]
    [InlineData(BuildVariants.Standard4XSinglePass, 4, "4x / Standard Color")]
    [InlineData(BuildVariants.Enhanced4XSinglePass, 4, "4x / Enhanced Color")]
    public void RequestedScaleAndFriendlyNamesCoverEveryVariant(string variant, int scale, string friendly)
    {
        Assert.Equal(scale, BuildVariants.RequestedScale(variant));
        Assert.Equal(friendly, BuildVariants.FriendlyName(variant));
        Assert.Equal(scale == 3, BuildVariants.IsThreeX(variant));
        Assert.Equal(scale == 4, BuildVariants.IsFourX(variant));
    }

    [Theory]
    [InlineData(false, BuildVariants.Standard4XSinglePass)]
    [InlineData(true, BuildVariants.Enhanced4XSinglePass)]
    public void RegularFourXUsesDistinctIdentity(bool enhanced, string expected)
    {
        var variant = BuildVariants.FromAppearance(enhanced, 4, doublePassFourX: false);

        Assert.Equal(expected, variant);
        Assert.True(BuildVariants.IsSinglePassFourX(variant));
        Assert.False(BuildVariants.IsDoublePassFourX(variant));
        Assert.True(BuildVariants.IsDoublePassFourX(BuildVariants.FromAppearance(enhanced, 4)));
    }

    [Fact]
    public void UnknownScaleAndVariantFailClosed()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BuildVariants.FromAppearance(false, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => BuildVariants.FromAppearance(true, 1));
        Assert.Throws<ArgumentException>(() => BuildVariants.RequestedScale("invented-variant"));
        Assert.Throws<ArgumentException>(() => BuildVariants.RequestedScale("palette-5x"));
        Assert.False(BuildVariants.IsKnown("invented-variant"));
        Assert.False(BuildVariants.TryRequestedScale("invented-variant", out var scale));
        Assert.Equal(BuildVariants.DefaultScale, scale);
        Assert.Equal(4, BuildVariants.DefaultScale);
        Assert.Equal("2x — lower footprint", BuildVariants.ScaleLabel2X);
        Assert.Equal("3x — balanced", BuildVariants.ScaleLabel3X);
        Assert.Equal(
            "Refined up to 4x — maximum detail; uses a lower scale where required",
            BuildVariants.ScaleLabel4X);
        Assert.Equal(3, BuildVariants.ParseScaleTag("3"));
        Assert.False(BuildVariants.TryParseScaleTag("9", out _));
    }

    [Fact]
    public void ReviewComparisonHidesImpossibleScalesButKeepsValidThreeX()
    {
        Assert.Equal(
            ReviewComparison.OriginalVs2X,
            ReviewComparison.InitialKey(2, threeXAvailable: true, fourXAvailable: true));
        Assert.Equal(
            ReviewComparison.OriginalVs3X,
            ReviewComparison.InitialKey(3, threeXAvailable: true, fourXAvailable: false));
        Assert.Equal(
            ReviewComparison.OriginalVs2X,
            ReviewComparison.InitialKey(4, threeXAvailable: true, fourXAvailable: false));
        Assert.Equal(
            ReviewComparison.OriginalVs4XSinglePass,
            ReviewComparison.InitialKey(4, threeXAvailable: true, fourXAvailable: true));
        Assert.True(ReviewComparison.IsVisible(ReviewComparison.OriginalVs3X, true, false, false));
        Assert.False(ReviewComparison.IsVisible(ReviewComparison.OriginalVs4X, true, true, false));
        Assert.False(ReviewComparison.IsVisible(ReviewComparison.OriginalVs4XSinglePass, true, false, true));
        Assert.False(ReviewComparison.IsVisible(ReviewComparison.TwoXVs4X, true, true, false));
        Assert.False(ReviewComparison.IsVisible(ReviewComparison.OriginalVs3X, false, true, true));
        var described = ReviewComparison.Describe(ReviewComparison.OriginalVs3X, enhancedColor: true);
        Assert.Equal("Original", described.LeftLabel);
        Assert.Equal("Enhanced Color 3x", described.RightLabel);
    }

    [Fact]
    public void ReviewReportDeserializesOrdinaryFourXPreviewPaths()
    {
        const string json = """
            {"textures":[{
              "palette_locked_4x_single_preview":"standard-single.png",
              "color_pop_4x_single_preview":"enhanced-single.png"
            }]}
            """;

        var texture = JsonSerializer.Deserialize<ReviewReport>(json)!.Textures.Single();

        Assert.Equal("standard-single.png", texture.PaletteLocked4xSinglePreview);
        Assert.Equal("enhanced-single.png", texture.ColorPop4xSinglePreview);
    }

    [Fact]
    public void ReviewComparisonDistinguishesOrdinaryAndDoublePassFourX()
    {
        var texture = new ReviewTexture
        {
            OriginalPreview = "original.png",
            PaletteLocked4xSinglePreview = "standard-single.png",
            ColorPop4xSinglePreview = "enhanced-single.png",
            PaletteLocked4xPreview = "standard-double.png",
            ColorPop4xPreview = "enhanced-double.png",
        };

        var ordinary = ReviewComparison.Describe(ReviewComparison.OriginalVs4XSinglePass, enhancedColor: false);
        var doublePass = ReviewComparison.Describe(ReviewComparison.OriginalVs4X, enhancedColor: true);
        var direct = ReviewComparison.Describe(ReviewComparison.FourXVsFourXDoublePass, enhancedColor: false);

        Assert.Equal(ReviewPreviewIdentity.FourX, ordinary.RightPreview);
        Assert.Equal("Standard Color 4x", ordinary.RightLabel);
        Assert.Equal("standard-single.png", ReviewComparison.PreviewPath(texture, false, ordinary.RightPreview));
        Assert.Equal(ReviewPreviewIdentity.FourXDoublePass, doublePass.RightPreview);
        Assert.Equal("Enhanced Color 4x Double", doublePass.RightLabel);
        Assert.Equal("enhanced-double.png", ReviewComparison.PreviewPath(texture, true, doublePass.RightPreview));
        Assert.Equal(ReviewPreviewIdentity.FourX, direct.LeftPreview);
        Assert.Equal(ReviewPreviewIdentity.FourXDoublePass, direct.RightPreview);
        Assert.Equal("Standard Color 4x", direct.LeftLabel);
        Assert.Equal("Standard Color 4x Double", direct.RightLabel);
        Assert.Equal("standard-single.png", ReviewComparison.PreviewPath(texture, false, direct.LeftPreview));
        Assert.Equal("standard-double.png", ReviewComparison.PreviewPath(texture, false, direct.RightPreview));
        Assert.True(ReviewComparison.IsVisible(
            ReviewComparison.FourXVsFourXDoublePass,
            threeXAvailable: false,
            ordinaryFourXAvailable: true,
            fourXDoublePassAvailable: true));
        Assert.False(ReviewComparison.IsVisible(
            ReviewComparison.FourXVsFourXDoublePass,
            threeXAvailable: false,
            ordinaryFourXAvailable: false,
            fourXDoublePassAvailable: true));
        Assert.False(ReviewComparison.IsVisible(
            ReviewComparison.FourXVsFourXDoublePass,
            threeXAvailable: false,
            ordinaryFourXAvailable: true,
            fourXDoublePassAvailable: false));
    }

    [Fact]
    public void TextureLimitRejectsUnsupportedOrOversizedReplacement()
    {
        Assert.True(TextureBuildLimits.ReplacementFits(512, 1024, "DXT3", 2));
        Assert.True(TextureBuildLimits.SupportsThreeX(512, 1024, "DXT3"));
        Assert.False(TextureBuildLimits.SupportsFourX(512, 1024, "DXT3"));
        Assert.False(TextureBuildLimits.ReplacementFits(128, 128, "RGBA8", 2));
        Assert.False(TextureBuildLimits.ReplacementFits(0, 128, "DXT3", 2));
        Assert.True(TextureBuildLimits.SupportsScale(128, 128, "DXT3", 3));
    }

    [Fact]
    public void PathGuardRejectsPathOutsideRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ffxi-path-guard-{Guid.NewGuid():N}");
        var outside = Path.Combine(root, "..", "outside.dat");

        Assert.Throws<InvalidOperationException>(() =>
            PathGuard.EnsureInside(outside, root, "outside"));
    }

    [Fact]
    public void PortableRelativePathRejectsTraversalRootedAndStreams()
    {
        Assert.Equal("ROM/1/35.DAT", PortableProjectTransfer.NormalizePortableRelativePath("ROM\\1\\35.DAT"));
        Assert.Throws<InvalidDataException>(() => PortableProjectTransfer.NormalizePortableRelativePath("../35.DAT"));
        Assert.Throws<InvalidDataException>(() => PortableProjectTransfer.NormalizePortableRelativePath("C:/35.DAT"));
        Assert.Throws<InvalidDataException>(() => PortableProjectTransfer.NormalizePortableRelativePath("ROM/1/35.DAT:stream"));
    }

    [Fact]
    public void ImportedNameCollisionIsDeterministic()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "My pack",
            "My pack (imported)",
        };

        Assert.Equal("My pack (imported 2)", PortableProjectTransfer.ResolveImportName("My pack", names));
    }

    [Fact]
    public void BatchProgressCadenceCoalescesOnlyExactDuplicates()
    {
        var cadence = new WorkerProgressCadence(TimeSpan.FromMilliseconds(100));
        var start = DateTimeOffset.UtcNow;

        Assert.True(cadence.ShouldPublish(
            "batch-progress", "dat-start", 0, 16, "ROM/1/34.DAT", start));
        Assert.False(cadence.ShouldPublish(
            "batch-progress", "dat-start", 0, 16, "ROM/1/34.DAT", start.AddMilliseconds(20)));

        Assert.True(cadence.ShouldPublish(
            "item-progress", "prepare", 2, 100, null, start.AddMilliseconds(30)));
        Assert.True(cadence.ShouldPublish(
            "batch-progress", "dat-complete", 1, 16, "ROM/1/34.DAT", start.AddMilliseconds(40)));
        Assert.True(cadence.ShouldPublish(
            "batch-progress", "dat-start", 1, 16, "ROM/1/35.DAT", start.AddMilliseconds(41)));

        Assert.False(cadence.ShouldPublish(
            "batch-progress", "dat-start", 1, 16, "ROM/1/35.DAT", start.AddMilliseconds(50)));
        Assert.True(cadence.ShouldPublish(
            "batch-progress", "dat-start", 1, 16, "ROM/1/35.DAT", start.AddMilliseconds(141)));
        Assert.True(cadence.ShouldPublish(
            "batch-progress", "dat-complete", 16, 16, "ROM/1/99.DAT", start.AddMilliseconds(142)));
        Assert.True(cadence.ShouldPublish(
            "error", null, null, null, null, start.AddMilliseconds(143)));
    }
}
