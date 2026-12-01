using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public sealed class ReviewReport
{
    [JsonPropertyName("selected_variant")]
    public string? SelectedVariant { get; init; }

    [JsonPropertyName("color_pop_amount")]
    public double ColorPopAmount { get; init; }

    [JsonPropertyName("textures")]
    public List<ReviewTexture> Textures { get; init; } = [];
}

public sealed class ReviewTexture
{
    [JsonPropertyName("left_recipe_preview")]
    public string LeftRecipePreview { get; init; } = string.Empty;
    [JsonPropertyName("right_recipe_preview")]
    public string RightRecipePreview { get; init; } = string.Empty;
    [JsonPropertyName("sample_label")]
    public string SampleLabel { get; init; } = string.Empty;
    [JsonPropertyName("sample_category")]
    public string SampleCategory { get; init; } = string.Empty;
    [JsonPropertyName("block_index")]
    public int BlockIndex { get; init; }

    [JsonPropertyName("texture_name")]
    public string TextureName { get; init; } = string.Empty;

    [JsonPropertyName("texture_format")]
    public string TextureFormat { get; init; } = string.Empty;

    [JsonPropertyName("source_width")]
    public int SourceWidth { get; init; }

    [JsonPropertyName("source_height")]
    public int SourceHeight { get; init; }

    [JsonPropertyName("asset_class")]
    public string AssetClass { get; init; } = string.Empty;

    [JsonPropertyName("classification_source")]
    public string ClassificationSource { get; init; } = string.Empty;

    [JsonPropertyName("classification_confidence")]
    public string ClassificationConfidence { get; init; } = string.Empty;

    [JsonPropertyName("policy_id")]
    public string PolicyId { get; init; } = string.Empty;

    [JsonPropertyName("policy_version")]
    public int? PolicyVersion { get; init; }

    [JsonPropertyName("policy_label")]
    public string PolicyLabel { get; init; } = string.Empty;

    [JsonPropertyName("policy_action")]
    public string PolicyAction { get; init; } = string.Empty;

    [JsonPropertyName("policy_reason")]
    public string PolicyReason { get; init; } = string.Empty;

    [JsonPropertyName("creative_enabled")]
    public bool CreativeEnabled { get; init; }

    [JsonPropertyName("four_x_supported")]
    public bool? FourXSupported { get; init; }

    [JsonPropertyName("three_x_supported")]
    public bool? ThreeXSupported { get; init; }

    [JsonPropertyName("actual_scale")]
    public int? ActualScale { get; init; }

    [JsonPropertyName("materialized_scale")]
    public int? MaterializedScale { get; init; }

    [JsonPropertyName("selected_preview")]
    public string SelectedPreview { get; init; } = string.Empty;

    [JsonPropertyName("current_3x")]
    public string Current3x { get; init; } = string.Empty;

    [JsonPropertyName("palette_locked_3x")]
    public string PaletteLocked3x { get; init; } = string.Empty;

    [JsonPropertyName("color_pop_3x")]
    public string ColorPop3x { get; init; } = string.Empty;

    [JsonPropertyName("original_preview")]
    public string OriginalPreview { get; init; } = string.Empty;

    [JsonPropertyName("palette_locked_preview")]
    public string PaletteLockedPreview { get; init; } = string.Empty;

    [JsonPropertyName("color_pop_preview")]
    public string ColorPopPreview { get; init; } = string.Empty;

    [JsonPropertyName("palette_locked_3x_preview")]
    public string PaletteLocked3xPreview { get; init; } = string.Empty;

    [JsonPropertyName("color_pop_3x_preview")]
    public string ColorPop3xPreview { get; init; } = string.Empty;

    [JsonPropertyName("palette_locked_4x_preview")]
    public string PaletteLocked4xPreview { get; init; } = string.Empty;

    [JsonPropertyName("color_pop_4x_preview")]
    public string ColorPop4xPreview { get; init; } = string.Empty;

    [JsonPropertyName("palette_locked_4x_single_preview")]
    public string PaletteLocked4xSinglePreview { get; init; } = string.Empty;

    [JsonPropertyName("color_pop_4x_single_preview")]
    public string ColorPop4xSinglePreview { get; init; } = string.Empty;
}
