namespace FFXITextureLab.Core;

public sealed record GeneratedTextureResetSummary(
    int BuiltDatCount,
    int EnhancedObjectCount,
    int PackGenerationCount,
    int QueueItemCount,
    int StoredObjectFileCount,
    int RemovedWorkspaceCount,
    int DeferredCleanupCount);

public sealed record ReusableProcessingCacheSummary(long Bytes, int FileCount)
{
    public bool HasData => Bytes > 0 || FileCount > 0;
}

public sealed partial class FederatedLibrary
{
    public ReusableProcessingCacheSummary ReusableProcessingCache(string projectRoot)
    {
        var cacheRoot = RequireManagedProcessingCacheRoot(projectRoot);
        if (!Directory.Exists(cacheRoot))
        {
            return new ReusableProcessingCacheSummary(0, 0);
        }

        long bytes = 0;
        var files = 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(cacheRoot));
        while (pending.TryPop(out var directory))
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException(
                    $"Refusing to inspect a linked processing-cache directory: {directory.FullName}");
            }
            foreach (var file in directory.EnumerateFiles())
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException(
                        $"Refusing to inspect a linked processing-cache file: {file.FullName}");
                }
                bytes = checked(bytes + file.Length);
                files++;
            }
            foreach (var child in directory.EnumerateDirectories())
            {
                if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException(
                        $"Refusing to inspect a linked processing-cache directory: {child.FullName}");
                }
                pending.Push(child);
            }
        }
        return new ReusableProcessingCacheSummary(bytes, files);
    }

    public ReusableProcessingCacheSummary ClearReusableProcessingCache(string projectRoot)
    {
        var summary = ReusableProcessingCache(projectRoot);
        var cacheRoot = RequireManagedProcessingCacheRoot(projectRoot);
        if (Directory.Exists(cacheRoot))
        {
            Directory.Delete(cacheRoot, recursive: true);
        }
        return summary;
    }

    /// <summary>
    /// Removes every generated texture result and disposable processing workspace while retaining
    /// registered installations, their source inventories, the catalog, exclusions, and legacy
    /// import markers. Callers must detach all live XIPivot overlays before invoking this method.
    /// </summary>
    public GeneratedTextureResetSummary ResetAllGeneratedTextures(string projectRoot)
    {
        var normalizedProjectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        var expectedLibraryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(DefaultRoot(normalizedProjectRoot)));
        if (!Root.Equals(expectedLibraryRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The enhanced-texture reset can only operate on this project's managed texture library.");
        }
        using var resetActivityLock = CumulativeBatchWorkspace.AcquireExclusiveLibraryActivityLock(Root);
        if (CumulativeBatchWorkspace.HasActiveBatch(Root))
        {
            throw new InvalidOperationException(
                "Stop or finish the current enhancement before resetting enhanced textures.");
        }

        var builtDats = CountRows("built_dat_variants");
        var enhancedObjects = CountRows("enhanced_objects");
        var packGenerations = CountRows("pack_generations");
        var queueItems = CountRows("enhancement_queue");
        var storedFiles = Directory.Exists(ObjectRoot)
            ? Directory.EnumerateFiles(ObjectRoot, "*", SearchOption.AllDirectories).Count()
            : 0;

        var legacyPointer = Path.Combine(ViewRoot, "current.json");
        var friendlyLinks = CollectFriendlyPackLinks();
        var quarantineRoot = Path.Combine(Root, "reset-quarantine", Guid.NewGuid().ToString("N"));
        var staged = StageResetPaths(ResetPaths(), legacyPointer, quarantineRoot, normalizedProjectRoot);

        try
        {
            using var writeLease = AcquireSerializedWrite();
            using var transaction = BeginSerializedWrite();
            try
            {
                ExecuteInTransaction(transaction, "DELETE FROM selections;");
                ExecuteInTransaction(transaction, "DELETE FROM enhancement_queue;");
                ExecuteInTransaction(transaction, "DELETE FROM pack_membership;");
                ExecuteInTransaction(transaction, "DELETE FROM pack_generations;");
                ExecuteInTransaction(transaction, "DELETE FROM verified_objects;");
                ExecuteInTransaction(transaction, "DELETE FROM preferred_built_variants;");
                ExecuteInTransaction(transaction, "DELETE FROM active_built_recipes;");
                ExecuteInTransaction(transaction, "DELETE FROM built_dat_variants;");
                ExecuteInTransaction(transaction, "DELETE FROM enhanced_objects;");
                ExecuteInTransaction(transaction, "DELETE FROM legacy_checkpoints;");
                ExecuteInTransaction(transaction, "DELETE FROM legacy_custom_membership;");
                ExecuteInTransaction(transaction,
                    "DELETE FROM library_settings WHERE key IN ('texture_packs','active_texture_pack','active_texture_pack_pinned');");
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
        catch
        {
            RestoreStagedResetPaths(staged, quarantineRoot);
            throw;
        }

        var deferredCleanup = RemoveFriendlyPackLinks(friendlyLinks);
        try
        {
            if (Directory.Exists(quarantineRoot))
            {
                Directory.Delete(quarantineRoot, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            deferredCleanup++;
        }
        Directory.CreateDirectory(ObjectRoot);
        Directory.CreateDirectory(ViewRoot);

        return new GeneratedTextureResetSummary(
            builtDats, enhancedObjects, packGenerations, queueItems, storedFiles,
            staged.Count(item => item.IsDirectory), deferredCleanup);
    }

    // Their order names the folders inside reset-quarantine (d-00, d-01...): add only at the end.
    private string[] ResetPaths() =>
    [
        ObjectRoot,
        Path.Combine(ViewRoot, "generations"),
        Path.Combine(ViewRoot, "locations"),
        Path.Combine(Root, "r"),
        Path.Combine(Root, "runtime"),
        Path.Combine(Root, "appearance-preview-runtime"),
        Path.Combine(Root, "pv"),
        Path.Combine(Path.GetDirectoryName(Root) ?? Root, "cache", "cleaner-v1"),
    ];

    /// <summary>
    /// Finishes a Reset that was cut off (power, crash) or could not delete its folder: puts the textures back
    /// when the database still has them, deletes them when it doesn't.
    /// </summary>
    private void FinishInterruptedReset()
    {
        var quarantine = Path.Combine(Root, "reset-quarantine");
        if (!Directory.Exists(quarantine) || !Directory.EnumerateDirectories(quarantine).Any())
        {
            return;
        }
        try
        {
            using var activityLock = CumulativeBatchWorkspace.AcquireExclusiveLibraryActivityLock(Root);
            var committed = CountRows("built_dat_variants") + CountRows("enhanced_objects") +
                CountRows("pack_generations") == 0;
            foreach (var folder in Directory.GetDirectories(quarantine))
            {
                if (committed)
                {
                    // Tens of GB: in the background, and whatever is left goes at the next start.
                    _ = Task.Run(() => TryDeleteDirectory(new DirectoryInfo(folder)));
                    continue;
                }
                var staged = ResetPaths()
                    .Select((path, index) => new StagedResetPath(path, Path.Combine(folder, $"d-{index:D2}"), true))
                    .Append(new StagedResetPath(Path.Combine(ViewRoot, "current.json"),
                        Path.Combine(folder, "f-current.json"), false))
                    .Where(item => PathExists(item.Staged))
                    .ToArray();
                // New textures were saved since, so which of the two the database means is unknown: leave both.
                if (staged.Any(item => item.IsDirectory
                        ? Directory.Exists(item.Original) && Directory.EnumerateFileSystemEntries(item.Original).Any()
                        : File.Exists(item.Original)))
                {
                    continue;
                }
                foreach (var item in staged.Where(item => item.IsDirectory && Directory.Exists(item.Original)))
                {
                    Directory.Delete(item.Original);
                }
                RestoreStagedResetPaths(staged, folder);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // A Reset is running in another window, or a file is in use: the next start tries again.
        }
    }

    public string? CurrentLocationPackRoot(string locationId)
    {
        var location = Locations().SingleOrDefault(item => item.Id == locationId);
        if (location is null)
        {
            return null;
        }
        var pointer = Path.Combine(ViewRoot, "locations", locationId, "current.json");
        var generationRoot = ReadPackGenerationRoot(pointer);
        if (generationRoot is null)
        {
            return null;
        }
        var packRoot = Path.GetFullPath(Path.Combine(
            generationRoot, $"Texture Lab - {SanitizeViewName(location.DisplayName)}"));
        var containedPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(generationRoot)) +
                              Path.DirectorySeparatorChar;
        return packRoot.StartsWith(containedPrefix, StringComparison.OrdinalIgnoreCase) && Directory.Exists(packRoot)
            ? packRoot
            : null;
    }

    /// <summary>
    /// Presents the current generation through a stable, human-readable junction. The generated
    /// DAT files remain hard-linked to the content-addressed object library; this adds no data copy.
    /// </summary>
    public string? EnsureFriendlyLocationPackRoot(string locationId)
    {
        var location = Locations().SingleOrDefault(item => item.Id == locationId);
        var target = CurrentLocationPackRoot(locationId);
        if (location is null || target is null)
        {
            return null;
        }

        var friendlyRoot = FriendlyPackRoot();
        Directory.CreateDirectory(friendlyRoot);
        var allGenerationsRoot = Path.GetFullPath(Path.Combine(ViewRoot, "generations"));
        var locationGenerationsRoot = Path.GetFullPath(Path.Combine(ViewRoot, "generations", locationId));
        var junctions = new ManagedJunctionService();

        // A renamed installation should not leave an obsolete friendly doorway behind.
        foreach (var directory in new DirectoryInfo(friendlyRoot).GetDirectories())
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                continue;
            }
            try
            {
                var existingTarget = junctions.ResolveTargetInside(directory.FullName, allGenerationsRoot);
                var desiredName = SanitizeViewName(location.DisplayName);
                if (IsPathInside(existingTarget, locationGenerationsRoot) &&
                    !directory.Name.Equals(desiredName, StringComparison.OrdinalIgnoreCase))
                {
                    junctions.RemoveLeaf(directory.FullName, existingTarget);
                }
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
            {
                // This is an unrelated reparse point outside the managed generation tree.
            }
        }

        var friendlyPath = Path.Combine(friendlyRoot, SanitizeViewName(location.DisplayName));
        if (PathExists(friendlyPath))
        {
            if ((File.GetAttributes(friendlyPath) & FileAttributes.ReparsePoint) == 0)
            {
                friendlyPath += $" - {locationId[..Math.Min(8, locationId.Length)]}";
            }
            else
            {
                try
                {
                    var existingTarget = junctions.ResolveTargetInside(friendlyPath, allGenerationsRoot);
                    if (!IsPathInside(existingTarget, locationGenerationsRoot))
                    {
                        friendlyPath += $" - {locationId[..Math.Min(8, locationId.Length)]}";
                    }
                    else
                    {
                        if (existingTarget.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)),
                                StringComparison.OrdinalIgnoreCase))
                        {
                            return friendlyPath;
                        }
                        junctions.RemoveLeaf(friendlyPath, existingTarget);
                    }
                }
                catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
                {
                    friendlyPath += $" - {locationId[..Math.Min(8, locationId.Length)]}";
                }
            }
        }

        if (PathExists(friendlyPath))
        {
            if ((File.GetAttributes(friendlyPath) & FileAttributes.ReparsePoint) == 0)
            {
                throw new IOException($"The friendly pack folder is already occupied: {friendlyPath}");
            }
            var existingTarget = junctions.ResolveTargetInside(friendlyPath, allGenerationsRoot);
            if (!IsPathInside(existingTarget, locationGenerationsRoot))
            {
                throw new IOException($"The friendly pack folder is already used by another installation: {friendlyPath}");
            }
            if (existingTarget.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)),
                    StringComparison.OrdinalIgnoreCase))
            {
                return friendlyPath;
            }
            junctions.RemoveLeaf(friendlyPath, existingTarget);
        }

        junctions.Create(friendlyPath, target);
        return friendlyPath;
    }

    private string FriendlyPackRoot() => Path.GetFullPath(Path.Combine(
        Directory.GetParent(Root)?.FullName ?? Root,
        "Texture Foundry Packs"));

    internal static bool IsPathInside(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return !Path.IsPathRooted(relative) &&
               !relative.Equals("..", StringComparison.Ordinal) &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private IReadOnlyList<(string Link, string Target)> CollectFriendlyPackLinks()
    {
        var friendlyRoot = FriendlyPackRoot();
        if (!Directory.Exists(friendlyRoot))
        {
            return [];
        }
        var generationsRoot = Path.GetFullPath(Path.Combine(ViewRoot, "generations"));
        var junctions = new ManagedJunctionService();
        var links = new List<(string Link, string Target)>();
        foreach (var directory in new DirectoryInfo(friendlyRoot).GetDirectories())
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                continue;
            }
            try
            {
                var target = junctions.ResolveTargetInside(directory.FullName, generationsRoot);
                links.Add((directory.FullName, target));
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
            {
                // Never remove an unexpected link from the user-facing folder.
            }
        }
        return links;
    }

    private int RemoveFriendlyPackLinks(IReadOnlyList<(string Link, string Target)> links)
    {
        var deferred = 0;
        foreach (var link in links)
        {
            try
            {
                var attributes = File.GetAttributes(link.Link);
                if ((attributes & FileAttributes.ReparsePoint) == 0)
                {
                    deferred++;
                    continue;
                }
                Directory.Delete(link.Link, recursive: false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                               FileNotFoundException or DirectoryNotFoundException)
            {
                deferred++;
            }
        }
        var friendlyRoot = FriendlyPackRoot();
        try
        {
            if (Directory.Exists(friendlyRoot) && !Directory.EnumerateFileSystemEntries(friendlyRoot).Any())
            {
                Directory.Delete(friendlyRoot, recursive: false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            deferred++;
        }
        return deferred;
    }

    private static bool PathExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private int CountRows(string table)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed record StagedResetPath(string Original, string Staged, bool IsDirectory);

    private static IReadOnlyList<StagedResetPath> StageResetPaths(
        IReadOnlyList<string> directoryPaths,
        string filePath,
        string quarantineRoot,
        string projectRoot)
    {
        var candidates = directoryPaths
            .Select((path, index) => (Path: Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
                Staged: Path.Combine(quarantineRoot, $"d-{index:D2}"), IsDirectory: true))
            .Append((Path: Path.GetFullPath(filePath), Staged: Path.Combine(quarantineRoot, "f-current.json"),
                IsDirectory: false))
            .ToArray();
        var rootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot)) +
                         Path.DirectorySeparatorChar;
        foreach (var candidate in candidates)
        {
            if (!candidate.Path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Refusing to stage a reset path outside the project: {candidate.Path}");
            }
            if (candidate.IsDirectory && Directory.Exists(candidate.Path) &&
                (new DirectoryInfo(candidate.Path).Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException(
                    $"Refusing to move a linked directory during reset: {candidate.Path}");
            }
        }

        var staged = new List<StagedResetPath>();
        try
        {
            Directory.CreateDirectory(quarantineRoot);
            foreach (var candidate in candidates)
            {
                if (candidate.IsDirectory)
                {
                    if (!Directory.Exists(candidate.Path))
                    {
                        continue;
                    }
                    Directory.Move(candidate.Path, candidate.Staged);
                }
                else
                {
                    if (!File.Exists(candidate.Path))
                    {
                        continue;
                    }
                    File.Move(candidate.Path, candidate.Staged);
                }
                staged.Add(new StagedResetPath(candidate.Path, candidate.Staged, candidate.IsDirectory));
            }
            return staged;
        }
        catch
        {
            RestoreStagedResetPaths(staged, quarantineRoot);
            throw;
        }
    }

    private static void RestoreStagedResetPaths(
        IReadOnlyList<StagedResetPath> staged,
        string quarantineRoot)
    {
        foreach (var item in staged.Reverse())
        {
            if (item.IsDirectory)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(item.Original)!);
                Directory.Move(item.Staged, item.Original);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(item.Original)!);
                File.Move(item.Staged, item.Original);
            }
        }
        if (Directory.Exists(quarantineRoot) && !Directory.EnumerateFileSystemEntries(quarantineRoot).Any())
        {
            Directory.Delete(quarantineRoot, recursive: false);
        }
    }

    private string RequireManagedProcessingCacheRoot(string projectRoot)
    {
        var normalizedProjectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        var expectedLibraryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(DefaultRoot(normalizedProjectRoot)));
        if (!Root.Equals(expectedLibraryRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The processing-cache action can only operate on this project's managed texture library.");
        }
        var cacheRoot = Path.GetFullPath(Path.Combine(normalizedProjectRoot, "work", "cache", "cleaner-v1"));
        var expectedPrefix = normalizedProjectRoot + Path.DirectorySeparatorChar;
        if (!cacheRoot.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The reusable processing cache is outside the project.");
        }
        if (Directory.Exists(cacheRoot) &&
            (new DirectoryInfo(cacheRoot).Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException(
                $"Refusing to remove a linked processing-cache directory: {cacheRoot}");
        }
        return cacheRoot;
    }
}
