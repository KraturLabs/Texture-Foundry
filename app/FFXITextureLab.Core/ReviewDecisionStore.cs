using System.Text.Json;
using System.Text.Json.Serialization;

namespace FFXITextureLab.Core;

public sealed record ReviewDecisionSummary(
    string DecisionsPath,
    int IncludedCount,
    int ExcludedCount);

public sealed record ReviewDecisionChoice(
    int BlockIndex,
    string TextureName,
    bool Included);

public sealed class ReviewDecisionStore
{
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public IReadOnlyDictionary<int, bool> LoadChoices(string path)
        => LoadDecisionRows(path).ToDictionary(row => row.BlockIndex, row => row.Included);

    public IReadOnlyList<ReviewDecisionChoice> LoadDecisionRows(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.GetProperty("schema_version").GetInt32() != 1)
            {
                throw new InvalidDataException("The review decisions use an unsupported schema.");
            }
            var rows = document.RootElement.GetProperty("textures")
                .EnumerateArray()
                .Select(row => new ReviewDecisionChoice(
                    row.GetProperty("block_index").GetInt32(),
                    row.GetProperty("texture_name").GetString() ?? string.Empty,
                    row.GetProperty("included").GetBoolean()))
                .ToArray();
            if (rows.Any(row => row.BlockIndex < 0 || string.IsNullOrWhiteSpace(row.TextureName)) ||
                rows.Select(row => row.BlockIndex).Distinct().Count() != rows.Length)
            {
                throw new InvalidDataException("The review decisions contain invalid or repeated texture identity.");
            }
            return rows;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or
                                           ArgumentException or InvalidDataException)
        {
            throw new InvalidDataException(
                $"The existing review decisions are unreadable and were not replaced: {path}",
                error);
        }
    }

    public ReviewDecisionSummary EnsureComplete(string reviewReportPath, string decisionsPath) =>
        Save(reviewReportPath, decisionsPath, null, null);

    public ReviewDecisionSummary SetIncluded(
        string reviewReportPath,
        string decisionsPath,
        int blockIndex,
        bool included) => Save(reviewReportPath, decisionsPath, blockIndex, included);

    private ReviewDecisionSummary Save(
        string reviewReportPath,
        string decisionsPath,
        int? changedBlockIndex,
        bool? changedIncluded)
    {
        var report = JsonSerializer.Deserialize<ReviewReport>(
            File.ReadAllText(reviewReportPath),
            _jsonOptions) ?? throw new InvalidDataException(
                $"The Review report is empty: {reviewReportPath}");
        if (report.Textures.Count == 0)
        {
            throw new InvalidDataException($"The Review report has no textures: {reviewReportPath}");
        }
        if (report.Textures.Select(texture => texture.BlockIndex).Distinct().Count() != report.Textures.Count)
        {
            throw new InvalidDataException($"The Review report repeats a texture block: {reviewReportPath}");
        }
        if (changedBlockIndex is not null && report.Textures.All(texture => texture.BlockIndex != changedBlockIndex))
        {
            throw new InvalidOperationException($"Texture block {changedBlockIndex} is not in this Review report.");
        }

        var prior = LoadChoices(decisionsPath);
        var rows = report.Textures
            .OrderBy(texture => texture.BlockIndex)
            .Select(texture => new ReviewDecisionRow(
                texture.BlockIndex,
                texture.TextureName,
                texture.BlockIndex == changedBlockIndex
                    ? changedIncluded!.Value
                    : prior.TryGetValue(texture.BlockIndex, out var wasIncluded) ? wasIncluded : true))
            .ToArray();
        var includedCount = rows.Count(row => row.Included);
        if (includedCount == 0)
        {
            throw new InvalidOperationException(
                "This would keep every texture original. Remove the DAT from the project instead.");
        }

        var document = new ReviewDecisionDocument(
            1,
            DateTimeOffset.UtcNow,
            includedCount,
            rows.Length - includedCount,
            rows);
        AtomicJsonFile.Write(decisionsPath, document, _jsonOptions);
        return new ReviewDecisionSummary(
            Path.GetFullPath(decisionsPath),
            includedCount,
            rows.Length - includedCount);
    }

    private sealed record ReviewDecisionDocument(
        [property: JsonPropertyName("schema_version")] int SchemaVersion,
        [property: JsonPropertyName("approved_at_utc")] DateTimeOffset ApprovedAtUtc,
        [property: JsonPropertyName("included_texture_count")] int IncludedTextureCount,
        [property: JsonPropertyName("excluded_texture_count")] int ExcludedTextureCount,
        [property: JsonPropertyName("textures")] IReadOnlyList<ReviewDecisionRow> Textures);

    private sealed record ReviewDecisionRow(
        [property: JsonPropertyName("block_index")] int BlockIndex,
        [property: JsonPropertyName("texture_name")] string TextureName,
        [property: JsonPropertyName("included")] bool Included);
}
