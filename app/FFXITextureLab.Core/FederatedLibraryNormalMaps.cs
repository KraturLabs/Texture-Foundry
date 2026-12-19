using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FFXITextureLab.Core;

/// <summary>A DAT whose surface textures get normal maps: the file to read, its path inside the game's folders,
/// its SHA-256 when known (stored and installed files; folders are identified by size and time instead), and
/// the folder under the normal-map view root its maps are linked into ("FFXI/Texture Foundry").</summary>
public sealed record NormalMapSource(string Path, string RelativePath, string? Sha256, string View);

/// <summary>One normal-map worker run: its sources, the store and link folders, whether the XIris pack is kept,
/// whether maps made with an older recipe are made again, or (Prune) whether unused maps are removed instead. Sets
/// are folders that may hold players' own maps, top first; Generate says whether the AI makes maps (Make normal maps)
/// and Colors whether each texture's colour picture is kept. Missing are the added folders that can't be found now:
/// the maps taken from them are kept, and nothing is cleaned up.</summary>
public sealed record NormalMapJob(
    IReadOnlyList<NormalMapSource> Sources,
    string StoreRoot,
    string ViewRoot,
    bool Xiris,
    bool RemakeOlder = false,
    bool Prune = false,
    IReadOnlyList<string>? Sets = null,
    bool Generate = true,
    bool Colors = false,
    IReadOnlyList<string>? Missing = null);

/// <summary>normal_maps.status: maps per type, maps made with an older recipe, bytes on disk.</summary>
public sealed record NormalMapStatus(
    [property: JsonPropertyName("maps")] IReadOnlyDictionary<string, int> Maps,
    [property: JsonPropertyName("older")] int Older,
    [property: JsonPropertyName("bytes")] long Bytes);

/// <summary>A graphics card's memory and the textures it has too little for (an estimate, see gpu_capacity.py).
/// NormalMapsTooLarge is keyed by Detail scale ("2", "3", "4").</summary>
public sealed record GpuCapacity(
    [property: JsonPropertyName("cardBytes")] long? CardBytes,
    [property: JsonPropertyName("textureCount")] int TextureCount,
    [property: JsonPropertyName("enhanceTooLarge")] int EnhanceTooLarge,
    [property: JsonPropertyName("normalMapsTooLarge")] IReadOnlyDictionary<string, int>? NormalMapsTooLarge);

public sealed partial class FederatedLibrary
{
    public const string NormalMapViewFolderName = "Texture Foundry Normal Maps";

    /// <summary>The game files of every enabled installation, by content, for the graphics-card notice.</summary>
    public IReadOnlyList<string> EnabledInventorySha256s()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT i.sha256 FROM installation_inventory i JOIN locations l ON l.id=i.location_id
            WHERE l.enabled=1 AND i.exists_on_disk=1 AND i.sha256 IS NOT NULL;
            """;
        using var reader = command.ExecuteReader();
        var hashes = new List<string>();
        while (reader.Read()) hashes.Add(reader.GetString(0));
        return hashes;
    }

    /// <summary>The maps themselves, one per texture content (internal; Reset leaves it alone).</summary>
    public string NormalMapRoot => Path.Combine(Root, "normal-maps");

    /// <summary>The folders people browse, beside "Texture Foundry Packs": hard links into the store.</summary>
    public string NormalMapViewRoot => Path.GetFullPath(Path.Combine(
        Directory.GetParent(Root)?.FullName ?? Root, NormalMapViewFolderName));

    /// <summary>XIris's material pack, linked as XIris's materials folder where it is set up.</summary>
    public string NormalMapXirisPack => Path.Combine(NormalMapRoot, "xiris");

    public bool NormalMapsEnabled
    {
        get => NormalMapSetting("normal_maps") == "on";
        set => SetNormalMapSetting("normal_maps", value ? "on" : "off");
    }

    /// <summary>Also the other XIPivot packs the enabled games use (NextHD and the like). On unless turned off.</summary>
    public bool NormalMapsIncludeOverlays
    {
        get => NormalMapSetting("normal_maps_overlays") != "off";
        set => SetNormalMapSetting("normal_maps_overlays", value ? "on" : "off");
    }

    /// <summary>Also the game's own textures that no pack replaces. Off unless turned on.</summary>
    public bool NormalMapsIncludeOriginals
    {
        get => NormalMapSetting("normal_maps_originals") == "on";
        set => SetNormalMapSetting("normal_maps_originals", value ? "on" : "off");
    }

    /// <summary>Also keep each texture's colour picture beside its maps, for people who paint their own. Off unless
    /// turned on.</summary>
    public bool NormalMapsSaveColors
    {
        get => NormalMapSetting("normal_maps_colors") == "on";
        set => SetNormalMapSetting("normal_maps_colors", value ? "on" : "off");
    }

    /// <summary>Folders of DATs, of players' own maps, or both (laid out like ROM\...) the person added.</summary>
    public IReadOnlyList<string> NormalMapFolders
    {
        get => ReadList("normal_map_folders");
        set => SetNormalMapSetting("normal_map_folders", JsonSerializer.Serialize(value));
    }

    /// <summary>XIris folders the person chose themselves, beside the ones found automatically.</summary>
    public IReadOnlyList<string> XirisFolders
    {
        get => ReadList("xiris_folders");
        set => SetNormalMapSetting("xiris_folders", JsonSerializer.Serialize(value));
    }

    /// <summary>XIris folders the person said "Not now" to: not offered again (set up from the settings instead).</summary>
    public IReadOnlyList<string> XirisDeclined
    {
        get => ReadList("xiris_declined");
        set => SetNormalMapSetting("xiris_declined", JsonSerializer.Serialize(value));
    }

    /// <summary>The XIris installs for the enabled games (their PlayOnlineViewer and launcher folders) and the ones
    /// chosen by hand, with how each one's material pack stands.</summary>
    public IReadOnlyList<XirisInstall> XirisInstalls()
    {
        var found = new Dictionary<string, XirisInstall>(StringComparer.OrdinalIgnoreCase);
        foreach (var location in Locations().Where(location => location.Enabled))
        {
            var launchers = LauncherConnections(location.Id).Select(connection => connection.LauncherRoot);
            foreach (var folder in XirisIntegration.CandidateFolders(location.GameRoot, launchers))
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                if (!found.ContainsKey(full) && XirisIntegration.IsXirisFolder(full))
                {
                    found[full] = XirisIntegration.Inspect(full, NormalMapXirisPack, location.GameRoot);
                }
            }
        }
        foreach (var folder in XirisFolders)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (!found.ContainsKey(full) && XirisIntegration.IsXirisFolder(full))
            {
                found[full] = XirisIntegration.Inspect(full, NormalMapXirisPack);
            }
        }
        return found.Values.ToArray();
    }

    /// <summary>Every DAT that gets maps, with the view folder its maps are linked into: each enabled game's active
    /// pack, its other XIPivot packs, its original textures (when chosen), and the added folders.</summary>
    public IReadOnlyList<NormalMapSource> NormalMapSources()
    {
        var sources = new List<NormalMapSource>();
        var includeOverlays = NormalMapsIncludeOverlays;
        var includeOriginals = NormalMapsIncludeOriginals;
        foreach (var location in Locations().Where(location => location.Enabled))
        {
            var game = SafeViewName(location.DisplayName);
            var staged = StagingCandidates(location.Id);
            sources.AddRange(staged.Select(candidate => new NormalMapSource(
                ObjectPath(candidate.ObjectSha256), candidate.RelativePath, candidate.ObjectSha256,
                $"{game}/Texture Foundry")));
            if (includeOverlays)
            {
                foreach (var (name, folder) in OtherXipivotPacks(location.Id))
                {
                    sources.AddRange(FolderSources(folder, $"{game}/{SafeViewName(name)}"));
                }
            }
            if (includeOriginals)
            {
                var replaced = staged.Select(candidate => candidate.RelativePath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                using var command = _connection.CreateCommand();
                command.CommandText = """
                    SELECT relative_path,sha256 FROM installation_inventory
                    WHERE location_id=$location AND exists_on_disk=1 AND sha256 IS NOT NULL;
                    """;
                command.Parameters.AddWithValue("$location", location.Id);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var relative = reader.GetString(0);
                    if (!replaced.Contains(relative))
                    {
                        sources.Add(new NormalMapSource(Path.Combine(location.GameRoot, relative), relative,
                            reader.GetString(1), $"{game}/Original"));
                    }
                }
            }
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in NormalMapFolders.Where(Directory.Exists))
        {
            var name = SafeViewName(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)));
            for (var suffix = 2; !names.Add(name); suffix++) name = $"{name} ({suffix})";
            sources.AddRange(FolderSources(folder, name));
        }
        return sources;
    }

    /// <summary>Added folders that can't be found now, such as on an unplugged drive.</summary>
    public IReadOnlyList<string> MissingNormalMapFolders() =>
        NormalMapFolders.Where(folder => !Directory.Exists(folder)).Select(Path.GetFullPath).ToArray();

    /// <summary>Whether the store holds copies of players' own maps (the file stays, empty, once they are gone).</summary>
    public bool HasImportedMaps =>
        new FileInfo(Path.Combine(NormalMapRoot, "imports.jsonl")) is { Exists: true, Length: > 0 };

    /// <summary>Folders that may hold players' own maps, top first: the added folders, then the enabled games' other
    /// XIPivot packs when those are included. Texture Foundry's own map folders are never read as a set.</summary>
    public IReadOnlyList<string> NormalMapSets()
    {
        var sets = NormalMapFolders.Where(Directory.Exists).Select(Path.GetFullPath).ToList();
        if (NormalMapsIncludeOverlays)
        {
            foreach (var location in Locations().Where(location => location.Enabled))
            {
                sets.AddRange(OtherXipivotPacks(location.Id).Select(pack => pack.Folder));
            }
        }
        return sets.Distinct(StringComparer.OrdinalIgnoreCase).Where(folder => !IsNormalMapFolder(folder)).ToArray();
    }

    /// <summary>Inside, or holding, the store or the browse folders: a set there would read Texture Foundry's own
    /// maps back as the player's.</summary>
    public bool IsNormalMapFolder(string folder) =>
        new[] { NormalMapRoot, NormalMapViewRoot }.Any(own => IsPathInside(folder, own) || IsPathInside(own, folder));

    /// <summary>Whether a folder holds pictures a set can use (PNG, TGA or TIFF), not following links.</summary>
    public static bool HasMapPictures(string folder)
    {
        string[] extensions = [".png", ".tga", ".tif", ".tiff"];
        try
        {
            return Directory.EnumerateFiles(folder, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                })
                .Any(file => extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The XIPivot packs an enabled game's launchers list, other than Texture Foundry's own.</summary>
    private IEnumerable<(string Name, string Folder)> OtherXipivotPacks(string locationId)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var connection in LauncherConnections(locationId).Where(item => item.Enabled))
        {
            XipivotEndpoint endpoint;
            IReadOnlyList<string> overlays;
            try
            {
                if (!LauncherIntegration.TryResolveEndpoint(connection, out endpoint)) continue;
                overlays = XipivotConfiguration.ReadOverlayValues(endpoint, File.ReadAllText(endpoint.ConfigurationPath));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                continue;   // (a launcher that can't be read is shown on its card; it just adds no maps here)
            }
            foreach (var overlay in overlays)
            {
                var folder = Path.GetFullPath(Path.Combine(endpoint.OverlayRoot, overlay));
                if (!Directory.Exists(folder) || !seen.Add(folder) || IsOwnPack(folder)) continue;
                yield return (Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), folder);
            }
        }
    }

    /// <summary>Texture Foundry's own overlay is a link into this Library's pack views.</summary>
    private bool IsOwnPack(string folder)
    {
        var target = new DirectoryInfo(folder).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        return target is not null && IsPathInside(target, ManagedJunctionService.FinalPath(Root));
    }

    private static IEnumerable<NormalMapSource> FolderSources(string folder, string view)
    {
        IEnumerable<string> files;
        try
        {
            // (one protected subfolder must not make the whole folder count as empty)
            files = Directory.EnumerateFiles(folder, "*.DAT", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
            }).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        // The ROM folder itself may have been chosen: its name is part of a DAT's path.
        var root = Path.TrimEndingDirectorySeparator(folder);
        if (Regex.IsMatch(Path.GetFileName(root), @"^ROM\d*$", RegexOptions.IgnoreCase))
        {
            root = Path.GetDirectoryName(root) ?? root;
        }
        return files.Select(file => new NormalMapSource(
            file, Path.GetRelativePath(root, file).Replace('\\', '/'), null, view));
    }

    private static string SafeViewName(string name)
    {
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');
        return safe.Length == 0 ? "Game" : safe;
    }

    private IReadOnlyList<string> ReadList(string key)
    {
        var json = NormalMapSetting(key);
        try
        {
            return json is null ? [] : JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private string? NormalMapSetting(string key)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT value FROM library_settings WHERE key=$key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    private void SetNormalMapSetting(string key, string value)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO library_settings(key,value,updated_at_utc) VALUES($key,$value,$updated);
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        ExecuteSerializedWrite(command.ExecuteNonQuery);
    }
}
