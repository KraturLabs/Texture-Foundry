using System.Diagnostics;

namespace FFXITextureLab.Core;

/// <summary>Where an XIris install's material pack stands: nothing there; Texture Foundry's link; a link that leads to
/// Texture Foundry's pack through another install's link (Ascension through retail); a link to another of Texture
/// Foundry's folders, such as its enhanced textures, where XIris finds no maps; or someone else's folder or link.</summary>
public enum XirisLinkState
{
    NotSetUp,
    Ours,
    ThroughOther,
    WrongFolder,
    Theirs,
}

/// <summary>An XIris install: the folder holding its DLL, the material pack folder it reads, how that stands, and
/// where it leads when it isn't Texture Foundry's. GameRoot is the game it was found for, if any.</summary>
public sealed record XirisInstall(
    string Folder,
    string PackPath,
    XirisLinkState State,
    string? Leads,
    string? GameRoot);

/// <summary>Sets XIris up to read Texture Foundry's normal maps: a managed link at its material pack folder (XIris
/// src/native/material_maps.cpp: native.material_pack in xiris.ini, otherwise "materials" beside the DLL). Nothing
/// is forced: someone else's folder or link is only ever renamed, on request, and put back on undo.</summary>
public static class XirisIntegration
{
    public const string BackupName = "materials-before-texture-foundry";

    /// <summary>A folder holding the XIris renderer: a DLL whose version information names XIris by KraturLabs.
    /// ReShade's d3d8to9, dgVoodoo and other d3d8.dll wrappers don't match.</summary>
    public static bool IsXirisFolder(string folder)
    {
        try
        {
            return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.dll").Any(path =>
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                return info.ProductName == "XIris" && info.CompanyName == "KraturLabs";
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The folders an XIris install is usually in for a game: PlayOnlineViewer beside the FFXI folder,
    /// and each launcher's folder and its bootloader (Ashita).</summary>
    public static IEnumerable<string> CandidateFolders(string gameRoot, IEnumerable<string> launcherRoots)
    {
        var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(gameRoot))?.FullName;
        if (parent is not null) yield return Path.Combine(parent, "PlayOnlineViewer");
        foreach (var root in launcherRoots)
        {
            yield return root;
            yield return Path.Combine(root, "bootloader");
        }
    }

    /// <summary>native.material_pack from xiris.ini beside the DLL (key = value lines, ';' or '#' comments), or the
    /// default materials folder beside it.</summary>
    public static string PackPath(string folder)
    {
        var ini = Path.Combine(folder, "xiris.ini");
        if (File.Exists(ini))
        {
            foreach (var raw in File.ReadLines(ini))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] is ';' or '#') continue;
                var equals = line.IndexOf('=');
                if (equals > 0 && line[..equals].Trim().Equals("native.material_pack", StringComparison.OrdinalIgnoreCase))
                {
                    var value = line[(equals + 1)..].Trim().TrimEnd('\\', '/');
                    if (value.Length > 0) return Path.GetFullPath(Path.Combine(folder, value));
                }
            }
        }
        return Path.Combine(folder, "materials");
    }

    public static XirisInstall Inspect(string folder, string ourPack, string? gameRoot = null)
    {
        var pack = PackPath(folder);
        var ours = Normalize(ourPack);
        var junctions = new ManagedJunctionService();
        if (!junctions.PathExists(pack)) return new XirisInstall(folder, pack, XirisLinkState.NotSetUp, null, gameRoot);
        var info = new DirectoryInfo(pack);
        if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return new XirisInstall(folder, pack, XirisLinkState.Theirs, pack, gameRoot);
        }
        var immediate = info.LinkTarget is { } link ? Normalize(Path.Combine(Path.GetDirectoryName(pack)!, link)) : null;
        string? final;
        try
        {
            final = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName is { } resolved ? Normalize(resolved) : null;
        }
        catch (IOException)
        {
            final = null;   // (a broken chain is someone else's to fix)
        }
        var state = Same(immediate, ours) ? XirisLinkState.Ours
            : Same(final, ours) ? XirisLinkState.ThroughOther
            : InOurFolders(immediate, ours) || InOurFolders(final, ours) ? XirisLinkState.WrongFolder
            : XirisLinkState.Theirs;
        return new XirisInstall(folder, pack, state, state == XirisLinkState.Ours ? null : immediate ?? final, gameRoot);
    }

    /// <summary>Links the install's pack folder to Texture Foundry's. Someone else's folder or link is renamed to
    /// materials-before-texture-foundry only when <paramref name="replaceTheirs"/> says so.</summary>
    public static void SetUp(XirisInstall install, string ourPack, bool replaceTheirs)
    {
        EnsureNotRunning(install);
        Directory.CreateDirectory(ourPack);
        var current = Inspect(install.Folder, ourPack, install.GameRoot);
        string? renamed = null;
        switch (current.State)
        {
            case XirisLinkState.Ours:
            case XirisLinkState.ThroughOther:
                return;
            case XirisLinkState.Theirs when !replaceTheirs:
                throw new InvalidOperationException($"{current.PackPath} is already in use; it was left as it is.");
            case XirisLinkState.WrongFolder:
                EnsureWritable(current);
                Directory.Delete(current.PackPath, recursive: false);   // (only the link: nothing of theirs to keep)
                break;
            case XirisLinkState.Theirs:
                EnsureWritable(current);
                renamed = FreeBackupPath(current.PackPath);
                Directory.Move(current.PackPath, renamed);
                break;
        }
        try
        {
            EnsureWritable(current);
            new ManagedJunctionService().Create(current.PackPath, ourPack);
        }
        catch when (renamed is not null)
        {
            Directory.Move(renamed, current.PackPath);
            throw;
        }
    }

    /// <summary>Removes Texture Foundry's link and puts back what it renamed, if anything.</summary>
    public static void Remove(XirisInstall install, string ourPack)
    {
        EnsureNotRunning(install);
        var current = Inspect(install.Folder, ourPack, install.GameRoot);
        if (current.State != XirisLinkState.Ours) return;
        EnsureWritable(current);
        var junctions = new ManagedJunctionService();
        junctions.RemoveLeaf(current.PackPath, ourPack);
        // The most recent rename is the last one in the materials-before-texture-foundry(-2, -3...) series.
        var folder = Path.GetDirectoryName(current.PackPath)!;
        string? latest = null;
        for (var (suffix, candidate) = (1, Path.Combine(folder, BackupName)); junctions.PathExists(candidate);
             suffix++, candidate = Path.Combine(folder, $"{BackupName}-{suffix}"))
        {
            latest = candidate;
        }
        if (latest is not null)
        {
            Directory.Move(latest, current.PackPath);
        }
    }

    private static void EnsureNotRunning(XirisInstall install)
    {
        var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(install.Folder))?.FullName ?? install.Folder;
        FederatedAttachmentService.EnsureGameNotRunning(install.GameRoot ?? install.Folder, parent);
    }

    /// <summary>Fails before anything changes, saying what to do, where Windows protects the folder (Program Files).</summary>
    private static void EnsureWritable(XirisInstall install)
    {
        var folder = Path.GetDirectoryName(install.PackPath)!;
        try
        {
            var probe = Path.Combine(folder, $".texture-foundry-{Guid.NewGuid():N}");
            Directory.CreateDirectory(probe);
            Directory.Delete(probe);
        }
        catch (UnauthorizedAccessException error)
        {
            throw new InvalidOperationException(
                $"Windows doesn't let Texture Foundry change {folder}. Close Texture Foundry, right-click its shortcut, " +
                "choose Run as administrator, and try again in Normal Maps settings. You only need to do this once.", error);
        }
    }

    private static string FreeBackupPath(string pack)
    {
        var folder = Path.GetDirectoryName(pack)!;
        var junctions = new ManagedJunctionService();
        var candidate = Path.Combine(folder, BackupName);
        for (var suffix = 2; junctions.PathExists(candidate); suffix++)
        {
            candidate = Path.Combine(folder, $"{BackupName}-{suffix}");
        }
        return candidate;
    }

    /// <summary>Inside the Library (the pack is its normal-maps/xiris) or the normal-map folders beside it.</summary>
    private static bool InOurFolders(string? path, string ours)
    {
        if (path is null || Path.GetDirectoryName(Path.GetDirectoryName(ours)) is not { } library) return false;
        return FederatedLibrary.IsPathInside(path, library) || FederatedLibrary.IsPathInside(path,
            Path.Combine(Path.GetDirectoryName(library) ?? library, FederatedLibrary.NormalMapViewFolderName));
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool Same(string? a, string? b) => a is not null && b is not null &&
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
}
