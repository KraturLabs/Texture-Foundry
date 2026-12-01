using System.Text.Json;
using FFXITextureLab.Core;

namespace FFXITextureLab.SmokeTests;

internal static class ThreeXSmokeFixtures
{
    public static void WriteCurrentAssets(PackEntry entry, int[] blocks, string[] names)
    {
        var processPath = entry.ProcessReportPath!;
        var processRoot = Path.GetDirectoryName(processPath)!;
        var reviewRoot = Path.Combine(processRoot, "review");
        Directory.CreateDirectory(reviewRoot);
        var processTextures = new List<object>();
        var reviewTextures = new List<object>();
        for (var index = 0; index < blocks.Length; index++)
        {
            var block = blocks[index];
            var name = names[index];
            string WriteAsset(string folder, string contents)
            {
                var directory = Path.Combine(reviewRoot, folder);
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, $"block-{block}.png");
                File.WriteAllText(path, contents);
                return path;
            }

            var prepared = Path.Combine(processRoot, "prepared-3x", $"block-{block}.png");
            Directory.CreateDirectory(Path.GetDirectoryName(prepared)!);
            File.WriteAllText(prepared, $"prepared-{block}");
            var current = WriteAsset("prepared-3x", $"current-{block}");
            var palette = WriteAsset("palette-locked-3x", $"palette-{block}");
            var color = WriteAsset("protected-color-pop-3x", $"color-{block}");
            var palettePreview = WriteAsset(Path.Combine("rgb-preview", "palette-locked-3x"), $"pp-{block}");
            var colorPreview = WriteAsset(Path.Combine("rgb-preview", "protected-color-pop-3x"), $"cp-{block}");
            processTextures.Add(new
            {
                block_index = block,
                texture_name = name,
                prepared_3x = prepared,
                prepared_3x_sha256 = FileHash.Sha256(prepared),
            });
            reviewTextures.Add(new
            {
                block_index = block,
                texture_name = name,
                current_3x = current,
                palette_locked_3x = palette,
                color_pop_3x = color,
                palette_locked_3x_preview = palettePreview,
                color_pop_3x_preview = colorPreview,
            });
        }

        File.WriteAllText(processPath, JsonSerializer.Serialize(new
        {
            status = "completed",
            eligible_texture_count = blocks.Length,
            completed_texture_count = blocks.Length,
            review_report = Path.Combine(reviewRoot, "report.json"),
            textures = processTextures,
        }));
        File.WriteAllText(Path.Combine(reviewRoot, "report.json"), JsonSerializer.Serialize(new
        {
            color_pop_amount = 0.6,
            textures = reviewTextures,
        }));
    }
}
