using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FFXITextureLab.Core;

public sealed record DatCatalogCandidate(
    string CatalogPath,
    string GameRoot,
    DateTimeOffset GeneratedAtUtc,
    int CollectionsSchemaVersion,
    int KnownDatFiles,
    int CollectionCount)
{
    public bool HasCollections => CollectionsSchemaVersion > 0;
}

/// <summary>
/// Finds the generated catalog that belongs to a specific FFXI client.
/// Several clients ship different DAT contents, so a catalog is only ever used for
/// the game root it was scanned from. There is no fallback to another client.
/// </summary>
public static class DatCatalogLocator
{
    public const string CatalogDirectoryName = "dat-catalog";

    /// <summary>Reads only each catalog's header, so a multi-hundred-megabyte file is not parsed to be rejected.</summary>
    private const int HeaderProbeBytes = 64 * 1024;

    public static string CatalogDirectory(string projectRoot) =>
        Path.Combine(Path.GetFullPath(projectRoot), "work", CatalogDirectoryName);

    /// <summary>
    /// Returns the stable path used for a locally generated catalog for one exact client root.
    /// Keeping the path calculation here gives first-time creation and catalog upgrades the same
    /// client-bound destination.
    /// </summary>
    public static string StarterCatalogPath(string projectRoot, string gameRootPath)
    {
        var gameRoot = NormalizeDirectory(gameRootPath);
        var rootBytes = Encoding.UTF8.GetBytes(gameRoot.ToUpperInvariant());
        var catalogKey = Convert.ToHexString(SHA256.HashData(rootBytes))[..12].ToLowerInvariant();
        return Path.Combine(CatalogDirectory(projectRoot), $"starter-{catalogKey}.json");
    }

    public static IReadOnlyList<DatCatalogCandidate> Candidates(string projectRoot)
    {
        var directory = CatalogDirectory(projectRoot);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var candidates = new List<DatCatalogCandidate>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            if (TryReadHeader(path, out var candidate))
            {
                candidates.Add(candidate!);
            }
        }
        return candidates;
    }

    /// <summary>
    /// Returns the single catalog scanned from <paramref name="gameRootPath"/>, or throws a
    /// plain-language error. Ordering is deterministic so the same folder always resolves the
    /// same catalog: collection-bearing first, then newest scan, then shortest and lowest name.
    /// </summary>
    public static string FindCatalogPath(string projectRoot, string gameRootPath)
    {
        var gameRoot = NormalizeDirectory(gameRootPath);
        var candidates = Candidates(projectRoot);
        var matches = candidates
            .Where(candidate => candidate.GameRoot.Equals(gameRoot, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(candidate => candidate.HasCollections)
            .ThenByDescending(candidate => candidate.KnownDatFiles)
            .ThenByDescending(candidate => candidate.CollectionCount)
            .ThenByDescending(candidate => candidate.GeneratedAtUtc)
            .ThenBy(candidate => Path.GetFileName(candidate.CatalogPath).Length)
            .ThenBy(candidate => Path.GetFileName(candidate.CatalogPath), StringComparer.Ordinal)
            .ToArray();
        if (matches.Length > 0)
        {
            return matches[0].CatalogPath;
        }

        var directory = CatalogDirectory(projectRoot);
        if (candidates.Count == 0)
        {
            throw new FileNotFoundException(
                $"No DAT catalog has been built yet. Build one for {gameRoot} and keep it in {directory}.",
                Path.Combine(directory, "catalog.json"));
        }
        var known = string.Join(", ", candidates
            .Select(candidate => candidate.GameRoot)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
        throw new FileNotFoundException(
            $"No catalog in {directory} was scanned from {gameRoot}. Available catalogs cover: {known}. " +
            "Build a catalog for this client; a catalog from another client is never used.",
            Path.Combine(directory, "catalog.json"));
    }

    public static DatCatalog Load(string projectRoot, string gameRootPath) =>
        DatCatalog.Load(FindCatalogPath(projectRoot, gameRootPath), gameRootPath);

    private static bool TryReadHeader(string path, out DatCatalogCandidate? candidate)
    {
        candidate = null;
        try
        {
            var buffer = ReadPrefix(path);
            var gameRoot = string.Empty;
            var generated = DateTimeOffset.MinValue;
            var collectionsSchema = 0;
            var knownDatFiles = 0;
            var collectionCount = 0;
            // isFinalBlock:false lets the probe stop cleanly when the window ends mid-token.
            var reader = new Utf8JsonReader(buffer, isFinalBlock: false, state: default);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }
                var name = reader.GetString();
                var isTopLevel = reader.CurrentDepth == 1 &&
                    name is "game_root" or "generated_at_utc" or "collections_schema_version";
                var isSummaryValue = reader.CurrentDepth == 2 &&
                    name is "known_dat_files" or "collection_count";
                if (!isTopLevel && !isSummaryValue)
                {
                    continue;
                }
                if (!reader.Read())
                {
                    break;
                }
                switch (name)
                {
                    case "game_root" when reader.TokenType == JsonTokenType.String:
                        gameRoot = reader.GetString() ?? string.Empty;
                        break;
                    case "generated_at_utc" when reader.TokenType == JsonTokenType.String:
                        DateTimeOffset.TryParse(reader.GetString(), out generated);
                        break;
                    case "collections_schema_version" when reader.TokenType == JsonTokenType.Number:
                        collectionsSchema = reader.GetInt32();
                        break;
                    case "known_dat_files" when reader.TokenType == JsonTokenType.Number:
                        knownDatFiles = reader.GetInt32();
                        break;
                    case "collection_count" when reader.TokenType == JsonTokenType.Number:
                        collectionCount = reader.GetInt32();
                        break;
                }
            }
            if (string.IsNullOrWhiteSpace(gameRoot))
            {
                return false;
            }
            candidate = new DatCatalogCandidate(
                Path.GetFullPath(path),
                NormalizeDirectory(gameRoot),
                generated,
                collectionsSchema,
                knownDatFiles,
                collectionCount);
            return true;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or
                                          ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static ReadOnlySpan<byte> ReadPrefix(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 8192,
            FileOptions.SequentialScan);
        var buffer = new byte[(int)Math.Min(HeaderProbeBytes, Math.Max(stream.Length, 2))];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var span = buffer.AsSpan(0, read);
        return span.StartsWith(Utf8Bom) ? span[Utf8Bom.Length..] : span;
    }

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private static string NormalizeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidDataException("A DAT catalog must record the game root it was scanned from.");
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
    }
}
