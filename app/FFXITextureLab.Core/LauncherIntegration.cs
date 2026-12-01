using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FFXITextureLab.Core;

public enum LauncherKind
{
    Ashita,
    Windower,
}

public sealed record LauncherConnection(
    string Id,
    string LocationId,
    LauncherKind Kind,
    string LauncherRoot,
    string? ConfigRelativePath,
    bool Enabled,
    DateTimeOffset UpdatedAtUtc);

public sealed record XipivotEndpoint(
    LauncherKind Kind,
    string LauncherRoot,
    string ConfigurationPath,
    string OverlayRoot);

public enum LauncherDiagnosticCode
{
    Ready,
    MissingLauncherFolder,
    MissingXipivot,
    InvalidSettings,
}

public sealed record LauncherDiagnostic(
    LauncherConnection Connection,
    LauncherDiagnosticCode Code,
    string Status,
    string Detail,
    XipivotEndpoint? Endpoint = null)
{
    public bool IsReady => Code == LauncherDiagnosticCode.Ready && Endpoint is not null;
}

public static partial class LauncherIntegration
{
    private static readonly string[] AshitaMarkers = ["Ashita-cli.exe", "Ashita.dll"];
    private static readonly string[] WindowerMarkers = ["Windower.exe"];

    public static string ValidateLauncherRoot(LauncherKind kind, string selectedFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selectedFolder);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedFolder.Trim()));
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"The launcher folder does not exist: {root}");
        }
        var markers = kind == LauncherKind.Ashita ? AshitaMarkers : WindowerMarkers;
        var missing = markers.Where(marker => !File.Exists(Path.Combine(root, marker))).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidDataException(
                $"This is not a complete {DisplayName(kind)} folder. Missing: {string.Join(", ", missing)}.");
        }
        if (kind == LauncherKind.Ashita && !Directory.Exists(Path.Combine(root, "config", "boot")))
        {
            throw new InvalidDataException("This Ashita folder does not contain config\\boot.");
        }
        return root;
    }

    public static IReadOnlyList<string> FindGameRoots(LauncherKind kind, string launcherRoot)
    {
        var root = ValidateLauncherRoot(kind, launcherRoot);
        var searchRoots = new List<string> { root };
        var current = Directory.GetParent(root);
        for (var depth = 0; depth < 2 && current is not null; depth++, current = current.Parent)
        {
            searchRoots.Add(current.FullName);
        }

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var searchRoot in searchRoots)
        {
            var resolved = ActiveDatTableScanner.ResolveGameRoot(searchRoot);
            if (HasGameTables(resolved))
            {
                candidates.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved)));
            }
        }

        foreach (var configuredPath in ReferencedAbsolutePaths(kind, root))
        {
            var resolved = ActiveDatTableScanner.ResolveGameRoot(configuredPath);
            if (HasGameTables(resolved))
            {
                candidates.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved)));
            }
        }
        return candidates.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool TryResolveEndpoint(LauncherConnection connection, out XipivotEndpoint endpoint)
    {
        var diagnostic = Inspect(connection);
        endpoint = diagnostic.Endpoint!;
        return diagnostic.IsReady;
    }

    public static LauncherDiagnostic Inspect(LauncherConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(connection.LauncherRoot));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new LauncherDiagnostic(connection, LauncherDiagnosticCode.MissingLauncherFolder,
                "Launcher folder is unavailable", error.Message);
        }
        if (!Directory.Exists(root))
        {
            return new LauncherDiagnostic(connection, LauncherDiagnosticCode.MissingLauncherFolder,
                "Launcher folder is missing", root);
        }
        if (connection.Kind == LauncherKind.Ashita)
        {
            var relative = string.IsNullOrWhiteSpace(connection.ConfigRelativePath)
                ? Path.Combine("config", "pivot", "pivot.ini")
                : connection.ConfigRelativePath;
            var config = Path.GetFullPath(Path.Combine(root, relative));
            var pivotPlugin = Path.Combine(root, "polplugins", "pivot.dll");
            if (!File.Exists(pivotPlugin) || !File.Exists(config))
            {
                return new LauncherDiagnostic(connection, LauncherDiagnosticCode.MissingXipivot,
                    "XIPivot is not set up",
                    "Install or enable XIPivot in this Ashita folder.");
            }
            string overlayRoot;
            try
            {
                overlayRoot = ReadAshitaRootPath(File.ReadAllText(config), config);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                return new LauncherDiagnostic(connection, LauncherDiagnosticCode.InvalidSettings,
                    "XIPivot settings are invalid", error.Message);
            }
            if (!Directory.Exists(overlayRoot))
            {
                return new LauncherDiagnostic(connection, LauncherDiagnosticCode.InvalidSettings,
                    "XIPivot overlay folder is missing", overlayRoot);
            }
            var endpoint = new XipivotEndpoint(connection.Kind, root, config, overlayRoot);
            return new LauncherDiagnostic(connection, LauncherDiagnosticCode.Ready,
                "XIPivot is ready", "Texture Foundry can use this Ashita connection.", endpoint);
        }

        var addonRoot = Path.Combine(root, "addons", "XIPivot");
        var windowerConfig = Path.Combine(addonRoot, "data", "settings.xml");
        var windowerOverlayRoot = Path.Combine(addonRoot, "data", "DATs");
        if (!File.Exists(Path.Combine(addonRoot, "XIPivot.lua")) ||
            !File.Exists(Path.Combine(addonRoot, "libs", "_XIPivot.dll")) ||
            !File.Exists(windowerConfig) || !Directory.Exists(windowerOverlayRoot))
        {
            return new LauncherDiagnostic(connection, LauncherDiagnosticCode.MissingXipivot,
                "XIPivot is not set up",
                "Install or enable the XIPivot addon in this Windower folder.");
        }
        var windowerEndpoint = new XipivotEndpoint(connection.Kind, root, windowerConfig, windowerOverlayRoot);
        try
        {
            _ = XipivotConfiguration.ReadOverlayValues(windowerEndpoint, File.ReadAllText(windowerConfig));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException)
        {
            return new LauncherDiagnostic(connection, LauncherDiagnosticCode.InvalidSettings,
                "XIPivot settings are invalid", error.Message);
        }
        return new LauncherDiagnostic(connection, LauncherDiagnosticCode.Ready,
            "XIPivot is ready", "Texture Foundry can use this Windower connection.", windowerEndpoint);
    }

    public static string DisplayName(LauncherKind kind) => kind == LauncherKind.Ashita ? "Ashita" : "Windower";

    private static bool HasGameTables(string root) =>
        File.Exists(Path.Combine(root, "FTABLE.DAT")) && File.Exists(Path.Combine(root, "VTABLE.DAT"));

    private static IEnumerable<string> ReferencedAbsolutePaths(LauncherKind kind, string launcherRoot)
    {
        IEnumerable<string> files;
        if (kind == LauncherKind.Ashita)
        {
            var bootRoot = Path.Combine(launcherRoot, "config", "boot");
            files = Directory.Exists(bootRoot)
                ? Directory.EnumerateFiles(bootRoot, "*.ini", SearchOption.TopDirectoryOnly)
                : [];
        }
        else
        {
            var settings = Path.Combine(launcherRoot, "settings.xml");
            files = File.Exists(settings) ? [settings] : [];
        }
        foreach (var file in files)
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (Match match in AbsoluteWindowsPathRegex().Matches(text))
            {
                var candidate = match.Value.Trim().Trim('"', '\'');
                if (Directory.Exists(candidate))
                {
                    yield return candidate;
                }
                else if (File.Exists(candidate) && Path.GetDirectoryName(candidate) is { } directory)
                {
                    yield return directory;
                }
            }
        }
    }

    private static string ReadAshitaRootPath(string text, string configurationPath)
    {
        var line = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            .Split('\n').FirstOrDefault(value =>
                value.TrimStart().StartsWith("root_path=", StringComparison.OrdinalIgnoreCase));
        if (line is null)
        {
            throw new InvalidDataException("Ashita XIPivot's configuration does not contain root_path.");
        }
        var value = line[(line.IndexOf('=') + 1)..].Trim();
        return Path.GetFullPath(Path.IsPathRooted(value)
            ? value
            : Path.Combine(Path.GetDirectoryName(configurationPath)!, value));
    }

    [GeneratedRegex("""[A-Za-z]:\\[^\r\n<>"]+""", RegexOptions.CultureInvariant)]
    private static partial Regex AbsoluteWindowsPathRegex();
}

public static partial class XipivotConfiguration
{
    public static IReadOnlyList<string> ReadOverlayValues(XipivotEndpoint endpoint, string text) =>
        endpoint.Kind == LauncherKind.Ashita ? ReadAshitaOverlayValues(text) : ReadWindowerOverlayValues(text);

    public static string ReplaceManagedOverlays(
        XipivotEndpoint endpoint,
        string text,
        string locationKey,
        IEnumerable<string> managedNames,
        IEnumerable<string> overlays)
    {
        var managedPrefix = $"texture-lab-{locationKey}-";
        var replacements = overlays.ToArray();
        var remove = managedNames.Concat(replacements).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var values = ReadOverlayValues(endpoint, text)
            .Where(value => !value.StartsWith(managedPrefix, StringComparison.OrdinalIgnoreCase) &&
                            !remove.Contains(value))
            .Concat(replacements)
            .ToArray();
        return ReplaceOverlayValues(endpoint, text, values);
    }

    public static string RemoveOverlays(XipivotEndpoint endpoint, string text, IEnumerable<string> overlays)
    {
        var remove = overlays.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ReplaceOverlayValues(endpoint, text,
            ReadOverlayValues(endpoint, text).Where(value => !remove.Contains(value)));
    }

    private static string ReplaceOverlayValues(XipivotEndpoint endpoint, string text, IEnumerable<string> values) =>
        endpoint.Kind == LauncherKind.Ashita
            ? ReplaceAshitaOverlaySection(text, values)
            : ReplaceWindowerOverlayElement(text, values);

    private static IReadOnlyList<string> ReadAshitaOverlayValues(string text)
    {
        var lines = SplitLines(text).ToList();
        var start = lines.FindIndex(line => line.Trim().Equals("[overlays]", StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            return [];
        }
        return lines.Skip(start + 1)
            .TakeWhile(line => !(line.TrimStart().StartsWith('[') && line.TrimEnd().EndsWith(']')))
            .Select(line => TryAshitaOverlayValue(line, out var value) ? value : null)
            .Where(value => value is not null).Cast<string>().ToArray();
    }

    private static string ReplaceAshitaOverlaySection(string text, IEnumerable<string> values)
    {
        var lines = SplitLines(text).ToList();
        var breaks = Regex.Matches(text, @"\r\n|\r|\n");
        var newline = breaks.Count > 0 ? breaks[0].Value : Environment.NewLine;
        var entries = values.Select((value, index) => $"{index}={value}").ToArray();
        var start = lines.FindIndex(line => line.Trim().Equals("[overlays]", StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            var separator = text.Length == 0 || text.EndsWith('\n') || text.EndsWith('\r') ? "" : newline;
            return text + separator + "[overlays]" + newline
                + (entries.Length == 0 ? "" : string.Join(newline, entries) + newline);
        }
        var end = lines.FindIndex(start + 1, line => line.TrimStart().StartsWith('[') && line.TrimEnd().EndsWith(']'));
        if (end < 0)
        {
            end = lines.Count;
        }
        // Blank lines (including SplitLines' final empty item) are not comments to move above entries.
        var comments = lines.GetRange(start + 1, end - start - 1)
            .Where(line => !string.IsNullOrWhiteSpace(line) && !TryAshitaOverlayValue(line, out _));
        var replacement = comments.Concat(entries).ToArray();
        var contentStart = start < breaks.Count ? breaks[start].Index + breaks[start].Length : text.Length;
        var contentEnd = end < lines.Count ? breaks[end - 1].Index + breaks[end - 1].Length : text.Length;
        // Splice only this section's body; preserve all surrounding text and line endings verbatim.
        var headerTerminator = start < breaks.Count ? "" : newline;
        return text[..contentStart] + headerTerminator
            + (replacement.Length == 0 ? "" : string.Join(newline, replacement) + newline)
            + text[contentEnd..];
    }

    private static bool TryAshitaOverlayValue(string line, out string value)
    {
        value = string.Empty;
        var trimmed = line.Trim();
        var equals = trimmed.IndexOf('=');
        if (equals <= 0 || !int.TryParse(trimmed[..equals], out _))
        {
            return false;
        }
        value = trimmed[(equals + 1)..].Trim();
        return value.Length > 0;
    }

    private static IReadOnlyList<string> ReadWindowerOverlayValues(string text)
    {
        var document = ParseWindowerXml(text);
        var element = WindowerOverlayElement(document);
        return element.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => value.Length > 0).ToArray();
    }

    private static string ReplaceWindowerOverlayElement(string text, IEnumerable<string> values)
    {
        var document = ParseWindowerXml(text);
        _ = WindowerOverlayElement(document);
        var matches = WindowerOverlaysRegex().Matches(text);
        var emptyMatches = WindowerEmptyOverlaysRegex().Matches(text);
        if (matches.Count + emptyMatches.Count != 1)
        {
            throw new InvalidDataException("Windower XIPivot settings must contain one simple overlays element.");
        }
        var encoded = System.Security.SecurityElement.Escape(string.Join(',', values)) ?? string.Empty;
        if (matches.Count == 1)
        {
            var match = matches[0];
            return text[..match.Groups[1].Index] + encoded + text[(match.Groups[1].Index + match.Groups[1].Length)..];
        }
        var emptyMatch = emptyMatches[0];
        return text[..emptyMatch.Index] + $"<overlays>{encoded}</overlays>" + text[(emptyMatch.Index + emptyMatch.Length)..];
    }

    private static XDocument ParseWindowerXml(string text)
    {
        var normalized = Xml11DeclarationRegex().Replace(text, match =>
            match.Value.Replace("1.1", "1.0", StringComparison.Ordinal), 1);
        try
        {
            return XDocument.Parse(normalized, LoadOptions.PreserveWhitespace);
        }
        catch (Exception error) when (error is System.Xml.XmlException or InvalidOperationException)
        {
            throw new InvalidDataException("Windower XIPivot settings.xml is not valid XML.", error);
        }
    }

    private static XElement WindowerOverlayElement(XDocument document)
    {
        if (document.Root?.Name.LocalName != "settings")
        {
            throw new InvalidDataException("Windower XIPivot settings.xml does not have a settings root.");
        }
        var globals = document.Root.Elements().Where(element => element.Name.LocalName == "global").ToArray();
        var overlays = globals.SelectMany(global => global.Elements()
            .Where(element => element.Name.LocalName == "overlays")).ToArray();
        if (globals.Length != 1 || overlays.Length != 1)
        {
            throw new InvalidDataException("Windower XIPivot settings.xml must contain one global overlays value.");
        }
        return overlays[0];
    }

    private static IEnumerable<string> SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    [GeneratedRegex("<overlays(?:\\s[^>]*)?>(.*?)</overlays>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowerOverlaysRegex();

    [GeneratedRegex("<overlays\\s*/>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowerEmptyOverlaysRegex();

    [GeneratedRegex("<\\?xml\\s+[^>]*version\\s*=\\s*['\"]1\\.1['\"][^>]*\\?>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Xml11DeclarationRegex();
}
