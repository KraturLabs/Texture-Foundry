using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public sealed class BuildReport
{
    [JsonPropertyName("policy_mode")]
    public string PolicyMode { get; init; } = string.Empty;
    [JsonPropertyName("policy_profile_sha256")]
    public string? PolicyProfileSha256 { get; init; }

    [JsonPropertyName("source_sha256")]
    public string SourceSha256 { get; init; } = string.Empty;
    [JsonPropertyName("source_sha256_after_build")]
    public string SourceSha256AfterBuild { get; init; } = string.Empty;
    [JsonPropertyName("source_hash_matches")]
    public bool SourceHashMatches { get; init; }
    [JsonPropertyName("source_size")]
    public long SourceSize { get; init; }
    [JsonPropertyName("source_mtime_ns")]
    public long SourceMtimeNs { get; init; }
    [JsonPropertyName("source_relative_path")]
    public string SourceRelativePath { get; init; } = string.Empty;
    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("variant")]
    public string Variant { get; init; } = string.Empty;

    [JsonPropertyName("scale")]
    public int Scale { get; init; }

    [JsonPropertyName("treatment")]
    public string Treatment { get; init; } = string.Empty;

    [JsonPropertyName("restoration_recipe")]
    public string RestorationRecipe { get; init; } = string.Empty;

    /// <summary>How DXT3 alpha was enlarged (GitHub #13). Absent in reports written before the transparency fix,
    /// whose textures enlarged the original's checkerboard dither; those are redone.</summary>
    public const string CurrentAlphaRecipe = "dxt3-dither-aware-v1";

    [JsonPropertyName("alpha_recipe")]
    public string? AlphaRecipe { get; init; }

    /// <summary>The Environment / Everything Else model recipes the Process step ran. Absent in
    /// reports written before recipes existed, which means the Default configuration.</summary>
    [JsonPropertyName("model_recipe_id")]
    public string? ModelRecipeId { get; init; }

    [JsonPropertyName("included_texture_count")]
    public int IncludedTextureCount { get; init; }

    [JsonPropertyName("excluded_texture_count")]
    public int ExcludedTextureCount { get; init; }

    [JsonPropertyName("fallback_texture_count")]
    public int FallbackTextureCount { get; init; }

    [JsonPropertyName("pack_name")]
    public string PackName { get; init; } = string.Empty;

    [JsonPropertyName("pack_root")]
    public string PackRoot { get; init; } = string.Empty;

    [JsonPropertyName("output_dat")]
    public string OutputDat { get; init; } = string.Empty;

    [JsonPropertyName("output_bytes")]
    public long OutputBytes { get; init; }

    [JsonPropertyName("output_sha256")]
    public string OutputSha256 { get; init; } = string.Empty;

    [JsonPropertyName("validation_passed")]
    public bool ValidationPassed { get; init; }

    [JsonPropertyName("validation")]
    public BuildValidation Validation { get; init; } = new();

    [JsonPropertyName("status_summary")]
    public string StatusSummary { get; init; } = string.Empty;
}

public sealed class BuildValidation
{
    [JsonPropertyName("untouched_blocks_byte_exact")]
    public bool UntouchedBlocksByteExact { get; init; }

    [JsonPropertyName("gate_zero_b_passed")]
    public bool GateZeroBPassed { get; init; }

    [JsonPropertyName("alpha_exact_after_quantization")]
    public bool AlphaExactAfterQuantization { get; init; }

    [JsonPropertyName("all_replacements_single_mip")]
    public bool AllReplacementsSingleMip { get; init; }

    [JsonPropertyName("decoded_replacement_count")]
    public int DecodedReplacementCount { get; init; }

    [JsonPropertyName("post_write_texture_count")]
    public int PostWriteTextureCount { get; init; }
}
