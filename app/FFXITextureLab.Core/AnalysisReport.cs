using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public sealed class AnalysisReport
{
    [JsonPropertyName("analysis_succeeded")]
    public bool AnalysisSucceeded { get; init; }

    [JsonPropertyName("process_allowed")]
    public bool ProcessAllowed { get; init; }

    [JsonPropertyName("layout")]
    public string Layout { get; init; } = "unknown";

    [JsonPropertyName("status_summary")]
    public string StatusSummary { get; init; } = string.Empty;

    [JsonPropertyName("counts")]
    public AnalysisCounts Counts { get; init; } = new();

    [JsonPropertyName("contact_sheet")]
    public string? ContactSheet { get; init; }

    [JsonPropertyName("policy_routing")]
    public PolicyRoutingSummary? PolicyRouting { get; init; }
}

public sealed class PolicyRoutingSummary
{
    [JsonPropertyName("profile_set_id")]
    public string ProfileSetId { get; init; } = string.Empty;

    [JsonPropertyName("profile_set_version")]
    public int ProfileSetVersion { get; init; }

    [JsonPropertyName("profile_set_sha256")]
    public string ProfileSetSha256 { get; init; } = string.Empty;

    [JsonPropertyName("action_counts")]
    public Dictionary<string, int> ActionCounts { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("asset_class_counts")]
    public Dictionary<string, int> AssetClassCounts { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("profile_counts")]
    public Dictionary<string, int> ProfileCounts { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("profile_labels")]
    public Dictionary<string, string> ProfileLabels { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("creative_enabled")]
    public bool CreativeEnabled { get; init; }
}

public sealed class AnalysisCounts
{
    [JsonPropertyName("recognized_textures")]
    public int RecognizedTextures { get; init; }

    [JsonPropertyName("eligible")]
    public int Eligible { get; init; }

    [JsonPropertyName("protected")]
    public int Protected { get; init; }

    [JsonPropertyName("ignored_original")]
    public int IgnoredOriginal { get; init; }

    [JsonPropertyName("unsupported_processing")]
    public int UnsupportedProcessing { get; init; }

    [JsonPropertyName("opaque_files")]
    public int OpaqueFiles { get; init; }

    [JsonPropertyName("standalone_png_files")]
    public int StandalonePngFiles { get; init; }

    [JsonPropertyName("failures")]
    public int Failures { get; init; }
}
