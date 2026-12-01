using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FFXITextureLab.Core;

public sealed class XipivotInstallResult
{
    public required string ReportPath { get; init; }
    public required string PivotIniPath { get; init; }
    public required string OverlayName { get; init; }
    public required string InstalledPackRoot { get; init; }
    public required int CopiedFileCount { get; init; }
    public required bool Activated { get; init; }
    public string? PreviousPackBackup { get; init; }
    public string? PivotBackup { get; init; }
}

public sealed class XipivotDeactivationResult
{
    public required string ReportPath { get; init; }
    public required string PivotIniPath { get; init; }
    public required string OverlayName { get; init; }
    public required bool Changed { get; init; }
    public string? PivotBackup { get; init; }
}

public sealed class XipivotInstaller
{
    public XipivotDeactivationResult Deactivate(PackProject project)
    {
        if (string.IsNullOrWhiteSpace(project.InstalledOverlayName))
        {
            throw new InvalidOperationException("This project has no recorded XIPivot overlay to deactivate.");
        }

        var pivotIni = LocatePivotIni(project.GameRootPath);
        using var installLock = AcquireInstallLock(pivotIni);
        var pivotText = File.ReadAllText(pivotIni);
        var overlayName = project.InstalledOverlayName;
        var active = ReadOverlayValues(pivotText);
        var changed = active.Contains(overlayName, StringComparer.OrdinalIgnoreCase);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var backupRoot = Path.Combine(project.WorkspacePath, "artifacts", "install-backups");
        var reportDirectory = Path.Combine(project.WorkspacePath, "artifacts", "install-reports");
        Directory.CreateDirectory(reportDirectory);
        string? pivotBackup = null;
        if (changed)
        {
            Directory.CreateDirectory(backupRoot);
            pivotBackup = Path.Combine(backupRoot, $"pivot-before-deactivate-{stamp}.ini");
            File.Copy(pivotIni, pivotBackup, false);
            try
            {
                WritePivotAtomically(pivotIni, DeactivateOverlay(pivotText, overlayName));
                if (ReadOverlayValues(File.ReadAllText(pivotIni)).Contains(
                        overlayName,
                        StringComparer.OrdinalIgnoreCase))
                {
                    throw new IOException("XIPivot deactivation verification failed.");
                }
            }
            catch (Exception error)
            {
                try
                {
                    File.Copy(pivotBackup, pivotIni, true);
                }
                catch (Exception rollbackError)
                {
                    throw new IOException(
                        "XIPivot deactivation failed and automatic Pivot rollback also needs attention.",
                        new AggregateException(error, rollbackError));
                }
                throw new IOException("XIPivot deactivation failed; the original Pivot file was restored.", error);
            }
        }

        var reportPath = Path.Combine(reportDirectory, $"deactivate-{stamp}-{Guid.NewGuid():N}.json");
        var report = new
        {
            schema_version = 1,
            deactivated_at_utc = DateTimeOffset.UtcNow,
            overlay_name = overlayName,
            changed,
            pivot_ini = pivotIni,
            pivot_backup = pivotBackup,
            installed_pack_removed = false,
            original_game_dat_modified = false,
        };
        try
        {
            AtomicJsonFile.Write(reportPath, report, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                WriteIndented = true,
            });
        }
        catch
        {
            if (changed && pivotBackup is not null)
            {
                File.Copy(pivotBackup, pivotIni, true);
            }
            throw;
        }
        return new XipivotDeactivationResult
        {
            ReportPath = reportPath,
            PivotIniPath = pivotIni,
            OverlayName = overlayName,
            Changed = changed,
            PivotBackup = pivotBackup,
        };
    }

    public XipivotInstallResult Install(
        JobManifest manifest,
        BuildReport build,
        bool activate)
    {
        ValidateLegacyBuild(manifest, build);
        return InstallCore(
            manifest.Name,
            manifest.Id,
            manifest.GameRootPath,
            manifest.WorkspacePath,
            build.PackRoot,
            build.Variant,
            fingerprint: null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [NormalizeRelativePath(manifest.SourceRelativePath)] = build.OutputSha256,
            },
            activate);
    }

    public XipivotInstallResult Install(
        PackProject project,
        ProjectBuildReport build,
        bool activate)
    {
        ProjectBuildIntegrity.ValidateForInstall(project, build);
        return InstallCore(
            project.Name,
            project.Id,
            project.GameRootPath,
            project.WorkspacePath,
            build.PackRoot,
            build.VariantSummary,
            build.Fingerprint,
            build.Entries.ToDictionary(
                entry => NormalizeRelativePath(entry.SourceRelativePath),
                entry => entry.OutputSha256,
                StringComparer.OrdinalIgnoreCase),
            activate);
    }

    private XipivotInstallResult InstallCore(
        string projectName,
        string projectId,
        string gameRootPath,
        string workspacePath,
        string packRoot,
        string variant,
        string? fingerprint,
        IReadOnlyDictionary<string, string> expectedHashes,
        bool activate)
    {
        var workspace = Path.GetFullPath(workspacePath);
        var sourcePackRoot = Path.GetFullPath(packRoot);
        PathGuard.EnsureInside(sourcePackRoot, workspace, "The built pack is outside its owning workspace.");
        if (!Directory.Exists(sourcePackRoot))
        {
            throw new DirectoryNotFoundException($"The validated pack is missing: {sourcePackRoot}");
        }

        var pivotIni = LocatePivotIni(gameRootPath);
        using var installLock = AcquireInstallLock(pivotIni);
        var pivotText = File.ReadAllText(pivotIni);
        var overlayRoot = ReadRootPath(pivotText, pivotIni);
        if (!Directory.Exists(overlayRoot))
        {
            throw new DirectoryNotFoundException($"XIPivot's root_path does not exist: {overlayRoot}");
        }

        var overlayName = BuildOverlayName(projectName, projectId);
        var installedRoot = Path.GetFullPath(Path.Combine(overlayRoot, overlayName));
        PathGuard.EnsureInside(installedRoot, overlayRoot, "The generated overlay path escaped XIPivot's root.");
        var backupRoot = Path.Combine(workspace, "artifacts", "install-backups");
        Directory.CreateDirectory(backupRoot);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var activeBefore = ReadOverlayValues(pivotText);
        if (!activate && activeBefore.Contains(overlayName, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "This project's overlay is currently active. Installing it 'inactive' would still change live " +
                "overlay files. Activate a different pack first, or install and activate this replacement explicitly.");
        }

        var sourceFiles = Directory.EnumerateFiles(sourcePackRoot, "*", SearchOption.AllDirectories).ToArray();
        var actualRelativePaths = sourceFiles
            .Select(path => NormalizeRelativePath(Path.GetRelativePath(sourcePackRoot, path)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (sourceFiles.Length == 0 || !actualRelativePaths.SetEquals(expectedHashes.Keys))
        {
            throw new InvalidDataException("The validated pack contains missing or unexpected files.");
        }
        string? previousPackBackup = null;
        if (Directory.Exists(installedRoot) && Directory.EnumerateFileSystemEntries(installedRoot).Any())
        {
            previousPackBackup = Path.Combine(backupRoot, $"{overlayName}-{stamp}");
            CopyDirectory(installedRoot, previousPackBackup);
        }

        string? pivotBackup = null;
        if (activate)
        {
            pivotBackup = Path.Combine(backupRoot, $"pivot-{stamp}.ini");
            File.Copy(pivotIni, pivotBackup, false);
        }

        var stagingRoot = Path.GetFullPath(Path.Combine(overlayRoot, $".{overlayName}.staging-{Guid.NewGuid():N}"));
        var previousRoot = Path.GetFullPath(Path.Combine(overlayRoot, $".{overlayName}.previous-{Guid.NewGuid():N}"));
        PathGuard.EnsureInside(stagingRoot, overlayRoot, "The staging path escaped XIPivot's root.");
        PathGuard.EnsureInside(previousRoot, overlayRoot, "The rollback path escaped XIPivot's root.");
        var reportDirectory = Path.Combine(workspace, "artifacts", "install-reports");
        var reportPath = Path.Combine(reportDirectory, $"install-{stamp}-{Guid.NewGuid():N}.json");
        var report = new
        {
            schema_version = 1,
            installed_at_utc = DateTimeOffset.UtcNow,
            overlay_name = overlayName,
            source_pack_root = sourcePackRoot,
            installed_pack_root = installedRoot,
            copied_file_count = sourceFiles.Length,
            copied_hashes_verified = true,
            variant,
            fingerprint,
            files = expectedHashes.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => new { relative_path = pair.Key, sha256 = pair.Value }).ToArray(),
            activated = activate,
            pivot_ini = pivotIni,
            pivot_backup = pivotBackup,
            previous_pack_backup = previousPackBackup,
            original_game_dat_modified = false,
        };
        try
        {
            Directory.CreateDirectory(stagingRoot);
            foreach (var sourceFile in sourceFiles)
            {
                var relative = Path.GetRelativePath(sourcePackRoot, sourceFile);
                var destination = Path.GetFullPath(Path.Combine(stagingRoot, relative));
                PathGuard.EnsureInside(destination, stagingRoot, "A pack file escaped the staging folder.");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(sourceFile, destination, false);
                var normalizedRelative = NormalizeRelativePath(relative);
                if (!FileHash.Sha256(destination).Equals(
                        expectedHashes[normalizedRelative],
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException($"Staged hash verification failed: {relative}");
                }
            }
            AtomicJsonFile.Write(reportPath, report, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                WriteIndented = true,
            });
        }
        catch
        {
            if (Directory.Exists(stagingRoot))
            {
                Directory.Delete(stagingRoot, true);
            }
            if (File.Exists(reportPath))
            {
                File.Delete(reportPath);
            }
            throw;
        }

        var previousMoved = false;
        var replacementMoved = false;
        try
        {
            if (Directory.Exists(installedRoot))
            {
                Directory.Move(installedRoot, previousRoot);
                previousMoved = true;
            }
            Directory.Move(stagingRoot, installedRoot);
            replacementMoved = true;

            if (activate)
            {
                WritePivotAtomically(pivotIni, ActivateOverlay(pivotText, overlayName));
                var active = ReadOverlayValues(File.ReadAllText(pivotIni));
                if (active.Count(value => IsProjectOverlay(value)) != 1 ||
                    !active.Contains(overlayName, StringComparer.OrdinalIgnoreCase))
                {
                    throw new IOException("XIPivot activation verification failed.");
                }
            }
        }
        catch (Exception installError)
        {
            Exception? rollbackError = null;
            try
            {
                if (activate && pivotBackup is not null && File.Exists(pivotBackup))
                {
                    File.Copy(pivotBackup, pivotIni, true);
                }
            }
            catch (Exception error)
            {
                rollbackError = error;
            }
            try
            {
                if (replacementMoved && Directory.Exists(installedRoot))
                {
                    Directory.Delete(installedRoot, true);
                }
                if (previousMoved && Directory.Exists(previousRoot))
                {
                    Directory.Move(previousRoot, installedRoot);
                }
            }
            catch (Exception error)
            {
                rollbackError ??= error;
            }
            if (File.Exists(reportPath))
            {
                File.Delete(reportPath);
            }
            if (rollbackError is not null)
            {
                throw new IOException(
                    "Installation failed and automatic rollback also needs attention.",
                    new AggregateException(installError, rollbackError));
            }
            throw;
        }
        finally
        {
            if (Directory.Exists(stagingRoot))
            {
                Directory.Delete(stagingRoot, true);
            }
        }

        if (Directory.Exists(previousRoot))
        {
            try
            {
                Directory.Delete(previousRoot, true);
            }
            catch (IOException)
            {
                // The verified workspace backup remains authoritative if transient cleanup is blocked.
            }
            catch (UnauthorizedAccessException)
            {
                // The verified workspace backup remains authoritative if transient cleanup is blocked.
            }
        }
        return new XipivotInstallResult
        {
            ReportPath = reportPath,
            PivotIniPath = pivotIni,
            OverlayName = overlayName,
            InstalledPackRoot = installedRoot,
            CopiedFileCount = sourceFiles.Length,
            Activated = activate,
            PreviousPackBackup = previousPackBackup,
            PivotBackup = pivotBackup,
        };
    }

    public static string LocatePivotIni(string gameRootPath)
    {
        if (TryLocatePivotIni(gameRootPath, out var pivotIni))
        {
            return pivotIni;
        }
        throw new FileNotFoundException(
            "Could not locate this FFXI installation's XIPivot config\\pivot\\pivot.ini from the selected game root.");
    }

    public static bool TryLocatePivotIni(string gameRootPath, out string pivotIni)
    {
        var current = new DirectoryInfo(Path.GetFullPath(gameRootPath));
        while (current is not null)
        {
            var candidates = new[]
            {
                Path.Combine(current.FullName, "config", "pivot", "pivot.ini"),
                Path.Combine(current.FullName, "Ashita", "config", "pivot", "pivot.ini"),
            };
            var candidate = candidates.FirstOrDefault(File.Exists);
            if (candidate is not null)
            {
                pivotIni = candidate;
                return true;
            }
            current = current.Parent;
        }
        pivotIni = string.Empty;
        return false;
    }

    public static IReadOnlySet<string> ReadActiveOverlayNames(string gameRootPath) =>
        ReadOverlayValues(File.ReadAllText(LocatePivotIni(gameRootPath)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static void ValidateLegacyBuild(JobManifest manifest, BuildReport build)
    {
        if (!build.Status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
            !build.ValidationPassed || !File.Exists(build.OutputDat) ||
            !Directory.Exists(build.PackRoot))
        {
            throw new InvalidDataException("The selected build is not complete and validated.");
        }
        if (!File.Exists(manifest.SourceDatPath) || new FileInfo(manifest.SourceDatPath).Length != manifest.SourceBytes ||
            !FileHash.Sha256(manifest.SourceDatPath).Equals(manifest.SourceSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The original game DAT changed after this job recorded it.");
        }
        PathGuard.EnsureInside(build.OutputDat, build.PackRoot, "The built DAT is outside its pack root.");
        var relative = NormalizeRelativePath(Path.GetRelativePath(build.PackRoot, build.OutputDat));
        if (!relative.Equals(NormalizeRelativePath(manifest.SourceRelativePath), StringComparison.OrdinalIgnoreCase) ||
            new FileInfo(build.OutputDat).Length != build.OutputBytes || string.IsNullOrWhiteSpace(build.OutputSha256) ||
            !FileHash.Sha256(build.OutputDat).Equals(build.OutputSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The validated DAT changed before installation.");
        }
        var files = Directory.EnumerateFiles(build.PackRoot, "*", SearchOption.AllDirectories).ToArray();
        if (files.Length != 1 || !Path.GetFullPath(files[0]).Equals(
                Path.GetFullPath(build.OutputDat),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The validated pack contains missing or unexpected files.");
        }
    }

    private static FileStream AcquireInstallLock(string pivotIni)
    {
        var lockPath = pivotIni + ".texturelab.lock";
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new InvalidOperationException(
                "Another Texture Foundry installation is already using XIPivot. Wait for it to finish and try again.",
                error);
        }
    }

    private static void WritePivotAtomically(string path, string text)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static string BuildOverlayName(string projectName, string projectId)
    {
        var slug = string.Join('-', projectName.ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray()
            .AsSpan()
            .ToString()
            .Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(slug))
        {
            slug = "project";
        }
        slug = slug[..Math.Min(slug.Length, 28)];
        var projectKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projectId)))
            .ToLowerInvariant()[..6];
        return $"texturelab-{slug}-{projectKey}";
    }

    private static string ReadRootPath(string text, string pivotIni)
    {
        var line = SplitLines(text).FirstOrDefault(value =>
            value.TrimStart().StartsWith("root_path=", StringComparison.OrdinalIgnoreCase));
        if (line is null)
        {
            throw new InvalidDataException("pivot.ini does not contain root_path.");
        }
        var value = line[(line.IndexOf('=') + 1)..].Trim();
        return Path.GetFullPath(Path.IsPathRooted(value)
            ? value
            : Path.Combine(Path.GetDirectoryName(pivotIni)!, value));
    }

    private static string ActivateOverlay(string text, string overlayName)
    {
        var lines = SplitLines(text).ToList();
        var sectionStart = lines.FindIndex(line => line.Trim().Equals("[overlays]", StringComparison.OrdinalIgnoreCase));
        if (sectionStart < 0)
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
            {
                lines.Add(string.Empty);
            }
            lines.Add("[overlays]");
            lines.Add($"0={overlayName}");
            return string.Join(Environment.NewLine, lines) + Environment.NewLine;
        }

        var sectionEnd = lines.FindIndex(sectionStart + 1, line =>
            line.TrimStart().StartsWith('[') && line.TrimEnd().EndsWith(']'));
        if (sectionEnd < 0)
        {
            sectionEnd = lines.Count;
        }
        var content = lines.GetRange(sectionStart + 1, sectionEnd - sectionStart - 1);
        var comments = content.Where(line => !TryOverlayValue(line, out _)).ToList();
        var values = content
            .Select(line => TryOverlayValue(line, out var value) ? value : null)
            .Where(value => value is not null && !IsProjectOverlay(value))
            .Cast<string>()
            .ToList();
        values.Add(overlayName);
        var replacement = comments
            .Concat(values.Select((value, index) => $"{index}={value}"))
            .ToList();
        lines.RemoveRange(sectionStart + 1, sectionEnd - sectionStart - 1);
        lines.InsertRange(sectionStart + 1, replacement);
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    private static string DeactivateOverlay(string text, string overlayName)
    {
        var lines = SplitLines(text).ToList();
        var sectionStart = lines.FindIndex(line => line.Trim().Equals("[overlays]", StringComparison.OrdinalIgnoreCase));
        if (sectionStart < 0)
        {
            return text;
        }
        var sectionEnd = lines.FindIndex(sectionStart + 1, line =>
            line.TrimStart().StartsWith('[') && line.TrimEnd().EndsWith(']'));
        if (sectionEnd < 0)
        {
            sectionEnd = lines.Count;
        }
        var content = lines.GetRange(sectionStart + 1, sectionEnd - sectionStart - 1);
        var comments = content.Where(line => !TryOverlayValue(line, out _)).ToList();
        var values = content
            .Select(line => TryOverlayValue(line, out var value) ? value : null)
            .Where(value => value is not null && !value.Equals(overlayName, StringComparison.OrdinalIgnoreCase))
            .Cast<string>()
            .ToList();
        lines.RemoveRange(sectionStart + 1, sectionEnd - sectionStart - 1);
        lines.InsertRange(sectionStart + 1, comments.Concat(values.Select((value, index) => $"{index}={value}")));
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    private static IReadOnlyList<string> ReadOverlayValues(string text)
    {
        var lines = SplitLines(text).ToList();
        var start = lines.FindIndex(line => line.Trim().Equals("[overlays]", StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            return [];
        }
        var values = new List<string>();
        for (var index = start + 1; index < lines.Count; index++)
        {
            var line = lines[index];
            if (line.TrimStart().StartsWith('[') && line.TrimEnd().EndsWith(']'))
            {
                break;
            }
            if (TryOverlayValue(line, out var value))
            {
                values.Add(value);
            }
        }
        return values;
    }

    private static bool TryOverlayValue(string line, out string value)
    {
        value = string.Empty;
        var equals = line.IndexOf('=');
        if (equals <= 0 || !int.TryParse(line[..equals].Trim(), out _))
        {
            return false;
        }
        value = line[(equals + 1)..].Trim();
        return value.Length > 0;
    }

    private static bool IsProjectOverlay(string value) =>
        value.StartsWith("ffxi-upscaler-", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("ffxi-texture-lab-", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("texturelab-", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    private static string NormalizeRelativePath(string path) => path.Replace('\\', '/');

    private static void CopyDirectory(string source, string destination)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }

}
