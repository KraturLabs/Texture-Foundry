using System.Text.Json;
using FFXITextureLab.Core;

return await TextureLabCli.RunAsync(args);

internal static class TextureLabCli
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length == 4 && args[0].Equals("scan-location", StringComparison.OrdinalIgnoreCase))
            {
                await ScanLocationAsync(args[1], args[2], args[3]);
                return 0;
            }
            if (args.Length == 2 && args[0].Equals("overlap-report", StringComparison.OrdinalIgnoreCase))
            {
                using var library = OpenLibrary(args[1]);
                Console.WriteLine(JsonSerializer.Serialize(library.OverlapReport(), JsonOptions));
                return 0;
            }
            if (args.Length == 3 && args[0].Equals("import-legacy", StringComparison.OrdinalIgnoreCase))
            {
                using var library = OpenLibrary(args[1]);
                var store = new PackProjectStore(args[2]);
                var report = await library.ImportLegacyProjectsAsync(store,
                    new SynchronousProgress<LibraryProgress>(value =>
                        Console.Error.WriteLine($"{value.Phase}: {value.Completed:N0}/{value.Total:N0}")));
                Console.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
                return 0;
            }
            if (args.Length == 4 && args[0].Equals("import-catalog", StringComparison.OrdinalIgnoreCase))
            {
                using var library = OpenLibrary(args[1]);
                var catalog = DatCatalog.Load(args[2], args[3]);
                library.ImportLogicalCatalog(catalog);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    top_level_nodes = library.LogicalNodes().Count,
                    catalog = Path.GetFullPath(args[2]),
                }, JsonOptions));
                return 0;
            }
            if (args.Length == 2 && args[0].Equals("materialize-imported", StringComparison.OrdinalIgnoreCase))
            {
                using var library = OpenLibrary(args[1]);
                var candidates = library.ImportedPackCandidates();
                var report = await library.MaterializePackViewsAsync(candidates,
                    new SynchronousProgress<LibraryProgress>(value =>
                        Console.Error.WriteLine($"{value.Phase}: {value.Completed:N0}/{value.Total:N0}")));
                Console.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
                return 0;
            }
            if (args.Length == 2 && args[0].Equals("validate-offline", StringComparison.OrdinalIgnoreCase))
            {
                using var library = OpenLibrary(args[1]);
                Console.WriteLine(JsonSerializer.Serialize(library.ValidateCurrentPackOffline(), JsonOptions));
                return 0;
            }
            if (args.Length == 4 && args[0].Equals("select-node", StringComparison.OrdinalIgnoreCase) &&
                bool.TryParse(args[3], out var selected))
            {
                using var library = OpenLibrary(args[1]);
                library.SetLogicalSelection(args[2], selected);
                Console.WriteLine(JsonSerializer.Serialize(library.SelectionSummary(), JsonOptions));
                return 0;
            }
            if (args.Length == 2 && args[0].Equals("queue-selected", StringComparison.OrdinalIgnoreCase))
            {
                using var library = OpenLibrary(args[1]);
                Console.WriteLine(JsonSerializer.Serialize(library.QueueSelectedEnhancements(), JsonOptions));
                return 0;
            }
            if (args.Length == 3 && args[0].Equals("reset-generated", StringComparison.OrdinalIgnoreCase))
            {
                using var library = OpenLibrary(args[1]);
                var attachmentService = new FederatedAttachmentService();
                var detached = 0;
                foreach (var location in library.Locations())
                {
                    foreach (var connection in library.LauncherConnections(location.Id).Where(item => item.Enabled))
                    {
                        if (LauncherIntegration.TryResolveEndpoint(connection, out var endpoint))
                        {
                            detached += attachmentService.DetachLocation(
                                location.Id, location.DisplayName, location.GameRoot, library.ViewRoot, endpoint);
                        }
                    }
                }
                var report = library.ResetAllGeneratedTextures(args[2]);
                Console.WriteLine(JsonSerializer.Serialize(new { detached_overlays = detached, reset = report }, JsonOptions));
                return 0;
            }
            if (args.Length is 3 or 4 && args[0].Equals("enhance-queued", StringComparison.OrdinalIgnoreCase))
            {
                var batchSize = args.Length == 4 && int.TryParse(args[3], out var parsed) ? parsed : 8;
                using var library = OpenLibrary(args[1]);
                var runner = new CumulativeEnhancementRunner(library, new PythonWorker(args[2]));
                var completed = 0;
                var failed = 0;
                while (true)
                {
                    var result = await runner.RunNextBatchAsync(batchSize,
                        new SynchronousProgress<LibraryProgress>(value =>
                            Console.Error.WriteLine($"{value.Phase}: {value.Completed:N0}/{value.Total:N0} {value.Message}")));
                    completed += result.Completed;
                    failed += result.Failed;
                    if (result.CrashError is not null) Console.Error.WriteLine(result.CrashError);
                    if (result.StopRun) throw new IOException(result.CrashError);
                    if (result.Attempted == 0 || result.Queue.QueuedSourceCount == 0)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            completed,
                            failed,
                            queue = result.Queue,
                        }, JsonOptions));
                        break;
                    }
                }
                return failed == 0 ? 0 : 1;
            }
            Console.Error.WriteLine("Usage:");
            Console.Error.WriteLine("  scan-location <library-root> <friendly-name> <game-root>");
            Console.Error.WriteLine("  overlap-report <library-root>");
            Console.Error.WriteLine("  import-legacy <library-root> <project-root>");
            Console.Error.WriteLine("  import-catalog <library-root> <catalog-json> <game-root>");
            Console.Error.WriteLine("  materialize-imported <library-root>");
            Console.Error.WriteLine("  validate-offline <library-root>");
            Console.Error.WriteLine("  select-node <library-root> <node-id> <true|false>");
            Console.Error.WriteLine("  queue-selected <library-root>");
            Console.Error.WriteLine("  reset-generated <library-root> <project-root>");
            Console.Error.WriteLine("  enhance-queued <library-root> <project-root> [batch-size]");
            return 2;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task ScanLocationAsync(string libraryRoot, string displayName, string gameRoot)
    {
        using var library = OpenLibrary(libraryRoot);
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRoot));
        var location = library.Locations().SingleOrDefault(item =>
            item.GameRoot.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase));
        var progress = new SynchronousProgress<LibraryProgress>(value =>
            Console.Error.WriteLine($"{value.Phase}: {value.Completed:N0}/{value.Total:N0}"));
        var projectRoot = ProjectLocator.FindProjectRoot();
        var summary = await library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(
                location?.Id, location?.DisplayName ?? displayName, location?.GameRoot ?? normalizedRoot),
            new PythonWorker(projectRoot), progress);
        Console.WriteLine(JsonSerializer.Serialize(summary, JsonOptions));
    }

    internal static FederatedLibrary OpenLibrary(string libraryRoot, string? projectRoot = null)
    {
        if (projectRoot is null)
        {
            try
            {
                projectRoot = ProjectLocator.FindProjectRoot();
            }
            catch (DirectoryNotFoundException)
            {
                // Explicit custom library paths remain usable outside a Texture Foundry project.
                return new FederatedLibrary(libraryRoot);
            }
        }

        var requestedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryRoot));
        var defaultRoot = Path.TrimEndingDirectorySeparator(FederatedLibrary.DefaultRoot(projectRoot));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!requestedRoot.Equals(defaultRoot, comparison))
        {
            return new FederatedLibrary(libraryRoot);
        }

        FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(projectRoot);
        return new FederatedLibrary(defaultRoot);
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
