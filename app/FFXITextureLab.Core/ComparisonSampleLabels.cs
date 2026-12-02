using System.Text.Json.Nodes;

namespace FFXITextureLab.Core;

/// <summary>
/// Labels the samples in an appearance comparison with the Select-page group each one came from.
/// Without it, Compare Samples falls back to the texture router's asset class, which is
/// "unclassified" for every character, equipment and monster texture.
/// </summary>
public static class ComparisonSampleLabels
{
    public static int Apply(string reviewReportPath, IEnumerable<RepresentativeSource> sources)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewReportPath);
        ArgumentNullException.ThrowIfNull(sources);
        var categories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources.Where(source => !string.IsNullOrWhiteSpace(source.SampleCategory)))
        {
            categories.TryAdd(DatCatalog.NormalizeRelativePath(source.RelativePath), source.SampleCategory);
        }
        if (categories.Count == 0)
        {
            return 0;
        }

        var report = JsonNode.Parse(File.ReadAllText(reviewReportPath)) as JsonObject ??
            throw new InvalidDataException("The comparison report is not a JSON object.");
        if (report["textures"] is not JsonArray textures)
        {
            return 0;
        }
        var labelled = 0;
        foreach (var texture in textures.OfType<JsonObject>())
        {
            // Appearance previews name each sample "<texture> · <source DAT relative path>".
            var name = texture["texture_name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }
            var relativePath = name.Split(" · ", StringSplitOptions.TrimEntries)[^1];
            if (categories.TryGetValue(DatCatalog.NormalizeRelativePath(relativePath), out var category))
            {
                texture["sample_category"] = category;
                labelled++;
            }
        }
        if (labelled > 0)
        {
            File.WriteAllText(reviewReportPath, report.ToJsonString());
        }
        return labelled;
    }
}
