using System.Text.Json;
using FFXITextureLab.Core;

namespace FFXITextureLab.SmokeTests;

internal static class CatalogSmokeTests
{
    public static void Run(
        string testRoot,
        string gameRoot,
        string datDirectory,
        string sourceDat,
        byte[] sourceBytes,
        string unknownDat,
        string blockedDat)
    {
        var catalogPath = Path.Combine(testRoot, "work", "dat-catalog", "catalog.json");
        Directory.CreateDirectory(Path.GetDirectoryName(catalogPath)!);
        File.WriteAllText(
            catalogPath,
            JsonSerializer.Serialize(new
            {
                schema_version = 1,
                generated_at_utc = DateTimeOffset.UtcNow,
                game_root = gameRoot,
                summary = new
                {
                    dat_files_scanned = 3,
                    texture_bearing_dat_files = 3,
                    known_dat_files = 1,
                    unknown_dat_files = 2,
                },
                entries = new object[]
                {
                    new
                    {
                        relative_path = "ROM/1/35.DAT",
                        identity_status = "known",
                        display_name = "Bastok Markets scenery",
                        category = "zone-scenery",
                        confidence = "verified",
                        identity_evidence = new[] { new { source = "Test evidence", source_ref = "test" } },
                        byte_count = sourceBytes.Length,
                        layout = "block-container",
                        workflow_status = "analyzable",
                        texture_count = 65,
                        eligible_texture_count = 34,
                        protected_texture_count = 31,
                        unsupported_processing_texture_count = 0,
                        format_counts = new Dictionary<string, int> { ["DXT3"] = 65 },
                        dimensions = new[] { "128x128" },
                        texture_names = new[] { "model s_stone" },
                    },
                    new
                    {
                        relative_path = "ROM/1/36.DAT",
                        identity_status = "unknown",
                        display_name = "Unknown DAT",
                        category = "unknown",
                        confidence = "unknown",
                        identity_evidence = Array.Empty<object>(),
                        byte_count = 4,
                        layout = "block-container",
                        workflow_status = "analyzable",
                        texture_count = 2,
                        eligible_texture_count = 1,
                        protected_texture_count = 1,
                        unsupported_processing_texture_count = 0,
                        format_counts = new Dictionary<string, int> { ["DXT1"] = 2 },
                        dimensions = new[] { "64x64" },
                        texture_names = new[] { "mystery wall" },
                    },
                    new
                    {
                        relative_path = "ROM/1/37.DAT",
                        identity_status = "unknown",
                        display_name = "Unknown DAT",
                        category = "unknown",
                        confidence = "unknown",
                        identity_evidence = Array.Empty<object>(),
                        byte_count = 3,
                        layout = "block-container",
                        workflow_status = "needs-format-support",
                        texture_count = 0,
                        eligible_texture_count = 0,
                        protected_texture_count = 0,
                        unsupported_processing_texture_count = 0,
                        format_counts = new Dictionary<string, int>(),
                        dimensions = Array.Empty<string>(),
                        texture_names = Array.Empty<string>(),
                    },
                },
            }));

        var catalog = DatCatalog.Load(catalogPath, gameRoot);
        SmokeAssert.That(catalog.Entries.Count == 3 && catalog.Summary.KnownDatFiles == 1,
            "Catalog summary or entries did not load");
        var knownEntry = catalog.Entries.Single(entry => entry.RelativePath == "ROM/1/35.DAT");
        SmokeAssert.That(knownEntry.Matches("Bastok DXT3") && knownEntry.CategoryDisplay == "Scenery",
            "Known catalog searching or category display failed");
        var unknownEntry = catalog.Entries.Single(entry => entry.RelativePath == "ROM/1/36.DAT");
        SmokeAssert.That(unknownEntry.Matches("mystery wall") && unknownEntry.CategoryDisplay == "Unknown",
            "Unknown catalog texture-name searching failed");
        SmokeAssert.That(catalog.ResolveSourcePath(knownEntry) == sourceDat,
            "Catalog did not resolve the selected DAT inside the game root");

        var blockedEntry = catalog.Entries.Single(entry => entry.RelativePath == "ROM/1/37.DAT");
        var blockedRejected = false;
        try
        {
            catalog.ResolveSourcePath(blockedEntry);
        }
        catch (InvalidOperationException)
        {
            blockedRejected = true;
        }
        SmokeAssert.That(blockedRejected, "Catalog allowed a needs-format-support DAT into the workflow");

        File.AppendAllText(unknownDat, "changed");
        var staleRejected = false;
        try
        {
            catalog.ResolveSourcePath(unknownEntry);
        }
        catch (InvalidDataException)
        {
            staleRejected = true;
        }
        SmokeAssert.That(staleRejected, "Catalog allowed a DAT whose size changed after the scan");
        // A catalog built before collections existed must still load and browse normally.
        SmokeAssert.That(!catalog.HasCollections && catalog.Collections.Count == 0,
            "A collection-free catalog should report no collections rather than failing");
        SmokeAssert.That(DatCatalogLocator.FindCatalogPath(testRoot, gameRoot) == catalogPath,
            "Catalog lookup did not find the catalog scanned from this game root");
        var wrongClientRejected = false;
        try
        {
            DatCatalogLocator.FindCatalogPath(testRoot, Path.Combine(testRoot, "other-client"));
        }
        catch (FileNotFoundException)
        {
            wrongClientRejected = true;
        }
        SmokeAssert.That(wrongClientRejected, "Catalog lookup fell back to a catalog from another client");
        SmokeAssert.That(ProjectLocator.FindProjectRoot(datDirectory) == testRoot, "Project root discovery failed");
        SmokeAssert.That(File.Exists(blockedDat), "Catalog fixture did not preserve the blocked source DAT");
    }
}
