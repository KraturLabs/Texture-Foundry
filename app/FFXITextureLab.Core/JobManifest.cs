namespace FFXITextureLab.Core;

public enum JobStageStatus
{
    NotStarted,
    Ready,
    Running,
    Completed,
    Failed,
    Blocked,
}

public sealed class JobStageState
{
    public required string Name { get; init; }
    public JobStageStatus Status { get; set; }
    public string Summary { get; set; } = string.Empty;
    public DateTimeOffset? CompletedAtUtc { get; set; }
}

public sealed class JobManifest
{
    public int SchemaVersion { get; init; } = 1;
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string SourceDatPath { get; init; }
    public required string SourceRelativePath { get; init; }
    public required long SourceBytes { get; init; }
    public required string SourceSha256 { get; init; }
    public required string GameRootPath { get; init; }
    public required string WorkspacePath { get; init; }
    public string EnhancementPolicy { get; init; } = EnhancementPolicies.Default;
    public bool IsWorldArea { get; init; }
    public bool IsFurnitureOrWorldObject { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public string CurrentStage { get; set; } = "Analyze";
    public string? AnalysisReportPath { get; set; }
    public string? ProcessReportPath { get; set; }
    public string? ReviewGalleryPath { get; set; }
    public string? ReviewDecisionsPath { get; set; }
    public string? BuildReportPath { get; set; }
    public string? BuiltPackRoot { get; set; }
    public string? BuiltVariant { get; set; }
    public string? InstallReportPath { get; set; }
    public string? InstalledPackRoot { get; set; }
    public string? InstalledOverlayName { get; set; }
    public bool InstalledActive { get; set; }
    public string? LastError { get; set; }
    /// <summary>Scan-authoritative texture actions that must remain original during Build.</summary>
    public List<PendingTextureIntent> PendingTextureIntents { get; init; } = [];
    /// <summary>Ephemeral hints used only by a curated appearance-preview manifest snapshot.</summary>
    public int? PreviewPriority { get; set; }
    public List<int>? PreviewBlockIndices { get; set; }
    public List<string>? PreviewTextureNames { get; set; }
    public List<JobStageState> Stages { get; init; } = [];
}
