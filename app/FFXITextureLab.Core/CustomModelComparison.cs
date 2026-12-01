using System.Text.Json;
using System.Text.Json.Nodes;

namespace FFXITextureLab.Core;

public sealed record CustomModelSample(string Path, int Block, string TextureName, string Category, string Label);

public static class CustomModelComparison
{
    public static IReadOnlyList<CustomModelSample> LoadSamples(string projectRoot)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(projectRoot, "config", "custom_model_samples.json")));
        if (doc.RootElement.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidDataException("The comparison sample set is unsupported.");
        var samples = doc.RootElement.GetProperty("samples").Deserialize<List<CustomModelSample>>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        if (samples.Count is < 15 or > 20 || samples.Select(s => (s.Path, s.Block)).Distinct().Count() != samples.Count ||
            samples.Any(s => s.Block < 0 || s.Path.Contains("..", StringComparison.Ordinal) ||
                System.IO.Path.IsPathRooted(s.Path) || !s.Path.EndsWith(".DAT", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(s.TextureName) || string.IsNullOrWhiteSpace(s.Category)))
            throw new InvalidDataException("The comparison sample set is invalid.");
        return samples;
    }

    public static async Task<string> PrepareAsync(
        PythonWorker worker, AppearancePreviewWorkspace workspace,
        IReadOnlyList<RepresentativeSource> sources, IReadOnlyList<CustomModelSample> samples,
        ModelRecipe leftRecipe, ModelRecipe rightRecipe, IProgress<string>? progress, CancellationToken token,
        string selectedVariant, string? registryRoot = null)
    {
        var project = workspace.Project;
        var store = workspace.Store;
        var jobs = new List<JobManifest>();
        var ordered = new List<CustomModelSample>();
        foreach (var group in samples.GroupBy(s => s.Path, StringComparer.OrdinalIgnoreCase))
        {
            var source = sources.SingleOrDefault(s => s.RelativePath.Equals(group.Key, StringComparison.OrdinalIgnoreCase))
                ?? throw new CustomModelServiceException("The comparison set needs game files that are not available in an enabled Library.");
            var entry = store.AddEntry(project, source.SourcePath);
            var job = store.WriteEntryJobManifest(project, entry, source);
            job.PreviewBlockIndices = group.Select(s => s.Block).ToList();
            job.PreviewTextureNames = group.Select(s => s.TextureName).ToList();
            jobs.Add(job);
            ordered.AddRange(group);
        }
        progress?.Report("Preparing the 18 source samples");
        var analysis = await worker.AnalyzeManyAsync(jobs,
            System.IO.Path.Combine(project.WorkspacePath, "logs", "models-analysis.json"), cancellationToken: token);
        if (analysis.Count != jobs.Count || analysis.Any(row => !row.Completed || !row.ProcessAllowed))
            throw new CustomModelServiceException("Some comparison samples could not be read safely.");
        var root = System.IO.Path.Combine(project.WorkspacePath, "model-comparison");
        progress?.Report("Creating the left recipe samples");
        var baseline = await worker.PreviewAppearancesAsync(jobs, System.IO.Path.Combine(root, "default"),
            samples.Count, progress, token, exactSamples: true, customModelRoot: registryRoot,
            modelRecipe: leftRecipe, selectedVariant: selectedVariant);
        progress?.Report("Creating the right recipe samples");
        var custom = await worker.PreviewAppearancesAsync(jobs, System.IO.Path.Combine(root, "custom"),
            samples.Count, progress, token, exactSamples: true, customModelRoot: registryRoot,
            modelRecipe: rightRecipe, selectedVariant: selectedVariant);
        var left = JsonNode.Parse(await File.ReadAllTextAsync(baseline.Report.ReviewReport, token))!["textures"]!.AsArray();
        var right = JsonNode.Parse(await File.ReadAllTextAsync(custom.Report.ReviewReport, token))!["textures"]!.AsArray();
        if (left.Count != samples.Count || right.Count != samples.Count)
            throw new InvalidDataException("The comparison outputs do not match the sample set.");
        for (var i = 0; i < right.Count; i++)
        {
            if (left[i]!["texture_name"]!.GetValue<string>() != right[i]!["texture_name"]!.GetValue<string>() ||
                left[i]!["source_width"]!.GetValue<int>() != right[i]!["source_width"]!.GetValue<int>() ||
                left[i]!["source_height"]!.GetValue<int>() != right[i]!["source_height"]!.GetValue<int>() ||
                left[i]!["actual_scale"]!.GetValue<int>() != right[i]!["actual_scale"]!.GetValue<int>() ||
                left[i]!["materialized_scale"]!.GetValue<int>() != right[i]!["materialized_scale"]!.GetValue<int>())
                throw new InvalidDataException("The comparison samples are not paired correctly.");
            right[i]!["left_recipe_preview"] = left[i]!["selected_preview"]!.DeepClone();
            right[i]!["right_recipe_preview"] = right[i]!["selected_preview"]!.DeepClone();
            right[i]!["sample_label"] = ordered[i].Label;
            right[i]!["sample_category"] = ordered[i].Category;
        }
        var path = System.IO.Path.Combine(root, "comparison.json");
        await File.WriteAllTextAsync(path, new JsonObject
        {
            ["selected_variant"] = selectedVariant,
            ["textures"] = right.DeepClone()
        }.ToJsonString(), token);
        return path;
    }
}
