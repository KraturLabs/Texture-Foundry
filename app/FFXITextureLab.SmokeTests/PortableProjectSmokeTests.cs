using System.Text.Json;
using FFXITextureLab.Core;

namespace FFXITextureLab.SmokeTests;

internal static class PortableProjectSmokeTests
{
    public static void Run(
        string testRoot,
        string gameRoot,
        string datDirectory,
        PackProjectStore projectStore)
    {
        var firstDat = Path.Combine(datDirectory, "41.DAT");
        var secondDat = Path.Combine(datDirectory, "42.DAT");
        File.WriteAllBytes(firstDat, [4, 1, 4, 1]);
        File.WriteAllBytes(secondDat, [4, 2, 4, 2]);
        var project = projectStore.Create("Portable Demo", gameRoot);
        var firstEntry = projectStore.AddEntry(project, firstDat);
        projectStore.AddEntry(project, secondDat);
        firstEntry.RequestedVariant = BuildVariants.Enhanced4X;
        var reviewRoot = Path.Combine(firstEntry.WorkspacePath, "artifacts", "review");
        Directory.CreateDirectory(reviewRoot);
        var reviewReport = Path.Combine(reviewRoot, "report.json");
        var decisions = Path.Combine(reviewRoot, "review-decisions.json");
        File.WriteAllText(reviewReport, JsonSerializer.Serialize(new ReviewReport
        {
            Textures =
            [
                new ReviewTexture { BlockIndex = 22, TextureName = "model demo" },
                new ReviewTexture { BlockIndex = 23, TextureName = "model retained" },
            ],
        }));
        var decisionStore = new ReviewDecisionStore();
        decisionStore.EnsureComplete(reviewReport, decisions);
        decisionStore.SetIncluded(reviewReport, decisions, 22, included: false);
        firstEntry.ReviewDecisionsPath = decisions;
        project.ApprovedVariant = BuildVariants.Enhanced4X;
        project.BuildReportPath = Path.Combine(project.WorkspacePath, "artifacts", "build-report.json");
        project.InstalledActive = true;
        projectStore.Save(project);

        var transfer = new PortableProjectTransfer();
        var exportPath = Path.Combine(testRoot, "portable-demo.json");
        transfer.Export(project, exportPath);
        var json = File.ReadAllText(exportPath);
        SmokeAssert.That(!json.Contains(gameRoot, StringComparison.OrdinalIgnoreCase) &&
            !json.Contains(project.WorkspacePath, StringComparison.OrdinalIgnoreCase) &&
            !json.Contains("buildReportPath", StringComparison.OrdinalIgnoreCase) &&
            !json.Contains("installedActive", StringComparison.OrdinalIgnoreCase),
            "Portable export included an absolute path or forbidden generated/install state");

        var document = transfer.Read(exportPath);
        SmokeAssert.That(document.Entries.Count == 2 &&
            document.Entries[0].RelativeDatPath == "ROM/1/41.DAT" &&
            document.Entries[0].PendingTextureIntents.Single() is { KeepOriginal: true, BlockIndex: 22 },
            "Portable export did not derive Keep original intent from the current Review decisions");

        var threeXJson = json
            .Replace("\"historicalRequestedAppearance\": \"color-pop-4x\"",
                "\"historicalRequestedAppearance\": \"color-pop-3x\"", StringComparison.Ordinal)
            .Replace("\"historicalRequestedVariant\": \"color-pop-4x\"",
                "\"historicalRequestedVariant\": \"color-pop-3x\"", StringComparison.Ordinal);
        var threeXPath = Path.Combine(testRoot, "portable-3x.json");
        File.WriteAllText(threeXPath, threeXJson);
        var threeXDocument = transfer.Read(threeXPath);
        SmokeAssert.That(threeXDocument.HistoricalRequestedAppearance == BuildVariants.Enhanced3X &&
                threeXDocument.Entries[0].HistoricalRequestedVariant == BuildVariants.Enhanced3X,
            "Portable metadata did not round-trip an Enhanced color 3x intent");

        var projectCountBeforeImport = projectStore.LoadAll(includeArchived: true).Count;
        var imported = transfer.Import(projectStore, exportPath, gameRoot);
        SmokeAssert.That(imported.NameAdjusted &&
            imported.Project.Name == "Portable Demo (imported)" &&
            projectStore.LoadAll(includeArchived: true).Count == projectCountBeforeImport + 1,
            "Portable import did not visibly and deterministically resolve a name collision");
        SmokeAssert.That(imported.Project.Entries.All(entry =>
                entry.Stages.Single(stage => stage.Name == "Analyze").Status == JobStageStatus.Ready &&
                entry.BuildReportPath is null && entry.ReviewDecisionsPath is null &&
                entry.BuiltPackRoot is null) &&
            imported.Project.ApprovedVariant is null &&
            imported.Project.BuildReportPath is null &&
            !imported.Project.InstalledActive &&
            imported.Project.PendingIntentCount() == 1,
            "Portable import trusted generated, approval, or install state instead of resetting the workflow");
        SmokeAssert.That(transfer.CreateDocument(imported.Project).Entries[0]
                .PendingTextureIntents.Single().BlockIndex == 22,
            "Portable pending intent did not survive an import and re-export round trip");
        SmokeAssert.That(project.InstalledActive && project.BuildReportPath is not null,
            "Portable import modified the unrelated source project");

        var duplicate = transfer.Import(projectStore, exportPath, gameRoot);
        SmokeAssert.That(duplicate.PortableIdAlreadyPresent &&
            duplicate.Project.Name == "Portable Demo (imported 2)",
            "Portable import did not visibly preserve a duplicate portable ID as a new local project");

        VerifyRejectedImportCases(testRoot, gameRoot, secondDat, projectStore, transfer, json);
        VerifyAtomicWritesAndRecovery(testRoot, projectStore, transfer, project);
    }

    private static void VerifyRejectedImportCases(
        string testRoot,
        string gameRoot,
        string secondDat,
        PackProjectStore projectStore,
        PortableProjectTransfer transfer,
        string json)
    {
        var hashMismatchPath = Path.Combine(testRoot, "portable-hash-mismatch.json");
        File.WriteAllText(hashMismatchPath, json.Replace(
            FileHash.Sha256(secondDat), new string('0', 64), StringComparison.Ordinal));
        var hashMismatchRejected = false;
        try
        {
            transfer.Import(projectStore, hashMismatchPath, gameRoot);
        }
        catch (InvalidDataException error)
        {
            hashMismatchRejected = error.Message.Contains("hash", StringComparison.OrdinalIgnoreCase);
        }
        SmokeAssert.That(hashMismatchRejected, "Portable import accepted a DAT with a mismatched source hash");

        var missingPath = Path.Combine(testRoot, "portable-missing.json");
        File.WriteAllText(missingPath, json.Replace("ROM/1/42.DAT", "ROM/1/404.DAT", StringComparison.Ordinal));
        var missingRejected = false;
        try
        {
            transfer.Import(projectStore, missingPath, gameRoot);
        }
        catch (FileNotFoundException)
        {
            missingRejected = true;
        }
        SmokeAssert.That(missingRejected, "Portable import accepted a missing local DAT");

        foreach (var unsafePath in new[] { "../outside.DAT", "C:/outside.DAT", "ROM/1/42.DAT:stream" })
        {
            var path = Path.Combine(testRoot, $"portable-unsafe-{Guid.NewGuid():N}.json");
            File.WriteAllText(path, json.Replace("ROM/1/42.DAT", unsafePath, StringComparison.Ordinal));
            var rejected = false;
            try
            {
                transfer.Import(projectStore, path, gameRoot);
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }
            SmokeAssert.That(rejected, $"Portable import accepted unsafe path {unsafePath}");
        }

        var futurePath = Path.Combine(testRoot, "portable-future.json");
        File.WriteAllText(futurePath, json.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99", StringComparison.Ordinal));
        var futureRejected = false;
        try
        {
            transfer.Import(projectStore, futurePath, gameRoot);
        }
        catch (InvalidDataException error)
        {
            futureRejected = error.Message.Contains("Unsupported", StringComparison.OrdinalIgnoreCase);
        }
        SmokeAssert.That(futureRejected, "Portable import accepted a future schema");

        var corruptPath = Path.Combine(testRoot, "portable-corrupt.json");
        File.WriteAllText(corruptPath, "{ definitely-not-json");
        var corruptRejected = false;
        try
        {
            transfer.Import(projectStore, corruptPath, gameRoot);
        }
        catch (InvalidDataException)
        {
            corruptRejected = true;
        }
        SmokeAssert.That(corruptRejected, "Portable import accepted corrupt JSON");

        foreach (var invalidJson in new[]
                 {
                     json.Replace("\"historicalRequestedVariant\": \"color-pop-4x\"",
                         "\"historicalRequestedVariant\": \"invented-variant\"", StringComparison.Ordinal),
                     json.Replace("\"keepOriginal\": true", "\"keepOriginal\": false", StringComparison.Ordinal),
                 })
        {
            var path = Path.Combine(testRoot, $"portable-invalid-intent-{Guid.NewGuid():N}.json");
            File.WriteAllText(path, invalidJson);
            var rejected = false;
            try
            {
                transfer.Read(path);
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }
            SmokeAssert.That(rejected, "Portable import accepted unknown appearance or non-Keep-original intent");
        }
    }

    private static void VerifyAtomicWritesAndRecovery(
        string testRoot,
        PackProjectStore projectStore,
        PortableProjectTransfer transfer,
        PackProject project)
    {
        var exportFailureDirectory = Path.Combine(testRoot, "portable-export-failure.json");
        Directory.CreateDirectory(exportFailureDirectory);
        var exportFailureRejected = false;
        try
        {
            transfer.Export(project, exportFailureDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            exportFailureRejected = true;
        }
        SmokeAssert.That(exportFailureRejected &&
            !Directory.EnumerateFiles(testRoot, "portable-export-failure.json.*.tmp").Any(),
            "A failed portable export was not atomic");

        var atomicPath = Path.Combine(testRoot, "atomic-concurrency.json");
        Parallel.For(0, 32, index => AtomicJsonFile.Write(
            atomicPath,
            new { index },
            new JsonSerializerOptions()));
        using (JsonDocument.Parse(File.ReadAllText(atomicPath)))
        {
        }
        SmokeAssert.That(!Directory.EnumerateFiles(testRoot, "atomic-concurrency.json.*.tmp").Any(),
            "Concurrent atomic writers collided or left temporary files behind");

        var brokenProjectDirectory = Path.Combine(projectStore.ProjectsRoot, "broken-project");
        Directory.CreateDirectory(brokenProjectDirectory);
        File.WriteAllText(Path.Combine(brokenProjectDirectory, "project.json"), "{ broken");
        var recoveryStore = new PackProjectStore(testRoot);
        var recoveredProjects = recoveryStore.LoadAll(includeArchived: true);
        SmokeAssert.That(recoveredProjects.Count > 0 && recoveryStore.LoadWarnings.Any(warning =>
                warning.Contains("broken-project", StringComparison.OrdinalIgnoreCase)),
            "One corrupt project manifest still prevented healthy projects from loading");
    }
}
