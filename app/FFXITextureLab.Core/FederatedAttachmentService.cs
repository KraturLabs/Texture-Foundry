using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace FFXITextureLab.Core;

public sealed record FederatedAttachmentResult(
    string LocationId,
    string GenerationId,
    LauncherKind LauncherKind,
    string LauncherRoot,
    string PivotIniPath,
    string OverlayRoot,
    string PivotBackupPath,
    IReadOnlyList<string> OverlayNames,
    IReadOnlyList<string> JunctionPaths,
    IReadOnlyList<string> TargetPaths,
    bool Activated);

public sealed record LauncherDetachRequest(
    string LocationId,
    string LocationName,
    string GameRoot,
    LauncherConnection Connection);

/// <summary>The launcher is linked to the pack of another Texture Foundry folder, which may since be gone.</summary>
public sealed class OtherTextureFoundryLinkException(string target) : InvalidOperationException(
    $"Another Texture Foundry folder is connected to this launcher: {target}. To use this one instead, choose " +
    "Reconnect textures, which appears once this folder has enhanced textures. Only the link is replaced; no textures " +
    "are deleted.");

/// <summary>Cleanup was refused before anything changed. CanForget: every blocker is a launcher whose XIPivot is
/// missing or unreadable, so the preflight passes with forgetUnavailable.</summary>
public sealed class LauncherCleanupBlockedException(string message, bool canForget) : InvalidOperationException(message)
{
    public bool CanForget { get; } = canForget;
}

public sealed class LauncherDetachPlan
{
    internal LauncherDetachPlan(
        string managedViewRoot, IReadOnlyList<PlannedLauncherDetach> connections, bool replaceOtherFoundry,
        bool skipOtherFoundry)
    {
        ReplaceOtherFoundry = replaceOtherFoundry;
        SkipOtherFoundry = skipOtherFoundry;
        ManagedViewRoot = managedViewRoot;
        Connections = connections;
    }

    internal bool ReplaceOtherFoundry { get; }
    internal bool SkipOtherFoundry { get; }
    internal string ManagedViewRoot { get; }
    internal IReadOnlyList<PlannedLauncherDetach> Connections { get; }
    public int ConnectionCount => Connections.Count;
    public int VerifiedAbsentCount => Connections.Count(item => item.VerifiedAbsent);
}

internal sealed record PlannedLauncherDetach(
    LauncherDetachRequest Request,
    XipivotEndpoint Endpoint,
    bool VerifiedAbsent);

public sealed class ManagedJunctionService
{
    public bool PathExists(string path) =>
        File.Exists(path) || Directory.Exists(path) || TryReadAttributes(path, out _);

    public void Create(string linkPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Managed XIPivot junctions require Windows.");
        }
        var link = Path.GetFullPath(linkPath);
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        if (!Directory.Exists(target))
        {
            throw new DirectoryNotFoundException($"The junction target does not exist: {target}");
        }
        if (PathExists(link))
        {
            throw new IOException($"The managed junction path is already occupied: {link}");
        }
        RejectCmdExpansion(link);
        RejectCmdExpansion(target);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Arguments = $"/d /c mklink /J \"{link}\" \"{target}\"";
        using var process = Process.Start(start) ?? throw new IOException("Windows did not start the junction helper.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new IOException($"Windows could not create the managed junction: {error}{output}".Trim());
        }
        try
        {
            Verify(link, target);
        }
        catch
        {
            // A link left behind here would block every later attach and detach.
            try
            {
                Directory.Delete(link, recursive: false);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // The caller needs the failed check, not this one.
            }
            throw;
        }
    }

    public void Verify(string linkPath, string expectedTargetPath)
    {
        var link = Path.GetFullPath(linkPath);
        if (!TryReadAttributes(link, out var attributes) || (attributes & FileAttributes.ReparsePoint) == 0)
        {
            throw new InvalidDataException($"The managed overlay is not a directory reparse point: {link}");
        }
        var resolved = new DirectoryInfo(link).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        if (resolved is null ||
            !FinalPath(resolved).Equals(FinalPath(expectedTargetPath), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The managed overlay junction points to an unexpected target.");
        }
    }

    public void RemoveLeaf(string linkPath, string expectedTargetPath)
    {
        Verify(linkPath, expectedTargetPath);
        Directory.Delete(Path.GetFullPath(linkPath), recursive: false);
        if (TryReadAttributes(linkPath, out _))
        {
            throw new IOException("The managed junction leaf was not removed.");
        }
    }

    /// <summary>
    /// The link's target, written under <paramref name="allowedRoot"/> as the caller spells it, so it compares
    /// equal to the caller's own paths even when that root is itself reached through a link.
    /// </summary>
    public string ResolveTargetInside(string linkPath, string allowedRoot)
    {
        var link = Path.GetFullPath(linkPath);
        if (!TryReadAttributes(link, out var attributes) || (attributes & FileAttributes.ReparsePoint) == 0)
        {
            throw new InvalidDataException($"The managed overlay is not a directory reparse point: {link}");
        }
        var resolved = new DirectoryInfo(link).ResolveLinkTarget(returnFinalTarget: true)?.FullName ??
            throw new InvalidDataException("The managed overlay junction target could not be resolved.");
        var finalRoot = FinalPath(allowedRoot);
        var finalTarget = FinalPath(resolved);
        PathGuard.EnsureInside(finalTarget, finalRoot,
            "The existing Texture Foundry overlay points outside the managed pack generations.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            Path.Combine(allowedRoot, Path.GetRelativePath(finalRoot, finalTarget))));
    }

    /// <summary>
    /// The target of a link into any Texture Foundry folder's pack generations, whether or not that folder still
    /// exists; null for ordinary folders and for links to anything else.
    /// </summary>
    internal static string? PackTarget(string linkPath)
    {
        var target = new DirectoryInfo(Path.GetFullPath(linkPath)).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        return target is not null && Regex.IsMatch(
            Path.TrimEndingDirectorySeparator(target),
            @"\\views\\generations\\(?:[^\\]+\\){1,2}Texture Lab(?: Upscale| - [^\\]+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            ? target
            : null;
    }

    /// <summary>The path with every link and substituted drive in its existing part resolved.</summary>
    internal static string FinalPath(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!OperatingSystem.IsWindows())
        {
            return full;
        }
        for (var existing = full; existing is not null; existing = Path.GetDirectoryName(existing))
        {
            // 0x02000000 (FILE_FLAG_BACKUP_SEMANTICS) lets CreateFile open a folder; 7 shares everything, 3 opens existing.
            using var handle = CreateFile(existing, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            var buffer = new StringBuilder(32768);
            if (handle.IsInvalid || GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0) == 0)
            {
                continue;
            }
            var final = buffer.ToString();
            final = final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + final[8..]
                : final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final[4..]
                : final;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                Path.Combine(final, Path.GetRelativePath(existing, full))));
        }
        return full;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(
        SafeFileHandle file, StringBuilder path, uint length, uint flags);

    private static bool TryReadAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            attributes = default;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    private static void RejectCmdExpansion(string path)
    {
        // The quotes in the mklink command protect & and ^, but not a quote or a %NAME% pair.
        if (path.IndexOfAny(['"', '\r', '\n']) >= 0 || Regex.IsMatch(path, "%[^%]+%"))
        {
            throw new InvalidDataException("Managed junction paths contain unsupported Windows command characters.");
        }
    }
}

public sealed class FederatedAttachmentService(
    ManagedJunctionService? junctions = null,
    Action<string, string>? ensureGameNotRunning = null)
{
    private readonly ManagedJunctionService _junctions = junctions ?? new ManagedJunctionService();
    private readonly Action<string, string> _ensureGameNotRunning = ensureGameNotRunning ?? EnsureGameNotRunning;

    // XIPivot shows overlay names to players, in pivot.ini and as folders in its overlay root.
    // Release 1.0.0 still used the prototype's "Texture Lab" names. Those are recognized as this
    // app's own, so the next attach renames an existing connection in place instead of leaving
    // the old entry loaded beside the new one.
    private const string OverlayPrefix = "Texture Foundry - ";
    private const string LegacyOverlayPrefix = "Texture Lab - ";
    private const string SharedOverlayName = OverlayPrefix + "Shared";
    private const string LegacySharedOverlayName = LegacyOverlayPrefix + "Shared";

    // Folder names inside each pack generation. They are internal storage, not shown by XIPivot,
    // and stay unchanged so packs built by earlier releases keep attaching.
    private const string SharedViewFolder = "Texture Lab Upscale";

    private static string LocationViewFolder(string friendly) => $"Texture Lab - {friendly}";

    private static (string Location, string Shared) OverlayNames(string friendly, bool legacy) => legacy
        ? (LegacyOverlayPrefix + friendly, LegacySharedOverlayName)
        // Windower keeps its overlays in one comma-separated setting.
        : (OverlayPrefix + friendly.Replace(',', '_'), SharedOverlayName);

    /// <param name="replaceOtherFoundry">
    /// Also removes links another Texture Foundry folder made (never what they point to). Only for an action the
    /// user takes on that game or launcher; automatic work leaves them alone, or two copies would fight over it.
    /// </param>
    /// <param name="skipOtherFoundry">Leaves those links and their settings entries alone instead of blocking.</param>
    /// <param name="forgetUnavailable">Also passes launchers whose XIPivot is missing or unreadable.</param>
    public LauncherDetachPlan PreflightLauncherDetach(
        string managedViewRoot,
        IReadOnlyList<LauncherDetachRequest> requests,
        bool replaceOtherFoundry = false,
        bool skipOtherFoundry = false,
        bool forgetUnavailable = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedViewRoot);
        ArgumentNullException.ThrowIfNull(requests);
        var planned = new List<PlannedLauncherDetach>(requests.Count);
        var blockers = new List<string>();
        var canForget = true;
        foreach (var request in requests)
        {
            if (!request.Connection.LocationId.Equals(request.LocationId, StringComparison.Ordinal))
            {
                throw new ArgumentException("A launcher cleanup request belongs to a different game location.",
                    nameof(requests));
            }

            try
            {
                var diagnostic = LauncherIntegration.Inspect(request.Connection);
                if (!diagnostic.IsReady)
                {
                    // Without the launcher folder there is no link or settings entry left to remove.
                    if (forgetUnavailable || diagnostic.Code == LauncherDiagnosticCode.MissingLauncherFolder)
                    {
                        _ensureGameNotRunning(request.GameRoot, request.Connection.LauncherRoot);
                        continue;
                    }
                    blockers.Add(CleanupBlocker(request, $"{diagnostic.Status}: {diagnostic.Detail}"));
                    continue;
                }
                _ensureGameNotRunning(request.GameRoot, diagnostic.Endpoint!.LauncherRoot);
                var snapshot = InspectCleanupSnapshot(
                    request.LocationId, request.LocationName, managedViewRoot, diagnostic.Endpoint,
                    replaceOtherFoundry, skipOtherFoundry);
                planned.Add(new PlannedLauncherDetach(request, diagnostic.Endpoint, snapshot.IsAbsent));
            }
            catch (Exception error) when (IsCleanupInspectionFailure(error))
            {
                canForget = false;
                blockers.Add(CleanupBlocker(request, error.Message));
            }
        }

        if (blockers.Count > 0)
        {
            throw new LauncherCleanupBlockedException(
                "Texture Foundry could not verify cleanup, so no library or generated-texture state was changed." +
                Environment.NewLine + Environment.NewLine +
                string.Join(Environment.NewLine + Environment.NewLine, blockers) +
                Environment.NewLine + Environment.NewLine +
                "Close the game, or restore these launcher connections, then retry.", canForget);
        }
        return new LauncherDetachPlan(Path.GetFullPath(managedViewRoot), planned, replaceOtherFoundry, skipOtherFoundry);
    }

    public int DetachLauncherConnections(LauncherDetachPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var removed = 0;
        foreach (var connection in plan.Connections)
        {
            removed += DetachLocation(
                connection.Request.LocationId,
                connection.Request.LocationName,
                connection.Request.GameRoot,
                plan.ManagedViewRoot,
                connection.Endpoint,
                plan.ReplaceOtherFoundry,
                plan.SkipOtherFoundry);
        }
        return removed;
    }

    public FederatedAttachmentResult Attach(
        string locationId,
        string locationName,
        string gameRoot,
        string generationRoot,
        bool activate = true) =>
        Attach(locationId, locationName, gameRoot, generationRoot, LegacyEndpoint(gameRoot), activate);

    public FederatedAttachmentResult Attach(
        string locationId,
        string locationName,
        string gameRoot,
        string generationRoot,
        XipivotEndpoint endpoint,
        bool activate = true,
        bool replaceOtherFoundry = false)
    {
        _ensureGameNotRunning(gameRoot, endpoint.LauncherRoot);
        generationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(generationRoot));
        var generation = Path.GetFileName(generationRoot);
        if (string.IsNullOrWhiteSpace(generation))
        {
            throw new InvalidDataException("The pack generation has no stable identity.");
        }
        var pivotIni = endpoint.ConfigurationPath;
        using var installLock = AcquireLock(pivotIni);
        var original = File.ReadAllText(pivotIni);
        var overlayRoot = endpoint.OverlayRoot;
        if (!Directory.Exists(overlayRoot))
        {
            throw new DirectoryNotFoundException($"XIPivot's root_path does not exist: {overlayRoot}");
        }

        var friendly = Sanitize(locationName);
        var key = locationId[..Math.Min(locationId.Length, 8)].ToLowerInvariant();
        var names = OverlayNames(friendly, legacy: false);
        var targets = new List<(string Name, string Link, string Target)>();
        var deltaTarget = Path.Combine(generationRoot, LocationViewFolder(friendly));
        if (Directory.Exists(deltaTarget))
        {
            targets.Add((names.Location, Path.Combine(overlayRoot, names.Location), deltaTarget));
        }
        var sharedTarget = Path.Combine(generationRoot, SharedViewFolder);
        if (Directory.Exists(sharedTarget))
        {
            targets.Add((names.Shared, Path.Combine(overlayRoot, names.Shared), sharedTarget));
        }
        if (targets.Count == 0)
        {
            throw new InvalidDataException("This generation has no shared or named-delta view for the location.");
        }

        var created = new List<(string Link, string Target)>();
        var removed = new List<(string Link, string Target)>();
        string? backup = null;
        try
        {
            var generationsRoot = ManagedGenerationsRoot(generationRoot, locationId);
            var legacyPrefix = $"texture-lab-{key}-";
            var ownLinkNames = OwnLinkNames(overlayRoot, generationsRoot, locationId);
            var replaceNames = XipivotConfiguration.ReadOverlayValues(endpoint, original)
                .Where(name => ownLinkNames.Contains(name) || IsManagedOverlayName(name, friendly, legacyPrefix))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (var name in replaceNames.Union(ownLinkNames, StringComparer.OrdinalIgnoreCase))
            {
                var link = Path.Combine(overlayRoot, name);
                // The launcher configuration can outlive its junction when a worktree is
                // removed or the junction leaf is deleted manually. Treat only an absent
                // leaf as stale configuration; occupied folders and foreign junctions
                // must still pass the containment checks below and fail closed.
                if (!_junctions.PathExists(link))
                {
                    continue;
                }
                var oldTarget = ResolveManagedTarget(link, generationsRoot, replaceOtherFoundry);
                _junctions.RemoveLeaf(link, oldTarget);
                removed.Add((link, oldTarget));
            }
            // Some launchers regenerate pivot.ini and remove third-party overlay entries while
            // leaving Texture Foundry's junction behind. Recover only the exact friendly/shared
            // paths we are about to create, and only when their targets still resolve inside this
            // installation's managed generation tree. Ordinary folders and foreign junctions
            // remain collisions and fail closed.
            foreach (var target in targets.Where(item =>
                         !replaceNames.Contains(item.Name, StringComparer.OrdinalIgnoreCase) &&
                         _junctions.PathExists(item.Link)))
            {
                string oldTarget;
                try
                {
                    oldTarget = ResolveManagedTarget(target.Link, generationsRoot, replaceOtherFoundry);
                }
                catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
                {
                    throw new IOException(
                        $"The managed junction path is already occupied: {target.Link}", error);
                }
                _junctions.RemoveLeaf(target.Link, oldTarget);
                removed.Add((target.Link, oldTarget));
            }
            foreach (var target in targets)
            {
                _junctions.Create(target.Link, target.Target);
                created.Add((target.Link, target.Target));
            }
            var backupRoot = Path.Combine(generationRoot, "attachment-backups", key);
            Directory.CreateDirectory(backupRoot);
            backup = Path.Combine(backupRoot, $"pivot-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}.ini");
            File.Copy(pivotIni, backup, overwrite: false);
            if (activate)
            {
                WriteAtomically(pivotIni, XipivotConfiguration.ReplaceManagedOverlays(
                    endpoint, original, key, replaceNames, targets.Select(item => item.Name)));
                var active = XipivotConfiguration.ReadOverlayValues(endpoint, File.ReadAllText(pivotIni));
                var expectedTail = targets.Select(item => item.Name).ToArray();
                if (active.Count < expectedTail.Length || !active.TakeLast(expectedTail.Length)
                        .SequenceEqual(expectedTail, StringComparer.OrdinalIgnoreCase))
                {
                    throw new IOException("XIPivot overlay-order verification failed.");
                }
            }
            foreach (var target in targets)
            {
                _junctions.Verify(target.Link, target.Target);
            }
            return new FederatedAttachmentResult(
                locationId, generation, endpoint.Kind, endpoint.LauncherRoot, pivotIni, overlayRoot, backup,
                targets.Select(item => item.Name).ToArray(),
                targets.Select(item => item.Link).ToArray(), targets.Select(item => item.Target).ToArray(), activate);
        }
        catch
        {
            if (backup is not null && File.Exists(backup))
            {
                RestoreConfiguration(backup, pivotIni);
            }
            foreach (var createdLink in created.AsEnumerable().Reverse())
            {
                try
                {
                    _junctions.RemoveLeaf(createdLink.Link, createdLink.Target);
                }
                catch
                {
                    // The caller receives the original failure. A remaining verified link is safer than broad cleanup.
                }
            }
            foreach (var removedLink in removed)
            {
                try
                {
                    _junctions.Create(removedLink.Link, removedLink.Target);
                }
                catch
                {
                    // The original link target remains untouched, or was already gone, so the link loaded nothing.
                    // The caller receives the primary failure.
                }
            }
            throw;
        }
    }

    public void Detach(FederatedAttachmentResult attachment)
    {
        var pivotIni = Path.GetFullPath(attachment.PivotIniPath);
        var endpoint = new XipivotEndpoint(
            attachment.LauncherKind, attachment.LauncherRoot, pivotIni, attachment.OverlayRoot);
        using var installLock = AcquireLock(pivotIni);
        var original = File.ReadAllText(pivotIni);
        var backup = attachment.PivotBackupPath + $".detach-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}.ini";
        File.Copy(pivotIni, backup, overwrite: false);
        try
        {
            WriteAtomically(pivotIni, XipivotConfiguration.RemoveOverlays(endpoint, original, attachment.OverlayNames));
            var active = XipivotConfiguration.ReadOverlayValues(endpoint, File.ReadAllText(pivotIni));
            if (attachment.OverlayNames.Any(name => active.Contains(name, StringComparer.OrdinalIgnoreCase)))
            {
                throw new IOException("XIPivot detach verification failed.");
            }
            if (attachment.JunctionPaths.Count != attachment.TargetPaths.Count)
            {
                throw new InvalidDataException("The attachment record does not pair every managed junction with its target.");
            }
            for (var index = 0; index < attachment.JunctionPaths.Count; index++)
            {
                if (_junctions.PathExists(attachment.JunctionPaths[index]))
                {
                    _junctions.RemoveLeaf(attachment.JunctionPaths[index], attachment.TargetPaths[index]);
                }
            }
        }
        catch
        {
            File.Copy(backup, pivotIni, overwrite: true);
            throw;
        }
    }

    public int DetachLocation(
        string locationId,
        string locationName,
        string gameRoot,
        string managedViewRoot)
    {
        if (!TryLegacyEndpoint(gameRoot, out var endpoint))
        {
            return 0;
        }
        return DetachLocation(locationId, locationName, gameRoot, managedViewRoot, endpoint);
    }

    /// <summary>Removes this library's links and settings entries; by default another Texture Foundry folder's
    /// are left alone, so automatic work with nothing of its own there stays quiet.</summary>
    public int DetachLocation(
        string locationId,
        string locationName,
        string gameRoot,
        string managedViewRoot,
        XipivotEndpoint endpoint,
        bool replaceOtherFoundry = false,
        bool skipOtherFoundry = true)
    {
        var pivotIni = endpoint.ConfigurationPath;
        _ensureGameNotRunning(gameRoot, endpoint.LauncherRoot);
        using var installLock = AcquireLock(pivotIni);
        var snapshot = InspectCleanupSnapshot(
            locationId, locationName, managedViewRoot, endpoint, replaceOtherFoundry, skipOtherFoundry);
        if (snapshot.IsAbsent)
        {
            return 0;
        }

        string? backup = null;
        if (snapshot.ManagedNames.Count > 0)
        {
            var key = locationId[..Math.Min(locationId.Length, 8)].ToLowerInvariant();
            var backupRoot = Path.Combine(Path.GetFullPath(managedViewRoot), "attachment-backups", key);
            Directory.CreateDirectory(backupRoot);
            backup = Path.Combine(backupRoot, $"pivot-disable-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}.ini");
            File.Copy(pivotIni, backup, overwrite: false);
        }
        var removed = new List<(string Link, string Target)>();
        try
        {
            if (snapshot.ManagedNames.Count > 0)
            {
                WriteAtomically(pivotIni, XipivotConfiguration.RemoveOverlays(
                    endpoint, snapshot.ConfigurationText, snapshot.ManagedNames));
                var active = XipivotConfiguration.ReadOverlayValues(endpoint, File.ReadAllText(pivotIni));
                if (snapshot.ManagedNames.Any(name => active.Contains(name, StringComparer.OrdinalIgnoreCase)))
                {
                    throw new IOException("XIPivot disable verification failed.");
                }
            }
            foreach (var link in snapshot.Links)
            {
                _junctions.RemoveLeaf(link.Link, link.Target);
                removed.Add(link);
            }
            return snapshot.ManagedNames.Concat(snapshot.Links.Select(item => Path.GetFileName(item.Link)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
        }
        catch
        {
            if (backup is not null)
            {
                RestoreConfiguration(backup, pivotIni);
            }
            foreach (var link in removed)
            {
                try
                {
                    _junctions.Create(link.Link, link.Target);
                }
                catch
                {
                    // The original error is the useful failure; the verified target remains untouched.
                }
            }
            throw;
        }
    }

    public bool HasManagedAttachment(string locationId, string locationName, string gameRoot)
    {
        if (!TryLegacyEndpoint(gameRoot, out var endpoint))
        {
            return false;
        }
        return HasManagedAttachment(locationId, locationName, endpoint);
    }

    public bool HasManagedAttachment(string locationId, string locationName, XipivotEndpoint endpoint)
    {
        var active = XipivotConfiguration.ReadOverlayValues(
            endpoint, File.ReadAllText(endpoint.ConfigurationPath));
        var friendly = Sanitize(locationName);
        var key = locationId[..Math.Min(locationId.Length, 8)].ToLowerInvariant();
        var legacyPrefix = $"texture-lab-{key}-";
        return active.Any(name => IsManagedOverlayName(name, friendly, legacyPrefix));
    }

    public bool HasCurrentManagedJunction(
        string locationId,
        string locationName,
        string gameRoot,
        string generationRoot)
    {
        if (!TryLegacyEndpoint(gameRoot, out var endpoint))
        {
            return false;
        }
        return HasCurrentManagedJunction(locationId, locationName, generationRoot, endpoint);
    }

    public bool HasCurrentManagedJunction(
        string locationId,
        string locationName,
        string generationRoot,
        XipivotEndpoint endpoint)
    {
        generationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(generationRoot));
        var friendly = Sanitize(locationName);
        return HasManagedJunctions(locationId, friendly, generationRoot, endpoint, legacy: false) ||
               HasManagedJunctions(locationId, friendly, generationRoot, endpoint, legacy: true);
    }

    private bool HasManagedJunctions(
        string locationId,
        string friendly,
        string generationRoot,
        XipivotEndpoint endpoint,
        bool legacy)
    {
        var overlayRoot = endpoint.OverlayRoot;
        var expected = ExpectedOverlays(generationRoot, friendly, legacy);
        if (expected.Count == 0)
        {
            return false;
        }
        var generationsRoot = ManagedGenerationsRoot(generationRoot, locationId);
        try
        {
            return expected.All(item =>
            {
                var link = Path.Combine(overlayRoot, item.Name);
                return _junctions.PathExists(link) &&
                       _junctions.ResolveTargetInside(link, generationsRoot).Equals(
                           Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.Target)),
                           StringComparison.OrdinalIgnoreCase);
            });
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }

    public bool IsAttachedToGeneration(
        string locationId,
        string locationName,
        string gameRoot,
        string generationRoot,
        bool allowLegacyNames = true)
    {
        if (!TryLegacyEndpoint(gameRoot, out var endpoint))
        {
            return false;
        }
        return IsAttachedToGeneration(locationId, locationName, generationRoot, endpoint, allowLegacyNames);
    }

    /// <param name="allowLegacyNames">
    /// When false, a connection that still uses release 1.0.0's "Texture Lab" overlay names counts as
    /// not attached, so synchronization re-attaches it under the current names.
    /// </param>
    public bool IsAttachedToGeneration(
        string locationId,
        string locationName,
        string generationRoot,
        XipivotEndpoint endpoint,
        bool allowLegacyNames = true)
    {
        generationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(generationRoot));
        var original = File.ReadAllText(endpoint.ConfigurationPath);
        var active = XipivotConfiguration.ReadOverlayValues(endpoint, original);
        var key = locationId[..Math.Min(locationId.Length, 8)].ToLowerInvariant();
        if (active.Any(name => name.StartsWith($"texture-lab-{key}-", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        var generationsRoot = Directory.GetParent(generationRoot)?.FullName;
        if (generationsRoot is null)
        {
            return false;
        }
        var friendly = Sanitize(locationName);
        // A link from before the game was renamed still loads: synchronization attaches again to remove it.
        if (!allowLegacyNames &&
            OwnLinkNames(endpoint.OverlayRoot, ManagedGenerationsRoot(generationRoot, locationId), locationId)
                .Any(name => !IsManagedOverlayName(name, friendly, $"texture-lab-{key}-")))
        {
            return false;
        }
        return IsAttachedWithNames(friendly, generationRoot, generationsRoot, endpoint.OverlayRoot, active, legacy: false) ||
               (allowLegacyNames &&
                IsAttachedWithNames(friendly, generationRoot, generationsRoot, endpoint.OverlayRoot, active, legacy: true));
    }

    private bool IsAttachedWithNames(
        string friendly,
        string generationRoot,
        string generationsRoot,
        string overlayRoot,
        IReadOnlyList<string> active,
        bool legacy)
    {
        var expected = ExpectedOverlays(generationRoot, friendly, legacy);
        if (expected.Count == 0 || expected.Any(item => !active.Contains(item.Name, StringComparer.OrdinalIgnoreCase)))
        {
            return false;
        }
        // Any other managed overlay still listed (a shared view this generation no longer has, or
        // the same views under the other naming) means XIPivot loads more than this generation.
        var other = OverlayNames(friendly, !legacy);
        var unexpected = new[] { OverlayNames(friendly, legacy).Shared, other.Location, other.Shared }
            .Where(name => !expected.Any(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
        if (unexpected.Any(name => active.Contains(name, StringComparer.OrdinalIgnoreCase)))
        {
            return false;
        }
        try
        {
            return expected.All(item => _junctions.ResolveTargetInside(
                    Path.Combine(overlayRoot, item.Name), generationsRoot)
                .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.Target)),
                    StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }

    private string ResolveManagedTarget(string link, string generationsRoot, bool replaceOtherFoundry)
    {
        try
        {
            return _junctions.ResolveTargetInside(link, generationsRoot);
        }
        catch (InvalidOperationException) when (ManagedJunctionService.PackTarget(link) is not null)
        {
            var target = ManagedJunctionService.PackTarget(link)!;
            return replaceOtherFoundry ? target : throw new OtherTextureFoundryLinkException(target);
        }
    }

    /// <summary>This game's links whatever their name: renaming the game leaves links under its old name.</summary>
    private HashSet<string> OwnLinkNames(string overlayRoot, string generationsRoot, string locationId)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateDirectories(overlayRoot))
        {
            try
            {
                _junctions.ResolveTargetInside(path, Path.Combine(generationsRoot, locationId));
                names.Add(Path.GetFileName(path));
            }
            catch (Exception error) when (IsCleanupInspectionFailure(error))
            {
                // An ordinary folder or someone else's link.
            }
        }
        return names;
    }

    private CleanupSnapshot InspectCleanupSnapshot(
        string locationId,
        string locationName,
        string managedViewRoot,
        XipivotEndpoint endpoint,
        bool replaceOtherFoundry,
        bool skipOtherFoundry)
    {
        var configurationText = File.ReadAllText(endpoint.ConfigurationPath);
        var overlayRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(endpoint.OverlayRoot));
        if (!Directory.Exists(overlayRoot))
        {
            throw new DirectoryNotFoundException($"XIPivot's overlay folder does not exist: {overlayRoot}");
        }

        var generationsRoot = Path.Combine(Path.GetFullPath(managedViewRoot), "generations");
        var friendly = Sanitize(locationName);
        var key = locationId[..Math.Min(locationId.Length, 8)].ToLowerInvariant();
        var legacyPrefix = $"texture-lab-{key}-";
        var candidateNames = OwnLinkNames(overlayRoot, generationsRoot, locationId);
        var managedNames = XipivotConfiguration.ReadOverlayValues(endpoint, configurationText)
            .Where(name => candidateNames.Contains(name) || IsManagedOverlayName(name, friendly, legacyPrefix))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        candidateNames.UnionWith(managedNames);
        foreach (var legacy in new[] { false, true })
        {
            var names = OverlayNames(friendly, legacy);
            candidateNames.Add(names.Location);
            candidateNames.Add(names.Shared);
        }
        foreach (var path in Directory.EnumerateFileSystemEntries(overlayRoot))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                candidateNames.Add(name);
            }
        }

        var links = new List<(string Link, string Target)>();
        foreach (var name in candidateNames)
        {
            var link = Path.GetFullPath(Path.Combine(overlayRoot, name));
            PathGuard.EnsureInside(link, overlayRoot,
                "A Texture Foundry overlay name points outside XIPivot's overlay folder.");
            if (!_junctions.PathExists(link))
            {
                continue;
            }
            try
            {
                links.Add((link, ResolveManagedTarget(link, generationsRoot, replaceOtherFoundry)));
            }
            catch (OtherTextureFoundryLinkException) when (skipOtherFoundry)
            {
                managedNames.RemoveAll(item => item.Equals(name, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception error) when (error is not OtherTextureFoundryLinkException &&
                                          IsCleanupInspectionFailure(error))
            {
                var found = new DirectoryInfo(link).LinkTarget is { } target
                    ? $"It links to {target}, which is not a Texture Foundry pack."
                    : "It is an ordinary folder, not a link Texture Foundry made.";
                throw new IOException(
                    $"The Texture Foundry link could not be verified as managed: {link}{Environment.NewLine}" +
                    $"{found} Move it somewhere else, then retry.", error);
            }
        }

        return new CleanupSnapshot(configurationText, managedNames, links);
    }

    private static bool IsManagedOverlayName(string name, string friendly, string legacyPrefix)
    {
        var current = OverlayNames(friendly, legacy: false);
        var release100 = OverlayNames(friendly, legacy: true);
        return name.Equals(current.Location, StringComparison.OrdinalIgnoreCase) ||
               name.Equals(current.Shared, StringComparison.OrdinalIgnoreCase) ||
               name.Equals(release100.Location, StringComparison.OrdinalIgnoreCase) ||
               name.Equals(release100.Shared, StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static List<(string Name, string Target)> ExpectedOverlays(
        string generationRoot,
        string friendly,
        bool legacy)
    {
        var names = OverlayNames(friendly, legacy);
        var expected = new List<(string Name, string Target)>();
        var delta = Path.Combine(generationRoot, LocationViewFolder(friendly));
        if (Directory.Exists(delta))
        {
            expected.Add((names.Location, delta));
        }
        var shared = Path.Combine(generationRoot, SharedViewFolder);
        if (Directory.Exists(shared))
        {
            expected.Add((names.Shared, shared));
        }
        return expected;
    }

    private static bool IsCleanupInspectionFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or
            ArgumentException or NotSupportedException;

    private static string CleanupBlocker(LauncherDetachRequest request, string reason) =>
        $"{request.LocationName} · {LauncherIntegration.DisplayName(request.Connection.Kind)}: {reason}" +
        Environment.NewLine + $"Folder: {request.Connection.LauncherRoot}";

    private sealed record CleanupSnapshot(
        string ConfigurationText,
        IReadOnlyList<string> ManagedNames,
        IReadOnlyList<(string Link, string Target)> Links)
    {
        public bool IsAbsent => ManagedNames.Count == 0 && Links.Count == 0;
    }

    public static void EnsureGameNotRunning(string gameRoot, string launcherRoot)
    {
        var game = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRoot));
        var gameFamilyRoot = Directory.GetParent(game)?.FullName ?? game;
        var launcher = Path.TrimEndingDirectorySeparator(Path.GetFullPath(launcherRoot));
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "pol", "xiloader", "bootloader", "ashita", "windower",
        };
        foreach (var process in Process.GetProcesses().Where(item => known.Contains(item.ProcessName)))
        {
            using (process)
            {
                var executable = TryProcessPath(process) ??
                    throw new InvalidOperationException(
                        $"Close {process.ProcessName} before changing XIPivot; its executable path could not be verified.");
                if (IsInside(executable, gameFamilyRoot) || IsInside(executable, launcher))
                {
                    throw new InvalidOperationException(
                        $"Close {process.ProcessName} for this game before changing its Texture Foundry pack.");
                }
            }
        }
    }

    public static void EnsureGameNotRunning(string gameRoot)
    {
        var endpoint = LegacyEndpoint(gameRoot);
        EnsureGameNotRunning(gameRoot, endpoint.LauncherRoot);
    }

    private static string ManagedGenerationsRoot(string generationRoot, string locationId)
    {
        var parent = Directory.GetParent(generationRoot) ??
            throw new InvalidDataException("The pack generation is not inside a generations folder.");
        if (parent.Name.Equals(locationId, StringComparison.OrdinalIgnoreCase))
        {
            return parent.Parent?.FullName ??
                throw new InvalidDataException("The game-specific pack generation has no managed root.");
        }
        return parent.FullName;
    }

    private static bool IsInside(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return !Path.IsPathRooted(relative) &&
               !relative.Equals("..", StringComparison.Ordinal) &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static string? TryProcessPath(Process process)
    {
        try
        {
            if (process.MainModule?.FileName is { } path)
            {
                return path;
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or
                                           InvalidOperationException or NotSupportedException)
        {
            // QueryFullProcessImageName needs less access than Process.MainModule and often succeeds here.
        }
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        var handle = OpenProcess(0x1000, false, process.Id);
        if (handle == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var capacity = 32768;
            var buffer = new StringBuilder(capacity);
            return QueryFullProcessImageName(handle, 0, buffer, ref capacity) ? buffer.ToString() : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(
        IntPtr process,
        int flags,
        StringBuilder executablePath,
        ref int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private static FileStream AcquireLock(string pivotIni) =>
        new(pivotIni + ".texturelab-federated.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static void WriteAtomically(string path, string text)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private static void RestoreConfiguration(string backup, string pivotIni)
    {
        try
        {
            File.Copy(backup, pivotIni, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A file that refuses this also refused the change. The links still have to be put back.
        }
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        return new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray())
            .Trim().TrimEnd('.', ' ');
    }

    private static XipivotEndpoint LegacyEndpoint(string gameRoot)
    {
        if (TryLegacyEndpoint(gameRoot, out var endpoint))
        {
            return endpoint;
        }
        throw new FileNotFoundException(
            "Could not locate this FFXI installation's Ashita XIPivot configuration.");
    }

    internal static bool TryLegacyEndpoint(string gameRoot, out XipivotEndpoint endpoint)
    {
        if (!XipivotInstaller.TryLocatePivotIni(gameRoot, out var pivotIni))
        {
            endpoint = null!;
            return false;
        }
        var pivotDirectory = Directory.GetParent(pivotIni);
        var configDirectory = pivotDirectory?.Parent;
        var launcherRoot = configDirectory?.Parent?.FullName ?? Directory.GetParent(gameRoot)?.FullName ?? gameRoot;
        var line = File.ReadLines(pivotIni).FirstOrDefault(value =>
            value.TrimStart().StartsWith("root_path=", StringComparison.OrdinalIgnoreCase));
        if (line is null)
        {
            endpoint = null!;
            return false;
        }
        var value = line[(line.IndexOf('=') + 1)..].Trim();
        var overlayRoot = Path.GetFullPath(Path.IsPathRooted(value)
            ? value
            : Path.Combine(Path.GetDirectoryName(pivotIni)!, value));
        endpoint = new XipivotEndpoint(LauncherKind.Ashita, launcherRoot, pivotIni, overlayRoot);
        return true;
    }
}
