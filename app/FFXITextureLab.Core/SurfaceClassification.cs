using System.Text.Json;
using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public enum SurfaceClass
{
    DirtGround,
    StoneBrick,
    Wood,
    OtherSurface,
    NotSurface,
    Unsure,
}

public sealed record SurfaceClassificationRecord(
    string ProjectId,
    string EntryId,
    string SourceRelativePath,
    string SourceSha256,
    int TextureBlockIndex,
    string TextureName,
    SurfaceClass Classification,
    string Note,
    string ClassificationSource,
    DateTimeOffset ReviewedAtUtc);

public sealed record SurfaceClassificationCorpus(
    int SchemaVersion,
    IReadOnlyList<SurfaceClassificationRecord> Records);

/// <summary>
/// Stores human annotations for later experiments. These records never alter eligibility,
/// enhancement policy, review inclusion, or build inputs.
/// </summary>
public sealed class SurfaceClassificationStore
{
    public const int SchemaVersion = 1;
    private const int MaximumNoteLength = 2000;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
    };

    public string CorpusPath(PackProject project) =>
        Path.Combine(project.WorkspacePath, "artifacts", "surface-classifications.json");

    public SurfaceClassificationCorpus Load(PackProject project)
    {
        var path = CorpusPath(project);
        if (!File.Exists(path))
        {
            return new SurfaceClassificationCorpus(SchemaVersion, []);
        }
        try
        {
            var corpus = JsonSerializer.Deserialize<SurfaceClassificationCorpus>(
                File.ReadAllText(path), _jsonOptions)
                ?? throw new InvalidDataException("The surface-classification corpus is empty.");
            Validate(project, corpus);
            return corpus;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException)
        {
            throw new InvalidDataException("The surface-classification corpus is unreadable.", error);
        }
    }

    public SurfaceClassificationCorpus Set(
        PackProject project,
        PackEntry entry,
        int textureBlockIndex,
        string textureName,
        SurfaceClass classification,
        string? note)
    {
        ValidateEntry(project, entry);
        if (textureBlockIndex < 0 || string.IsNullOrWhiteSpace(textureName) || !Enum.IsDefined(classification))
        {
            throw new ArgumentException("A valid texture block, name, and surface class are required.");
        }
        var normalizedNote = (note ?? string.Empty).Trim();
        if (normalizedNote.Length > MaximumNoteLength)
        {
            throw new ArgumentException($"Classification notes cannot exceed {MaximumNoteLength} characters.");
        }

        var corpus = Load(project);
        var next = corpus.Records
            .Where(record => record.EntryId != entry.EntryId || record.TextureBlockIndex != textureBlockIndex)
            .Append(new SurfaceClassificationRecord(
                project.Id,
                entry.EntryId,
                entry.SourceRelativePath.Replace('\\', '/'),
                entry.SourceSha256.ToLowerInvariant(),
                textureBlockIndex,
                textureName.Trim(),
                classification,
                normalizedNote,
                "human-review",
                DateTimeOffset.UtcNow))
            .OrderBy(record => record.SourceRelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(record => record.TextureBlockIndex)
            .ToArray();
        var updated = new SurfaceClassificationCorpus(SchemaVersion, next);
        Validate(project, updated);
        Directory.CreateDirectory(Path.GetDirectoryName(CorpusPath(project))!);
        AtomicJsonFile.Write(CorpusPath(project), updated, _jsonOptions);
        return updated;
    }

    public SurfaceClassificationRecord? Find(
        SurfaceClassificationCorpus corpus,
        PackEntry entry,
        int textureBlockIndex) => corpus.Records.SingleOrDefault(record =>
            record.EntryId.Equals(entry.EntryId, StringComparison.Ordinal) &&
            record.TextureBlockIndex == textureBlockIndex);

    private static void Validate(PackProject project, SurfaceClassificationCorpus corpus)
    {
        if (corpus.SchemaVersion != SchemaVersion || corpus.Records is null ||
            corpus.Records.Any(record => record is null))
        {
            throw new InvalidDataException("The surface-classification corpus has an unsupported schema.");
        }
        if (corpus.Records
            .Select(record => (record.EntryId, record.TextureBlockIndex))
            .Distinct()
            .Count() != corpus.Records.Count)
        {
            throw new InvalidDataException("The surface-classification corpus repeats a texture block.");
        }
        var currentEntries = project.Entries.ToDictionary(entry => entry.EntryId, StringComparer.Ordinal);
        foreach (var record in corpus.Records)
        {
            if (!record.ProjectId.Equals(project.Id, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(record.EntryId) ||
                string.IsNullOrWhiteSpace(record.SourceRelativePath) ||
                !IsSha256(record.SourceSha256) ||
                record.TextureBlockIndex < 0 ||
                string.IsNullOrWhiteSpace(record.TextureName) ||
                !Enum.IsDefined(record.Classification) ||
                record.Note is null || record.Note.Length > MaximumNoteLength ||
                !record.ClassificationSource.Equals("human-review", StringComparison.Ordinal))
            {
                throw new InvalidDataException("The surface-classification corpus contains invalid provenance.");
            }
            if (currentEntries.TryGetValue(record.EntryId, out var entry) &&
                (!record.SourceSha256.Equals(entry.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                 !record.SourceRelativePath.Equals(
                     entry.SourceRelativePath.Replace('\\', '/'),
                     StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("A surface classification does not match its current source DAT.");
            }
        }
    }

    private static void ValidateEntry(PackProject project, PackEntry entry)
    {
        if (!project.Entries.Any(candidate => ReferenceEquals(candidate, entry) ||
            candidate.EntryId.Equals(entry.EntryId, StringComparison.Ordinal)))
        {
            throw new InvalidDataException("The classified DAT is not part of this project.");
        }
        if (!IsSha256(entry.SourceSha256))
        {
            throw new InvalidDataException("The classified DAT does not have a valid source hash.");
        }
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
