using System.Text.Json;
using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public sealed class DatCatalog
{
    public const int SupportedCollectionsSchemaVersion = 1;

    private DatCatalog(string catalogPath, DatCatalogDocument document)
    {
        CatalogPath = catalogPath;
        SchemaVersion = document.SchemaVersion;
        GeneratedAtUtc = document.GeneratedAtUtc;
        GameRoot = Path.GetFullPath(document.GameRoot);
        Summary = document.Summary;
        Entries = document.Entries;
        CollectionsSchemaVersion = document.CollectionsSchemaVersion;
        Collections = document.Collections;
        Families = document.CollectionFamilies;
        _entriesByPath = document.Entries.ToDictionary(
            entry => NormalizeRelativePath(entry.RelativePath),
            StringComparer.OrdinalIgnoreCase);
        _collectionsById = document.Collections.ToDictionary(
            collection => collection.Id,
            StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, DatCatalogEntry> _entriesByPath;
    private readonly Dictionary<string, DatCollection> _collectionsById;

    public string CatalogPath { get; }
    public int SchemaVersion { get; }
    public DateTimeOffset GeneratedAtUtc { get; }
    public string GameRoot { get; }
    public DatCatalogSummary Summary { get; }
    public IReadOnlyList<DatCatalogEntry> Entries { get; }
    public int CollectionsSchemaVersion { get; }
    public IReadOnlyList<DatCollection> Collections { get; }
    public IReadOnlyList<DatCollectionFamily> Families { get; }

    /// <summary>A catalog built before collections were generated still browses normally.</summary>
    public bool HasCollections => CollectionsSchemaVersion > 0 && Collections.Count > 0;

    public bool TryGetEntry(string relativePath, out DatCatalogEntry entry) =>
        _entriesByPath.TryGetValue(NormalizeRelativePath(relativePath), out entry!);

    public bool TryGetCollection(string collectionId, out DatCollection collection) =>
        _collectionsById.TryGetValue(collectionId.Trim(), out collection!);

    public static string NormalizeRelativePath(string path) =>
        string.Join('/', (path ?? string.Empty).Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries));

    public static DatCatalog Load(string catalogPath, string expectedGameRoot)
    {
        var fullCatalogPath = Path.GetFullPath(catalogPath);
        if (!File.Exists(fullCatalogPath))
        {
            throw new FileNotFoundException(
                "The DAT catalog has not been built yet.",
                fullCatalogPath);
        }

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var document = JsonSerializer.Deserialize<DatCatalogDocument>(
            File.ReadAllText(fullCatalogPath),
            options) ?? throw new InvalidDataException("The DAT catalog is empty.");
        if (document.SchemaVersion != 1)
        {
            throw new InvalidDataException(
                $"Unsupported DAT catalog schema {document.SchemaVersion}; expected 1.");
        }

        var expectedRoot = NormalizeDirectory(expectedGameRoot);
        var catalogRoot = NormalizeDirectory(document.GameRoot);
        if (!catalogRoot.Equals(expectedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "This catalog was scanned from a different FFXI game root. Rebuild the catalog for " +
                $"{expectedRoot} before using it.");
        }

        if (document.Entries.Count != document.Summary.TextureBearingDatFiles)
        {
            throw new InvalidDataException(
                "The DAT catalog entry count does not match its recorded summary.");
        }

        var duplicate = document.Entries
            .GroupBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidDataException(
                $"The DAT catalog contains a duplicate path: {duplicate.Key}");
        }

        foreach (var entry in document.Entries)
        {
            ValidateRelativePath(entry.RelativePath);
        }

        ValidateCollections(document);
        return new DatCatalog(fullCatalogPath, document);
    }

    public string ResolveSourcePath(DatCatalogEntry entry)
    {
        if (!entry.CanAnalyze)
        {
            throw new InvalidOperationException(entry.StatusExplanation);
        }

        ValidateRelativePath(entry.RelativePath);
        var relative = entry.RelativePath.Replace('/', Path.DirectorySeparatorChar);
        var path = Path.GetFullPath(Path.Combine(GameRoot, relative));
        var rootPrefix = Path.TrimEndingDirectorySeparator(GameRoot) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The catalog path escapes the selected game root.");
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                "This DAT no longer exists. Rebuild the catalog before choosing it.",
                path);
        }

        var actualBytes = new FileInfo(path).Length;
        if (actualBytes != entry.ByteCount)
        {
            throw new InvalidDataException(
                $"This DAT changed after the catalog scan ({entry.ByteCount:N0} → " +
                $"{actualBytes:N0} bytes). Rebuild the catalog before choosing it.");
        }

        return path;
    }

    private static void ValidateCollections(DatCatalogDocument document)
    {
        if (document.CollectionsSchemaVersion == 0 && document.Collections.Count == 0)
        {
            return;
        }
        if (document.CollectionsSchemaVersion != SupportedCollectionsSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported catalog collection schema {document.CollectionsSchemaVersion}; " +
                $"expected {SupportedCollectionsSchemaVersion}. Rebuild the catalog.");
        }

        var knownPaths = document.Entries
            .Select(entry => entry.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var collection in document.Collections)
        {
            if (string.IsNullOrWhiteSpace(collection.Id) ||
                !collection.Id.Equals(collection.Id.ToLowerInvariant(), StringComparison.Ordinal) ||
                !collection.Id.Contains(':'))
            {
                throw new InvalidDataException(
                    $"Catalog collection ids must be lowercase and namespaced: '{collection.Id}'");
            }
            if (!seen.Add(collection.Id))
            {
                throw new InvalidDataException($"The catalog repeats collection id {collection.Id}.");
            }
            if (collection.DatPaths.Count != collection.DatCount)
            {
                throw new InvalidDataException(
                    $"Collection {collection.Id} records {collection.DatCount} DATs but lists " +
                    $"{collection.DatPaths.Count}.");
            }
            foreach (var path in collection.DatPaths)
            {
                ValidateRelativePath(path);
                if (!knownPaths.Contains(path))
                {
                    throw new InvalidDataException(
                        $"Collection {collection.Id} references {path}, which is not in this catalog.");
                }
            }
        }
    }

    private static string NormalizeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidDataException("The DAT catalog does not record a game root.");
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static void ValidateRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
        {
            throw new InvalidDataException($"Invalid catalog DAT path: {path}");
        }

        var normalized = path.Replace('/', Path.DirectorySeparatorChar);
        if (normalized.Split(Path.DirectorySeparatorChar).Any(part => part is ".." or "."))
        {
            throw new InvalidDataException($"Unsafe catalog DAT path: {path}");
        }
    }
}

public sealed class DatCatalogDocument
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; }

    [JsonPropertyName("generated_at_utc")]
    public DateTimeOffset GeneratedAtUtc { get; init; }

    [JsonPropertyName("game_root")]
    public string GameRoot { get; init; } = string.Empty;

    [JsonPropertyName("summary")]
    public DatCatalogSummary Summary { get; init; } = new();

    [JsonPropertyName("entries")]
    public List<DatCatalogEntry> Entries { get; init; } = [];

    [JsonPropertyName("collections_schema_version")]
    public int CollectionsSchemaVersion { get; init; }

    [JsonPropertyName("collection_families")]
    public List<DatCollectionFamily> CollectionFamilies { get; init; } = [];

    [JsonPropertyName("collections")]
    public List<DatCollection> Collections { get; init; } = [];
}

public sealed class DatCollectionFamily
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; init; } = string.Empty;
}

/// <summary>
/// One understandable, additive membership group generated from exact catalog evidence.
/// Membership never changes per-block eligibility or any DAT safety gate.
/// </summary>
public sealed class DatCollection
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("family")]
    public string Family { get; init; } = "other";

    [JsonPropertyName("kind")]
    public string Kind { get; init; } = "identity";

    [JsonPropertyName("label")]
    public string Label { get; init; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;

    [JsonPropertyName("diagnostic")]
    public bool Diagnostic { get; init; }

    [JsonPropertyName("dat_count")]
    public int DatCount { get; init; }

    [JsonPropertyName("blocked_dat_count")]
    public int BlockedDatCount { get; init; }

    [JsonPropertyName("selectable_texture_count")]
    public int? SelectableTextureCount { get; init; }

    [JsonPropertyName("selectable_eligible_texture_count")]
    public int? SelectableEligibleTextureCount { get; init; }

    [JsonPropertyName("not_table_referenced_dat_count")]
    public int NotTableReferencedDatCount { get; init; }

    [JsonPropertyName("not_table_referenced_texture_count")]
    public int NotTableReferencedTextureCount { get; init; }

    [JsonPropertyName("texture_count")]
    public int TextureCount { get; init; }

    [JsonPropertyName("eligible_texture_count")]
    public int EligibleTextureCount { get; init; }

    [JsonPropertyName("protected_texture_count")]
    public int ProtectedTextureCount { get; init; }

    [JsonPropertyName("ignored_original_texture_count")]
    public int IgnoredOriginalTextureCount { get; init; }

    [JsonPropertyName("unsupported_processing_texture_count")]
    public int UnsupportedProcessingTextureCount { get; init; }

    [JsonPropertyName("treatment_lane_counts")]
    public Dictionary<string, int> TreatmentLaneCounts { get; init; } = [];

    [JsonPropertyName("evidence_sources")]
    public List<string> EvidenceSources { get; init; } = [];

    [JsonPropertyName("missing_zones")]
    public List<string> MissingZones { get; init; } = [];

    [JsonPropertyName("dat_paths")]
    public List<string> DatPaths { get; init; } = [];

    [JsonIgnore]
    public int SelectableDatCount => DatCount - BlockedDatCount;

    [JsonIgnore]
    public int EffectiveSelectableTextureCount => SelectableTextureCount ?? EligibleTextureCount;

    [JsonIgnore]
    public int EffectiveSelectableEligibleTextureCount =>
        SelectableEligibleTextureCount ?? EligibleTextureCount;

    [JsonIgnore]
    public bool CanChoose => SelectableDatCount > 0 && EffectiveSelectableEligibleTextureCount > 0;

    [JsonIgnore]
    public string CountsSummary
    {
        get
        {
            var parts = new List<string>
            {
                $"{SelectableDatCount:N0} DATs",
                $"{EffectiveSelectableTextureCount:N0} textures to enhance",
                EffectiveSelectableEligibleTextureCount > 0
                    ? $"{EffectiveSelectableEligibleTextureCount:N0} enhanceable"
                    : "none enhanceable in this release",
            };
            if (ProtectedTextureCount > 0)
            {
                parts.Add($"{ProtectedTextureCount:N0} are policy-blocked");
            }
            if (UnsupportedProcessingTextureCount > 0)
            {
                parts.Add($"{UnsupportedProcessingTextureCount:N0} are codec-limited");
            }
            if (BlockedDatCount > 0)
            {
                parts.Add($"{BlockedDatCount:N0} unavailable to the workflow");
            }
            if (NotTableReferencedDatCount > 0)
            {
                parts.Add($"{NotTableReferencedDatCount:N0} legacy/unreferenced DATs");
            }
            return string.Join("  •  ", parts);
        }
    }

    public bool Matches(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }
        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(term =>
                Label.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                Id.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                Description.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class DatCatalogSummary
{
    [JsonPropertyName("dat_files_scanned")]
    public int DatFilesScanned { get; init; }

    [JsonPropertyName("texture_bearing_dat_files")]
    public int TextureBearingDatFiles { get; init; }

    [JsonPropertyName("known_dat_files")]
    public int KnownDatFiles { get; init; }

    [JsonPropertyName("unknown_dat_files")]
    public int UnknownDatFiles { get; init; }

    [JsonPropertyName("file_table_status")]
    public string FileTableStatus { get; init; } = "unavailable";

    [JsonPropertyName("table_referenced_texture_bearing_dat_files")]
    public int TableReferencedTextureBearingDatFiles { get; init; }

    [JsonPropertyName("not_table_referenced_texture_bearing_dat_files")]
    public int NotTableReferencedTextureBearingDatFiles { get; init; }

    [JsonPropertyName("table_referenced_texture_resources")]
    public int TableReferencedTextureResources { get; init; }

    [JsonPropertyName("not_table_referenced_texture_resources")]
    public int NotTableReferencedTextureResources { get; init; }

    [JsonPropertyName("treatment_lane_counts")]
    public Dictionary<string, int> TreatmentLaneCounts { get; init; } = [];

    [JsonPropertyName("table_referenced_treatment_lane_counts")]
    public Dictionary<string, int> TableReferencedTreatmentLaneCounts { get; init; } = [];

    [JsonPropertyName("not_table_referenced_treatment_lane_counts")]
    public Dictionary<string, int> NotTableReferencedTreatmentLaneCounts { get; init; } = [];

    [JsonPropertyName("unknown_reachability_treatment_lane_counts")]
    public Dictionary<string, int> UnknownReachabilityTreatmentLaneCounts { get; init; } = [];
}

public sealed class DatCatalogEntry
{
    private static readonly HashSet<string> DeferredPackCategories =
        new(StringComparer.OrdinalIgnoreCase) { "ui", "map" };

    private static readonly HashSet<string> DeferredPackCollections =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "identity:ui", "identity:map",
        };

    private string? _searchIndex;

    [JsonPropertyName("relative_path")]
    public string RelativePath { get; init; } = string.Empty;

    [JsonPropertyName("identity_status")]
    public string IdentityStatus { get; init; } = "unknown";

    [JsonPropertyName("display_name")]
    public string DisplayName { get; init; } = "Unknown DAT";

    [JsonPropertyName("category")]
    public string Category { get; init; } = "unknown";

    [JsonPropertyName("confidence")]
    public string Confidence { get; init; } = "unknown";

    [JsonPropertyName("identity_evidence")]
    public List<DatCatalogEvidence> IdentityEvidence { get; init; } = [];

    [JsonPropertyName("client_usage_status")]
    public string ClientUsageStatus { get; init; } = "unknown";

    [JsonPropertyName("active_file_ids")]
    public List<int> ActiveFileIds { get; init; } = [];

    [JsonPropertyName("byte_count")]
    public long ByteCount { get; init; }

    [JsonPropertyName("layout")]
    public string Layout { get; init; } = "unknown";

    [JsonPropertyName("workflow_status")]
    public string WorkflowStatus { get; init; } = "needs-format-support";

    [JsonPropertyName("texture_count")]
    public int TextureCount { get; init; }

    [JsonPropertyName("eligible_texture_count")]
    public int EligibleTextureCount { get; init; }

    [JsonPropertyName("protected_texture_count")]
    public int ProtectedTextureCount { get; init; }

    [JsonPropertyName("ignored_original_texture_count")]
    public int IgnoredOriginalTextureCount { get; init; }

    [JsonPropertyName("unsupported_processing_texture_count")]
    public int UnsupportedProcessingTextureCount { get; init; }

    [JsonPropertyName("treatment_lane_counts")]
    public Dictionary<string, int> TreatmentLaneCounts { get; init; } = [];

    [JsonPropertyName("format_counts")]
    public Dictionary<string, int> FormatCounts { get; init; } = [];

    [JsonPropertyName("dimensions")]
    public List<string> Dimensions { get; init; } = [];

    [JsonPropertyName("texture_names")]
    public List<string> TextureNames { get; init; } = [];

    [JsonPropertyName("collections")]
    public List<DatEntryCollection> Collections { get; init; } = [];

    [JsonIgnore]
    public bool CanAnalyze => WorkflowStatus.Equals("analyzable", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsTableReferenced =>
        !ClientUsageStatus.Equals("not-table-referenced", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsDeferredFromPack =>
        DeferredPackCategories.Contains(Category) ||
        Collections.Any(collection => DeferredPackCollections.Contains(collection.Id));

    [JsonIgnore]
    public string DeferredPackReason => IsDeferredFromPack
        ? "UI- and map-related DATs are temporarily excluded from packs. They remain browsable in Lab for later specialized treatment."
        : string.Empty;

    [JsonIgnore]
    public bool CanUseInProject => CanAnalyze && IsTableReferenced && !IsDeferredFromPack;

    [JsonIgnore]
    public string CategoryDisplay => Category switch
    {
        "zone-scenery" => "Scenery",
        "character-model" => "Character models",
        "entity-model" => "NPCs and monsters",
        "effect" => "Effects",
        "animation" => "Animations",
        "map" => "Maps",
        "ui" => "Interface",
        "furniture" => "Furniture",
        "object" => "Objects",
        "image" => "Images",
        "cutscene-artwork" => "Cutscene artwork",
        "audio" => "Audio",
        "named-asset" => "Named assets",
        _ => "Unknown",
    };

    [JsonIgnore]
    public string StatusDisplay => IsDeferredFromPack
        ? "Deferred • kept original"
        : !IsTableReferenced
        ? "Legacy file • not used by this client's active tables"
        : WorkflowStatus switch
    {
        "analyzable" => EligibleTextureCount > 0
            ? $"Ready to analyze • {EligibleTextureCount:N0} currently eligible"
            : "Safe to analyze • no textures currently eligible",
        "protected-standalone-image" => "Standalone image - no pack writer",
        "needs-format-support" => "Needs format support",
        _ => WorkflowStatus,
        };

    [JsonIgnore]
    public string StatusExplanation => IsDeferredFromPack
        ? DeferredPackReason
        : !IsTableReferenced
        ? "This physical DAT is not addressable through the selected client's active FTABLE/VTABLE mapping. It can be previewed in Lab but is excluded from projects."
        : WorkflowStatus switch
    {
        "protected-standalone-image" =>
            "Standalone image DATs have no replacement writer in the current pack workflow.",
        "needs-format-support" =>
            "This DAT contains image blocks the extractor cannot fully validate yet.",
        _ => "This DAT is not available to the current workflow.",
        };

    [JsonIgnore]
    public string TreatmentLaneSummary => TreatmentLaneCounts.Count == 0
        ? "Treatment lanes: not recorded"
        : "Treatment lanes: " + string.Join(
            "  •  ",
            TreatmentLaneCounts
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key)
                .Select(pair => $"{pair.Key.Replace('-', ' ')} {pair.Value:N0}"));

    [JsonIgnore]
    public string FormatSummary => FormatCounts.Count == 0
        ? "No recognized formats"
        : string.Join("  •  ", FormatCounts.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} {pair.Value:N0}"));

    public bool Matches(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        _searchIndex ??= string.Join(
            '\n',
            new[] { DisplayName, RelativePath, CategoryDisplay, FormatSummary }
                .Concat(TextureNames))
            .ToUpperInvariant();
        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(term => _searchIndex.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class DatEntryCollection
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; init; } = string.Empty;

    [JsonPropertyName("sources")]
    public List<string> Sources { get; init; } = [];
}

public sealed class DatCatalogEvidence
{
    [JsonPropertyName("source")]
    public string Source { get; init; } = string.Empty;

    [JsonPropertyName("source_ref")]
    public string SourceRef { get; init; } = string.Empty;

    [JsonPropertyName("note")]
    public string Note { get; init; } = string.Empty;
}
