namespace FFXITextureLab.Core;

public enum SourceFreshnessStatus
{
    Unknown,
    Current,
    Missing,
    Changed,
}

public sealed class PackProject
{
    /// <summary>Schema 2 added collection intent. Schema 1 projects load unchanged and are migrated on read.</summary>
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string GameRootPath { get; set; }
    public required string WorkspacePath { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public bool IsArchived { get; set; }
    public List<PackEntry> Entries { get; init; } = [];

    /// <summary>Chosen catalog collections. Effective membership is these plus manual entries.</summary>
    public List<PackCollectionSelection> Collections { get; init; } = [];
    public string? ApprovedVariant { get; set; }
    public DateTimeOffset? ApprovedAtUtc { get; set; }
    public string? BuildVariant { get; set; }
    public string? BuildReportPath { get; set; }
    public string? BuiltPackRoot { get; set; }
    public string? InstallReportPath { get; set; }
    public string? InstalledPackRoot { get; set; }
    public string? InstalledOverlayName { get; set; }
    public bool InstalledActive { get; set; }
    public string? ImportedPortableId { get; set; }
    public string? ImportedHistoricalAppearance { get; set; }
    public string? LastError { get; set; }
    public string? LastBuildError { get; set; }
    public string? LastInstallError { get; set; }
}

public sealed class PackCollectionSelection
{
    public required string CollectionId { get; init; }
    public required string Label { get; set; }
    public required string Family { get; set; }
    public string Kind { get; set; } = string.Empty;
    public DateTimeOffset AddedAtUtc { get; init; }

    /// <summary>
    /// The ROM-relative DATs this collection supplied when it was last resolved. Stored so the
    /// project explains itself without reloading a multi-hundred-megabyte catalog.
    /// </summary>
    public List<string> MemberRelativePaths { get; init; } = [];
}

public sealed class PackEntry
{
    public required string EntryId { get; init; }
    public required string SourceDatPath { get; set; }
    public required string SourceRelativePath { get; init; }
    public required long SourceBytes { get; init; }
    public required string SourceSha256 { get; init; }
    public required string WorkspacePath { get; init; }
    public DateTimeOffset AddedAtUtc { get; init; }

    /// <summary>
    /// True when a person added this DAT directly. Manual entries are never removed by
    /// deselecting a collection. Projects written before collections existed default to true.
    /// </summary>
    public bool AddedManually { get; set; } = true;

    public List<JobStageState> Stages { get; init; } = [];
    public string CurrentStage { get; set; } = "Analyze";
    public string? AnalysisReportPath { get; set; }
    public string? ProcessReportPath { get; set; }
    public string? ReviewGalleryPath { get; set; }
    public string? ReviewDecisionsPath { get; set; }
    public string? BuildReportPath { get; set; }
    public string? BuiltPackRoot { get; set; }
    public string RequestedVariant { get; set; } = BuildVariants.Enhanced4XSinglePass;
    /// <summary>
    /// Appearance produced by the latest selected-output Process completion. Null means the
    /// project predates selected-output metadata and must use the deep asset audit.
    /// </summary>
    public string? ProcessedVariant { get; set; }
    public string? BuiltVariant { get; set; }
    public List<PendingTextureIntent> PendingTextureIntents { get; init; } = [];
    public SourceFreshnessStatus SourceFreshness { get; set; } = SourceFreshnessStatus.Unknown;
    public string SourceFreshnessSummary { get; set; } = "Source has not been checked in this session.";
    public string? LastError { get; set; }
    public string? CurrentAssetUpdateError { get; set; }
}

public sealed record PendingTextureIntent(
    int BlockIndex,
    string TextureName,
    bool KeepOriginal);

public static class PackProjectIntentExtensions
{
    public static int PendingIntentCount(this PackProject project) =>
        project.Entries.Sum(entry => entry.PendingTextureIntents.Count);
}

public sealed record EntrySourceCheck(
    SourceFreshnessStatus Status,
    string Summary,
    string? ActualSha256 = null);
