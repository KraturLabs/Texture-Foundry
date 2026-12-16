using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace FFXITextureLab.Core;

public sealed record FederatedLibraryRelocationReport(
    bool Moved,
    int PointersRewritten,
    bool MigrationManifestRewritten,
    int JunctionsRetargeted);

/// <summary>
/// One-time move of the pre-1.0 <c>work\federated-library</c> folder to <c>work\storage</c>.
/// The folder is renamed in place on the same volume; afterwards the few persisted absolute
/// paths that pointed into the old folder (pack-generation pointers, the schema-migration audit
/// manifest and managed overlay junctions) are rewritten to the new prefix. The repair steps are
/// re-runnable, so an interruption after the rename is completed on the next call.
/// </summary>
public static class FederatedLibraryRelocation
{
    private const string FriendlyPackFolderName = "Texture Foundry Packs";
    private const string MigrationManifestFileName = "library.sqlite3.schema6-to-7.json";
    private static readonly string[] MigrationManifestPathFields =
        ["LivePath", "BackupPath", "StagedPath", "SwapBackupPath"];
    private static readonly JsonSerializerOptions PointerJson = new() { WriteIndented = false };
    private static readonly JsonSerializerOptions ManifestJson = new() { WriteIndented = true };

    /// <summary>
    /// Moves the legacy storage folder when it exists and repairs anything that still points at
    /// its old location. Returns <c>null</c> when nothing needed to change. Throws
    /// <see cref="InvalidOperationException"/> or <see cref="IOException"/> with a user-facing
    /// message when the move cannot proceed safely; nothing is changed in that case.
    /// </summary>
    public static FederatedLibraryRelocationReport? RelocateLegacyRootIfNeeded(string projectRoot)
    {
        var oldRoot = Path.TrimEndingDirectorySeparator(FederatedLibrary.LegacyDefaultRoot(projectRoot));
        var newRoot = Path.TrimEndingDirectorySeparator(FederatedLibrary.DefaultRoot(projectRoot));
        var moved = false;
        if (Directory.Exists(oldRoot))
        {
            MoveLegacyRoot(oldRoot, newRoot);
            moved = true;
        }
        if (!Directory.Exists(newRoot))
        {
            return null;
        }

        var pointers = RewriteGenerationPointers(newRoot, oldRoot);
        var manifest = RewriteMigrationManifest(newRoot, oldRoot);
        var junctions = RetargetJunctions(newRoot, oldRoot);
        return moved || pointers > 0 || manifest || junctions > 0
            ? new FederatedLibraryRelocationReport(moved, pointers, manifest, junctions)
            : null;
    }

    private static void MoveLegacyRoot(string oldRoot, string newRoot)
    {
        if ((File.GetAttributes(oldRoot) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                $"Texture Foundry's previous storage folder is a link, not a folder, so it was not moved: {oldRoot}");
        }
        if (Directory.Exists(newRoot))
        {
            if (Directory.EnumerateFiles(newRoot, "*", SearchOption.AllDirectories).Any())
            {
                throw new InvalidOperationException(
                    "Texture Foundry found texture storage in two places and did not change either of them." +
                    Environment.NewLine + Environment.NewLine +
                    $"Current: {newRoot}{Environment.NewLine}Previous: {oldRoot}" +
                    Environment.NewLine + Environment.NewLine +
                    "Move or remove the one you no longer need, then start Texture Foundry again.");
            }
            // Only empty folders remain here (for example from an aborted earlier start).
            Directory.Delete(newRoot, recursive: true);
        }
        if (CumulativeBatchWorkspace.HasActiveBatch(oldRoot))
        {
            throw new InvalidOperationException(
                "An enhancement is still running from the previous storage folder. " +
                "Stop or finish it, then start Texture Foundry again.");
        }
        try
        {
            // Probe only: the lock file lives inside the folder being renamed, so it must be
            // released again before the move.
            using var activityProbe = CumulativeBatchWorkspace.AcquireExclusiveLibraryActivityLock(oldRoot);
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidOperationException(
                "Texture Foundry's storage is still in use by another process. " +
                "Close it, then start Texture Foundry again.", error);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(newRoot)!);
        try
        {
            Directory.Move(oldRoot, newRoot);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                "Texture Foundry could not move its texture storage and left everything where it was." +
                Environment.NewLine + Environment.NewLine +
                $"From: {oldRoot}{Environment.NewLine}To: {newRoot}" +
                Environment.NewLine + Environment.NewLine +
                "Close any program that has that folder open (File Explorer, the game or its launcher), " +
                "then start Texture Foundry again.", error);
        }
    }

    private static int RewriteGenerationPointers(string newRoot, string oldRoot)
    {
        var viewRoot = Path.Combine(newRoot, "views");
        if (!Directory.Exists(viewRoot))
        {
            return 0;
        }
        var pointers = new List<string> { Path.Combine(viewRoot, "current.json") };
        var locationsRoot = Path.Combine(viewRoot, "locations");
        if (Directory.Exists(locationsRoot))
        {
            pointers.AddRange(Directory.EnumerateDirectories(locationsRoot)
                .Select(directory => Path.Combine(directory, "current.json")));
        }
        var rewritten = 0;
        foreach (var pointer in pointers.Where(File.Exists))
        {
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(File.ReadAllText(pointer));
            }
            catch (JsonException)
            {
                continue; // Damaged: the pack is built again.
            }
            if (parsed is not JsonObject document ||
                document["generationRoot"]?.GetValue<string>() is not { } generationRoot ||
                !TryReplacePrefix(generationRoot, oldRoot, newRoot, out var replacement))
            {
                continue;
            }
            document["generationRoot"] = replacement;
            AtomicJsonFile.Write(pointer, document, PointerJson);
            rewritten++;
        }
        return rewritten;
    }

    private static bool RewriteMigrationManifest(string newRoot, string oldRoot)
    {
        var manifestPath = Path.Combine(newRoot, MigrationManifestFileName);
        if (!File.Exists(manifestPath) ||
            JsonNode.Parse(File.ReadAllText(manifestPath)) is not JsonObject manifest)
        {
            return false;
        }
        var changed = false;
        foreach (var field in MigrationManifestPathFields)
        {
            if (manifest[field]?.GetValue<string>() is { } value &&
                TryReplacePrefix(value, oldRoot, newRoot, out var replacement))
            {
                manifest[field] = replacement;
                changed = true;
            }
        }
        if (changed)
        {
            AtomicJsonFile.Write(manifestPath, manifest, ManifestJson);
        }
        return changed;
    }

    private static int RetargetJunctions(string newRoot, string oldRoot)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }
        var oldGenerations = Path.Combine(oldRoot, "views", "generations");
        var newGenerations = Path.Combine(newRoot, "views", "generations");
        var junctions = new ManagedJunctionService();
        var retargeted = 0;
        foreach (var folder in OverlayFolders(newRoot))
        {
            foreach (var link in new DirectoryInfo(folder).EnumerateDirectories())
            {
                if ((link.Attributes & FileAttributes.ReparsePoint) == 0 ||
                    link.LinkTarget is not { } target ||
                    !TryReplacePrefix(Path.GetFullPath(target), oldGenerations, newGenerations, out var newTarget) ||
                    !Directory.Exists(newTarget))
                {
                    continue;
                }
                Directory.Delete(link.FullName, recursive: false);
                junctions.Create(link.FullName, newTarget);
                retargeted++;
            }
        }
        return retargeted;
    }

    /// <summary>
    /// Every folder that may hold a managed junction into this library: the XIPivot overlay root
    /// of each stored or legacy launcher connection, and the friendly pack folder beside storage.
    /// </summary>
    private static IEnumerable<string> OverlayFolders(string newRoot)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var friendly = Path.Combine(Path.GetDirectoryName(newRoot)!, FriendlyPackFolderName);
        if (Directory.Exists(friendly))
        {
            folders.Add(Path.GetFullPath(friendly));
        }
        foreach (var endpoint in KnownEndpoints(Path.Combine(newRoot, "library.sqlite3")))
        {
            if (Directory.Exists(endpoint.OverlayRoot))
            {
                folders.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(endpoint.OverlayRoot)));
            }
        }
        return folders;
    }

    private static IEnumerable<XipivotEndpoint> KnownEndpoints(string databasePath)
    {
        if (!File.Exists(databasePath))
        {
            yield break;
        }
        var gameRoots = new List<string>();
        var connections = new List<LauncherConnection>();
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT game_root FROM locations;";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    gameRoots.Add(reader.GetString(0));
                }
            }
            using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT id,location_id,kind,launcher_root,config_relative_path FROM launcher_connections;";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    if (!Enum.TryParse<LauncherKind>(reader.GetString(2), ignoreCase: true, out var kind))
                    {
                        continue;
                    }
                    var relative = reader.GetString(4);
                    connections.Add(new LauncherConnection(
                        reader.GetString(0), reader.GetString(1), kind, reader.GetString(3),
                        relative.Length == 0 ? null : relative, true, DateTimeOffset.UtcNow));
                }
            }
        }
        catch (SqliteException)
        {
            // An unreadable or older database is reported by FederatedLibrary when it opens.
            yield break;
        }
        foreach (var stored in connections)
        {
            if (LauncherIntegration.TryResolveEndpoint(stored, out var endpoint))
            {
                yield return endpoint;
            }
        }
        foreach (var gameRoot in gameRoots)
        {
            if (Directory.Exists(gameRoot) &&
                FederatedAttachmentService.TryLegacyEndpoint(gameRoot, out var endpoint))
            {
                yield return endpoint;
            }
        }
    }

    private static bool TryReplacePrefix(string path, string oldPrefix, string newPrefix, out string replacement)
    {
        var normalizedOld = Path.TrimEndingDirectorySeparator(oldPrefix);
        if (path.Equals(normalizedOld, StringComparison.OrdinalIgnoreCase))
        {
            replacement = Path.TrimEndingDirectorySeparator(newPrefix);
            return true;
        }
        var prefix = normalizedOld + Path.DirectorySeparatorChar;
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            replacement = Path.Combine(newPrefix, path[prefix.Length..]);
            return true;
        }
        replacement = path;
        return false;
    }
}
