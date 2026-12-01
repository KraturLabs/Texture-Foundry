using System.Text.Json;
using System.Text.RegularExpressions;

namespace FFXITextureLab.Core;

public static class UiMapDatExclusions
{
    private static readonly Regex DatPathPattern = new(
        "^ROM(?:[1-9][0-9]*)?/[0-9]+/[0-9]+\\.DAT$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static IReadOnlySet<string> Load(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (!root.TryGetProperty("schema_version", out var schema) || schema.GetInt32() != 1 ||
            !root.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The UI/map DAT exclusion list is invalid.");
        }

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in paths.EnumerateArray())
        {
            var value = DatCatalog.NormalizeRelativePath(item.GetString() ?? string.Empty);
            if (!DatPathPattern.IsMatch(value) || !result.Add(value))
            {
                throw new InvalidDataException("The UI/map DAT exclusion list contains an invalid or duplicate path.");
            }
        }
        if (result.Count == 0)
        {
            throw new InvalidDataException("The UI/map DAT exclusion list is empty.");
        }
        return result;
    }
}
