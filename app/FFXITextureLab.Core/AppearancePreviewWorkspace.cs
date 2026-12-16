namespace FFXITextureLab.Core;

/// <summary>
/// Owns one disposable appearance-comparison project. A workspace lock prevents a
/// second app instance from sweeping a comparison that is still open.
/// </summary>
public sealed class AppearancePreviewWorkspace : IDisposable, IAsyncDisposable
{
    private const string WorkspaceLockName = ".appearance-preview.lock";
    private const string CoordinationLockName = ".appearance-preview-coordination.lock";

    private readonly FileStream _workspaceLock;
    private bool _disposed;

    private AppearancePreviewWorkspace(
        PackProjectStore store,
        PackProject project,
        FileStream workspaceLock)
    {
        Store = store;
        Project = project;
        _workspaceLock = workspaceLock;
    }

    public PackProjectStore Store { get; }
    public PackProject Project { get; }

    public static AppearancePreviewWorkspace Create(string libraryRoot, string gameRoot)
    {
        var root = PreviewRoot(libraryRoot);
        Directory.CreateDirectory(root);
        using var coordination = AcquireCoordinationLock(root);
        // GitHub #4: projects sit right under a short root; the old deep layout passed 260 characters.
        var store = new PackProjectStore(root, root);
        SweepStaleCore(store.ProjectsRoot);
        SweepStaleCore(LegacyProjectsRoot(libraryRoot));
        var project = store.Create("Preview", gameRoot);
        try
        {
            var workspaceLock = new FileStream(
                Path.Combine(project.WorkspacePath, WorkspaceLockName),
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None);
            return new AppearancePreviewWorkspace(store, project, workspaceLock);
        }
        catch
        {
            DeleteWorkspace(project.WorkspacePath, store.ProjectsRoot);
            throw;
        }
    }

    public static int SweepStale(string libraryRoot)
    {
        var root = PreviewRoot(libraryRoot);
        if (!Directory.Exists(root))
        {
            return SweepStaleCore(LegacyProjectsRoot(libraryRoot));
        }
        using var coordination = AcquireCoordinationLock(root);
        return SweepStaleCore(root) + SweepStaleCore(LegacyProjectsRoot(libraryRoot));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _workspaceLock.Dispose();
        try
        {
            DeleteWorkspace(Project.WorkspacePath, Store.ProjectsRoot);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // A later comparison sweep retries cleanup without hiding the completed review.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _workspaceLock.Dispose();
        try
        {
            await Task.Run(() => DeleteWorkspace(Project.WorkspacePath, Store.ProjectsRoot));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // A later comparison sweep retries cleanup without hiding the completed review.
        }
    }

    private static int SweepStaleCore(string projectsRoot)
    {
        if (!Directory.Exists(projectsRoot))
        {
            return 0;
        }
        EnsurePlainDirectory(projectsRoot);
        var removed = 0;
        foreach (var workspace in Directory.EnumerateDirectories(projectsRoot, "*", SearchOption.TopDirectoryOnly))
        {
            EnsureContained(workspace, projectsRoot);
            EnsurePlainDirectory(workspace);
            var lockPath = Path.Combine(workspace, WorkspaceLockName);
            FileStream? staleLock = null;
            try
            {
                if (File.Exists(lockPath))
                {
                    staleLock = new FileStream(
                        lockPath,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.None);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            staleLock?.Dispose();
            try
            {
                DeleteWorkspace(workspace, projectsRoot);
                removed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // In use by another program; it must not stop this comparison. A later sweep gets it.
            }
        }
        return removed;
    }

    private static void DeleteWorkspace(string workspace, string projectsRoot)
    {
        EnsureContained(workspace, projectsRoot);
        if (!Directory.Exists(workspace))
        {
            return;
        }
        EnsurePlainTree(workspace);
        Directory.Delete(workspace, recursive: true);
    }

    private static FileStream AcquireCoordinationLock(string root) => new(
        Path.Combine(root, CoordinationLockName),
        FileMode.OpenOrCreate,
        FileAccess.ReadWrite,
        FileShare.None);

    private static string PreviewRoot(string libraryRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        return Path.GetFullPath(Path.Combine(libraryRoot, "pv"));
    }

    private static string LegacyProjectsRoot(string libraryRoot) =>
        Path.GetFullPath(Path.Combine(libraryRoot, "appearance-preview-runtime", "work", "app-projects"));

    private static void EnsurePlainTree(string root)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.TryPop(out var directory))
        {
            EnsurePlainDirectory(directory.FullName);
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException(
                        $"Refusing to remove a linked appearance-preview path: {item.FullName}");
                }
                if (item is DirectoryInfo child)
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static void EnsurePlainDirectory(string path)
    {
        if ((new DirectoryInfo(path).Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException(
                $"Refusing to use a linked appearance-preview directory: {path}");
        }
    }

    private static void EnsureContained(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        if (Path.IsPathRooted(relative) || relative.Equals("..", StringComparison.Ordinal) ||
            relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Appearance-preview workspace escaped its managed root.");
        }
    }
}
