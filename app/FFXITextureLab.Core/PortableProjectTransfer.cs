using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public sealed record PortableTextureIntent(
    int BlockIndex,
    string TextureName,
    bool KeepOriginal);

public sealed record PortableProjectEntry(
    string RelativeDatPath,
    long SourceBytes,
    string SourceSha256,
    string? HistoricalRequestedVariant,
    IReadOnlyList<PortableTextureIntent> PendingTextureIntents);

public sealed record PortableProjectDocument(
    int SchemaVersion,
    string ApplicationVersion,
    string PortableId,
    string DisplayName,
    string? HistoricalRequestedAppearance,
    IReadOnlyList<PortableProjectEntry> Entries,
    string? Notes = null);

public sealed record PortableImportResult(
    PackProject Project,
    bool NameAdjusted,
    bool PortableIdAlreadyPresent,
    string Summary);

/// <summary>
/// Moves a project between machines as exact, hash-verified DAT identities.
///
/// Collection intent is deliberately not carried across. A collection id only means something
/// against the catalog of one specific client, and the receiving machine may hold a different
/// client or a differently built catalog. A portable project therefore flattens to its exact
/// verified DAT list, and every imported DAT is recorded as an individual addition, so nothing
/// is silently removed later by deselecting a collection the importer never chose.
/// </summary>
public sealed class PortableProjectTransfer
{
    public const int SchemaVersion = 1;

    public const string CollectionCompatibilityNote =
        "Collection choices are not carried between machines; each DAT was imported individually.";
    private readonly ReviewDecisionStore _reviewDecisionStore = new();
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public PortableProjectDocument CreateDocument(PackProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var entries = project.Entries
            .OrderBy(entry => entry.SourceRelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(entry => new PortableProjectEntry(
                NormalizePortableRelativePath(entry.SourceRelativePath),
                entry.SourceBytes,
                entry.SourceSha256,
                entry.RequestedVariant,
                PortableIntents(entry)))
            .ToArray();
        var document = new PortableProjectDocument(
            SchemaVersion,
            Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown",
            project.ImportedPortableId ?? $"portable-{project.Id}",
            project.Name,
            project.ImportedHistoricalAppearance ?? project.ApprovedVariant,
            entries);
        ValidateDocument(document);
        return document;
    }

    public void Export(PackProject project, string destinationPath)
    {
        var document = CreateDocument(project);
        var destination = Path.GetFullPath(destinationPath);
        if (!destination.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Portable project export files must use .json.", nameof(destinationPath));
        }
        AtomicJsonFile.Write(destination, document, _jsonOptions);
    }

    public PortableProjectDocument Read(string sourcePath)
    {
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("The portable project file does not exist.", sourcePath);
        }
        try
        {
            var document = JsonSerializer.Deserialize<PortableProjectDocument>(
                File.ReadAllText(sourcePath), _jsonOptions)
                ?? throw new InvalidDataException("The portable project file is empty.");
            ValidateDocument(document);
            return document;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException)
        {
            throw new InvalidDataException("The portable project file is unreadable.", error);
        }
    }

    public PortableImportResult Import(PackProjectStore store, string sourcePath, string gameRootPath)
    {
        ArgumentNullException.ThrowIfNull(store);
        var document = Read(sourcePath);
        var gameRoot = Path.GetFullPath(gameRootPath.Trim());
        if (!Directory.Exists(gameRoot))
        {
            throw new DirectoryNotFoundException($"The selected game root does not exist: {gameRoot}");
        }

        var prepared = document.Entries.Select(entry => PrepareEntry(entry, gameRoot)).ToArray();
        var existingProjects = store.LoadAll(includeArchived: true);
        var existingNames = existingProjects
            .Select(project => project.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var portableIdAlreadyPresent = existingProjects.Any(project =>
            document.PortableId.Equals(project.ImportedPortableId, StringComparison.OrdinalIgnoreCase));
        var localName = ResolveImportName(document.DisplayName, existingNames);
        var project = store.CreateImported(
            localName,
            gameRoot,
            document.PortableId,
            document.HistoricalRequestedAppearance,
            prepared);
        var nameAdjusted = !localName.Equals(document.DisplayName, StringComparison.Ordinal);
        var summary = nameAdjusted
            ? $"Imported as '{localName}' because '{document.DisplayName}' already exists locally."
            : $"Imported '{localName}' as a new local project.";
        if (portableIdAlreadyPresent)
        {
            summary += " The portable identifier already exists locally; a separate new local project was created.";
        }
        if (project.Entries.Count > 0)
        {
            summary += " " + CollectionCompatibilityNote;
        }
        return new PortableImportResult(project, nameAdjusted, portableIdAlreadyPresent, summary);
    }

    private static PortableImportEntry PrepareEntry(PortableProjectEntry entry, string gameRoot)
    {
        var relative = NormalizePortableRelativePath(entry.RelativeDatPath);
        var source = Path.GetFullPath(Path.Combine(
            gameRoot,
            relative.Replace('/', Path.DirectorySeparatorChar)));
        PathGuard.EnsureInside(source, gameRoot, "A portable DAT path escapes the selected game root.");
        if (!File.Exists(source))
        {
            throw new FileNotFoundException($"Required local DAT is missing: {relative}", source);
        }
        var actualBytes = new FileInfo(source).Length;
        if (actualBytes != entry.SourceBytes)
        {
            throw new InvalidDataException($"Local DAT size does not match portable metadata: {relative}");
        }
        var actualHash = FileHash.Sha256(source);
        if (!actualHash.Equals(entry.SourceSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Local DAT hash does not match portable metadata: {relative}");
        }
        return new PortableImportEntry(
            source,
            relative,
            entry.SourceBytes,
            actualHash,
            entry.HistoricalRequestedVariant,
            entry.PendingTextureIntents
                .Select(intent => new PendingTextureIntent(
                    intent.BlockIndex,
                    intent.TextureName,
                    intent.KeepOriginal))
                .ToArray());
    }

    private PortableTextureIntent[] PortableIntents(PackEntry entry)
    {
        if (entry.ReviewDecisionsPath is not null)
        {
            if (!File.Exists(entry.ReviewDecisionsPath))
            {
                throw new InvalidDataException(
                    $"Review choices cannot be exported because their file is missing: {entry.SourceRelativePath}");
            }
            return _reviewDecisionStore.LoadDecisionRows(entry.ReviewDecisionsPath)
                .Where(choice => !choice.Included)
                .OrderBy(choice => choice.BlockIndex)
                .Select(choice => new PortableTextureIntent(
                    choice.BlockIndex,
                    choice.TextureName,
                    KeepOriginal: true))
                .ToArray();
        }
        return entry.PendingTextureIntents
            .OrderBy(intent => intent.BlockIndex)
            .Select(intent => new PortableTextureIntent(
                intent.BlockIndex,
                intent.TextureName,
                intent.KeepOriginal))
            .ToArray();
    }

    private static void ValidateDocument(PortableProjectDocument document)
    {
        if (document.SchemaVersion != SchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported portable project schema {document.SchemaVersion}; expected {SchemaVersion}.");
        }
        if (string.IsNullOrWhiteSpace(document.PortableId) || document.PortableId.Length > 120)
        {
            throw new InvalidDataException("Portable project identifier is missing or too long.");
        }
        if (string.IsNullOrWhiteSpace(document.DisplayName) || document.DisplayName.Length > 80)
        {
            throw new InvalidDataException("Portable project display name is missing or too long.");
        }
        if (document.Entries is null || document.Entries.Count == 0)
        {
            throw new InvalidDataException("Portable projects must contain at least one DAT.");
        }
        if (document.HistoricalRequestedAppearance is not null &&
            !BuildVariants.IsKnown(document.HistoricalRequestedAppearance))
        {
            throw new InvalidDataException("Portable project appearance intent is unknown.");
        }
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in document.Entries)
        {
            if (entry is null)
            {
                throw new InvalidDataException("Portable projects cannot contain an empty DAT entry.");
            }
            var relative = NormalizePortableRelativePath(entry.RelativeDatPath);
            if (!paths.Add(relative))
            {
                throw new InvalidDataException($"Portable project repeats DAT path: {relative}");
            }
            if (entry.SourceBytes <= 0 || string.IsNullOrWhiteSpace(entry.SourceSha256) ||
                entry.SourceSha256.Length != 64 ||
                !entry.SourceSha256.All(Uri.IsHexDigit))
            {
                throw new InvalidDataException($"Portable source identity is invalid: {relative}");
            }
            if (entry.HistoricalRequestedVariant is not null &&
                !BuildVariants.IsKnown(entry.HistoricalRequestedVariant))
            {
                throw new InvalidDataException($"Portable DAT appearance intent is unknown: {relative}");
            }
            if (entry.PendingTextureIntents is null || entry.PendingTextureIntents.Any(intent =>
                    intent is null || intent.BlockIndex < 0 || string.IsNullOrWhiteSpace(intent.TextureName) ||
                    !intent.KeepOriginal) ||
                entry.PendingTextureIntents.Select(intent => intent.BlockIndex).Distinct().Count() !=
                entry.PendingTextureIntents.Count)
            {
                throw new InvalidDataException($"Portable texture intent is invalid: {relative}");
            }
        }
    }

    public static string NormalizePortableRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains(':') ||
            Path.IsPathRooted(path) || path.StartsWith('/') || path.StartsWith('\\'))
        {
            throw new InvalidDataException("Portable DAT paths must be ROM-relative paths.");
        }
        var normalized = path.Replace('\\', '/');
        var segments = normalized.Split('/');
        if (segments.Length < 2 || segments.Any(segment => string.IsNullOrWhiteSpace(segment) ||
                segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.')) ||
            !IsRomVolume(segments[0]) ||
            !normalized.EndsWith(".DAT", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Portable DAT paths must be safe ROM-relative .DAT paths.");
        }
        return string.Join('/', segments);
    }

    /// <summary>FFXI ships several ROM volumes: ROM, then ROM2 through ROM9.</summary>
    private static bool IsRomVolume(string segment)
    {
        if (segment.Equals("ROM", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return segment.Length == 4 &&
            segment.StartsWith("ROM", StringComparison.OrdinalIgnoreCase) &&
            segment[3] is >= '2' and <= '9';
    }

    public static string ResolveImportName(string desiredName, ISet<string> existingNames)
    {
        var baseName = desiredName.Trim();
        if (!existingNames.Contains(baseName))
        {
            return baseName;
        }
        var suffix = 1;
        while (true)
        {
            var candidate = suffix == 1 ? $"{baseName} (imported)" : $"{baseName} (imported {suffix})";
            if (!existingNames.Contains(candidate))
            {
                return candidate;
            }
            suffix++;
        }
    }
}

public sealed record PortableImportEntry(
    string SourceDatPath,
    string SourceRelativePath,
    long SourceBytes,
    string SourceSha256,
    string? HistoricalRequestedVariant,
    IReadOnlyList<PendingTextureIntent> PendingTextureIntents);
