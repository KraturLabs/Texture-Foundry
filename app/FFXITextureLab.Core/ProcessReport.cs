using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public sealed class ProcessReport
{
    public const string RefinedFourXRecipe = "routed-pbrify-v4-hdcube3-texturedat2-50-50-v1";

    [JsonPropertyName("selected_variant")]
    public string? SelectedVariant { get; init; }

    [JsonPropertyName("restoration_recipe")]
    public string RestorationRecipe { get; init; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("eligible_texture_count")]
    public int EligibleTextureCount { get; init; }

    [JsonPropertyName("completed_texture_count")]
    public int CompletedTextureCount { get; init; }

    [JsonPropertyName("new_clean_count")]
    public int NewCleanCount { get; init; }

    [JsonPropertyName("cache_hit_count")]
    public int CacheHitCount { get; init; }

    [JsonPropertyName("resume_count")]
    public int ResumeCount { get; init; }

    [JsonPropertyName("new_refine_count")]
    public int NewRefineCount { get; init; }

    [JsonIgnore]
    public bool PerformedNewGpuWork => NewCleanCount > 0 || NewRefineCount > 0;

    [JsonPropertyName("gallery")]
    public string? Gallery { get; init; }

    [JsonPropertyName("status_summary")]
    public string StatusSummary { get; init; } = string.Empty;

    [JsonPropertyName("review_report")]
    public string? ReviewReport { get; init; }

    [JsonPropertyName("policy_routing")]
    public PolicyRoutingSummary? PolicyRouting { get; init; }

    [JsonPropertyName("textures")]
    public List<ProcessTexture> Textures { get; init; } = [];
}

public sealed class ProcessTexture
{
    [JsonPropertyName("block_index")]
    public int BlockIndex { get; init; }

    [JsonPropertyName("texture_name")]
    public string TextureName { get; init; } = string.Empty;

    [JsonPropertyName("prepared_3x")]
    public string Prepared3x { get; init; } = string.Empty;

    [JsonPropertyName("prepared_3x_sha256")]
    public string Prepared3xSha256 { get; init; } = string.Empty;

    [JsonPropertyName("selected_output")]
    public string SelectedOutput { get; init; } = string.Empty;

    [JsonPropertyName("selected_output_sha256")]
    public string SelectedOutputSha256 { get; init; } = string.Empty;

    [JsonPropertyName("selected_actual_scale")]
    public int? SelectedActualScale { get; init; }

    [JsonPropertyName("asset_class")]
    public string AssetClass { get; init; } = string.Empty;

    [JsonPropertyName("policy_id")]
    public string PolicyId { get; init; } = string.Empty;

    [JsonPropertyName("policy_version")]
    public int? PolicyVersion { get; init; }

    [JsonPropertyName("policy_label")]
    public string PolicyLabel { get; init; } = string.Empty;

    [JsonPropertyName("policy_reason")]
    public string PolicyReason { get; init; } = string.Empty;

    [JsonPropertyName("creative_enabled")]
    public bool CreativeEnabled { get; init; }

    [JsonPropertyName("texture_treatment")]
    public string TextureTreatment { get; init; } = string.Empty;

    [JsonPropertyName("texture_treatment_reason")]
    public string TextureTreatmentReason { get; init; } = string.Empty;
}

public sealed class AppearancePreviewReport
{
    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("sample_count")]
    public int SampleCount { get; init; }

    [JsonPropertyName("new_clean_count")]
    public int NewCleanCount { get; init; }

    [JsonPropertyName("cache_hit_count")]
    public int CacheHitCount { get; init; }

    [JsonPropertyName("gallery")]
    public string Gallery { get; init; } = string.Empty;

    [JsonPropertyName("review_report")]
    public string ReviewReport { get; init; } = string.Empty;
}
