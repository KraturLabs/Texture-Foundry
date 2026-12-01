using System.Text.Json;
using FFXITextureLab.Core;

namespace FFXITextureLab.Core.Tests;

internal static class TestInstallationReconciliation
{
    public static Task<LocationReconciliationSummary> ReconcileLocationAsync(
        this FederatedLibrary library,
        string locationId,
        IProgress<LibraryProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var location = library.Locations().SingleOrDefault(item => item.Id == locationId) ??
            throw new KeyNotFoundException($"Unknown game location: {locationId}");
        return library.ReconcileInstallationAsync(
            new InstallationReconciliationTarget(location.Id, location.DisplayName, location.GameRoot),
            new TestCatalogProvider(Path.Combine(library.Root, "test-catalogs")), progress, cancellationToken);
    }

    public static Task<LocationReconciliationSummary> ReconcileInstallationForTestAsync(
        this FederatedLibrary library,
        InstallationReconciliationTarget target,
        CancellationToken cancellationToken = default) =>
        library.ReconcileInstallationAsync(
            target, new TestCatalogProvider(Path.Combine(library.Root, "test-catalogs")),
            cancellationToken: cancellationToken);

    private sealed class TestCatalogProvider(string root) : IInstallationCatalogProvider
    {
        public bool IsCurrent(string catalogPath, string tableFingerprint)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(catalogPath));
                return document.RootElement.TryGetProperty("table_fingerprint", out var fingerprint) &&
                       fingerprint.GetString() == tableFingerprint;
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                return false;
            }
        }

        public string CreateCandidatePath(string gameRoot)
        {
            Directory.CreateDirectory(root);
            return Path.Combine(root, $"catalog-{Guid.NewGuid():N}.json");
        }

        public Task<DatCatalog> BuildAsync(
            DiscoveryInventorySnapshot inventory,
            string outputPath,
            string? previousCatalogPath,
            IProgress<string>? progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entries = inventory.Files.Keys.Select(path => new
            {
                relative_path = path,
                workflow_status = "analyzable",
                category = "zone-scenery",
                identity_status = "known",
                category_display = "Zone scenery",
                eligible_texture_count = 1,
            }).ToArray();
            File.WriteAllText(outputPath, JsonSerializer.Serialize(new
            {
                schema_version = 1,
                generated_at_utc = DateTimeOffset.UtcNow,
                game_root = inventory.GameRoot,
                table_fingerprint = inventory.TableFingerprint,
                summary = new { texture_bearing_dat_files = entries.Length },
                entries,
                collections_schema_version = 1,
                collections = new[]
                {
                    new
                    {
                        id = "zone:test",
                        family = "world",
                        kind = "world-area",
                        label = "Test zone",
                        diagnostic = false,
                        dat_count = entries.Length,
                        dat_paths = inventory.Files.Keys.ToArray(),
                    },
                },
            }));
            return Task.FromResult(DatCatalog.Load(outputPath, inventory.GameRoot));
        }
    }
}
