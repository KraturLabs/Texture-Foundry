namespace FFXITextureLab.Core;

public sealed record ProjectReviewSelection(
    PackEntry Entry,
    string Label,
    int Priority,
    IReadOnlyList<int> PreferredBlockIndices);

public sealed record ReviewTextureCandidate(
    string SourceKey,
    int SourcePriority,
    int BlockIndex,
    int? PreferredOrder,
    int Width,
    int Height,
    string TextureName,
    bool SupportsFourX,
    bool SupportsThreeX);

public static class ReviewCuration
{
    private sealed record CuratedTarget(
        int Priority,
        string Label,
        int[] PreferredBlocks);

    // These are exact, already-researched comparison cases. They exercise visibly
    // different content and failure modes; this is a review corpus, not an approval list.
    private static readonly Dictionary<string, CuratedTarget> CuratedTargets =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["ROM/27/87.DAT"] = new(0, "Hume Male face — skin, eyes, and hair", [5]),
            ["ROM/1/35.DAT"] = new(1, "Bastok Markets — stone, wood, and architecture", []),
            ["ROM9/0/12.DAT"] = new(2, "Morimar materials — indexed surfaces and cutouts", [6, 16, 20]),
            ["ROM9/0/14.DAT"] = new(3, "Kamihr snow — indexed alpha edge", [14]),
            ["ROM9/2/79.DAT"] = new(4, "Wooden Bench — wood, stone, and mixed atlas", []),
            ["ROM9/2/62.DAT"] = new(5, "Glass of Wine — glass and transparency", []),
            ["ROM/372/96.DAT"] = new(6, "Liber Daemonium — book detail and lettering", []),
            ["ROM9/3/98.DAT"] = new(7, "Ground Flowers — foliage and alpha edges", []),
            ["ROM/225/11.DAT"] = new(8, "Red Bow — thin edges and saturated color", []),
            ["ROM4/2/54.DAT"] = new(9, "Weapon: Algol — fine metallic detail", []),
            ["ROM5/8/43.DAT"] = new(10, "Lantern — metal and smooth glow in one atlas", [3]),
            ["ROM/1/30.DAT"] = new(11, "Ship weather — lightning, stars, and wake", [382, 445, 651]),
            ["ROM/323/13.DAT"] = new(12, "Laser effect — soft core and long beam", [65, 66]),
            ["ROM/239/97.DAT"] = new(13, "Blizzard smoke — soft particle boundary", [20]),
            ["ROM/181/49.DAT"] = new(14, "Chocobo dust — translucent fade", [8]),
        };

    public static IReadOnlyList<ProjectReviewSelection> SelectProjectSources(
        PackProject project,
        DatCatalog? catalog,
        int limit)
    {
        if (limit <= 0)
        {
            return [];
        }

        var candidates = project.Entries.Select(entry =>
        {
            var path = DatCatalog.NormalizeRelativePath(entry.SourceRelativePath);
            CuratedTargets.TryGetValue(path, out var curated);
            var known = catalog is not null && catalog.TryGetEntry(path, out var row) ? row : null;
            return new SourceCandidate(entry, path, known, curated, SourceScore(known));
        }).ToArray();

        var selected = candidates
            .Where(candidate => candidate.Curated is not null)
            .OrderBy(candidate => candidate.Curated!.Priority)
            .ThenBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();

        var selectedIds = selected.Select(candidate => candidate.Entry.EntryId)
            .ToHashSet(StringComparer.Ordinal);
        var groups = candidates
            .Where(candidate => !selectedIds.Contains(candidate.Entry.EntryId))
            .GroupBy(candidate => candidate.Catalog?.Category ?? "other")
            .OrderBy(group => CategoryOrder(group.Key))
            .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(candidate => candidate.Score)
                .ThenBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray())
            .ToArray();

        for (var position = 0; selected.Count < limit; position++)
        {
            var advanced = false;
            foreach (var group in groups)
            {
                if (position >= group.Length || selected.Count >= limit)
                {
                    continue;
                }
                selected.Add(group[position]);
                advanced = true;
            }
            if (!advanced)
            {
                break;
            }
        }

        return selected.Select(candidate =>
        {
            var curated = candidate.Curated;
            var category = candidate.Catalog?.CategoryDisplay ?? "Other texture";
            var label = curated is null
                ? $"{category} • {candidate.Catalog?.DisplayName ?? candidate.Path} • {candidate.Path}"
                : $"Curated • {curated.Label} • {candidate.Path}";
            return new ProjectReviewSelection(
                candidate.Entry,
                label,
                curated?.Priority ?? 1000 + CategoryOrder(candidate.Catalog?.Category ?? "other"),
                curated?.PreferredBlocks ?? []);
        }).ToArray();
    }

    public static IReadOnlyList<ReviewTextureCandidate> SelectTextures(
        IEnumerable<ReviewTextureCandidate> candidates,
        int limit)
    {
        if (limit <= 0)
        {
            return [];
        }

        var all = candidates.ToArray();
        if (all.Length <= limit)
        {
            return all.OrderBy(CandidateOrder).ToArray();
        }

        var selected = all
            .Where(candidate => candidate.PreferredOrder is not null)
            .OrderBy(candidate => candidate.SourcePriority)
            .ThenBy(candidate => candidate.PreferredOrder)
            .ThenBy(candidate => candidate.BlockIndex)
            .Take(limit)
            .ToList();
        var selectedKeys = selected.Select(Key).ToHashSet();
        var representedSources = selected.Select(candidate => candidate.SourceKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        AddRoundRobin(
            all.Where(candidate => !selectedKeys.Contains(Key(candidate)) &&
                                   !representedSources.Contains(candidate.SourceKey)),
            selected,
            selectedKeys,
            limit);
        AddRoundRobin(
            all.Where(candidate => !selectedKeys.Contains(Key(candidate))),
            selected,
            selectedKeys,
            limit);
        return selected;
    }

    private static void AddRoundRobin(
        IEnumerable<ReviewTextureCandidate> candidates,
        List<ReviewTextureCandidate> selected,
        HashSet<(string SourceKey, int BlockIndex)> selectedKeys,
        int limit)
    {
        var groups = candidates
            .GroupBy(candidate => candidate.SourceKey, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Min(candidate => candidate.SourcePriority))
            .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(TextureScore)
                .ThenBy(candidate => candidate.BlockIndex)
                .ToArray())
            .ToArray();
        for (var position = 0; selected.Count < limit; position++)
        {
            var advanced = false;
            foreach (var group in groups)
            {
                if (position >= group.Length || selected.Count >= limit)
                {
                    continue;
                }
                var candidate = group[position];
                if (!selectedKeys.Add(Key(candidate)))
                {
                    continue;
                }
                selected.Add(candidate);
                advanced = true;
            }
            if (!advanced)
            {
                break;
            }
        }
    }

    private static int TextureScore(ReviewTextureCandidate candidate)
    {
        var min = Math.Min(candidate.Width, candidate.Height);
        var max = Math.Max(candidate.Width, candidate.Height);
        var score = min switch
        {
            >= 256 => 500,
            >= 128 => 420,
            >= 64 => 300,
            >= 32 => 120,
            _ => -400,
        };
        if (min > 0 && max / (double)min > 8)
        {
            score -= 250;
        }
        if (!candidate.SupportsFourX && candidate.SupportsThreeX)
        {
            score += 100; // Keep a useful 4x→3x ceiling example visible.
        }
        else if (!candidate.SupportsThreeX)
        {
            score -= 150;
        }
        var name = candidate.TextureName.Trim();
        if (name.Length >= 5)
        {
            score += 80;
        }
        if (IsPlaceholderName(name))
        {
            score -= 700;
        }
        return score;
    }

    private static int SourceScore(DatCatalogEntry? entry)
    {
        if (entry is null)
        {
            return 0;
        }
        var score = entry.Confidence.ToLowerInvariant() switch
        {
            "verified" => 400,
            "metadata-exact" => 350,
            "high" => 300,
            _ => 0,
        };
        score += entry.EligibleTextureCount switch
        {
            <= 0 => -2000,
            <= 16 => 300,
            <= 96 => 150,
            > 400 => -250,
            _ => 0,
        };
        score += entry.TextureNames.Any(name => !IsPlaceholderName(name) && name.Trim().Length >= 5)
            ? 150
            : -300;
        score += entry.Dimensions.Any(IsUsefulDimension) ? 200 : -300;
        return score;
    }

    private static bool IsUsefulDimension(string value)
    {
        var parts = value.ToLowerInvariant().Split('x', 2);
        return parts.Length == 2 && int.TryParse(parts[0], out var width) &&
               int.TryParse(parts[1], out var height) && Math.Min(width, height) >= 32;
    }

    private static bool IsPlaceholderName(string value)
    {
        var name = value.Trim().ToLowerInvariant();
        return name.Length < 3 || name is "none" or "null" or "blank" or "dummy" or "texture" ||
               name.Contains("dummy", StringComparison.Ordinal) ||
               name.Contains("placeholder", StringComparison.Ordinal);
    }

    private static int CategoryOrder(string category) => category.ToLowerInvariant() switch
    {
        "character-model" => 0,
        "zone-scenery" => 1,
        "entity-model" => 2,
        "furniture" => 3,
        "effect" => 4,
        "object" => 5,
        "cutscene-artwork" => 6,
        "image" => 7,
        "named-asset" => 8,
        "animation" => 9,
        "unknown" => 10,
        _ => 11,
    };

    private static (int SourcePriority, int Preferred, int NegativeScore, int BlockIndex) CandidateOrder(
        ReviewTextureCandidate candidate) =>
        (candidate.SourcePriority, candidate.PreferredOrder ?? int.MaxValue, -TextureScore(candidate), candidate.BlockIndex);

    private static (string SourceKey, int BlockIndex) Key(ReviewTextureCandidate candidate) =>
        (candidate.SourceKey.ToUpperInvariant(), candidate.BlockIndex);

    private sealed record SourceCandidate(
        PackEntry Entry,
        string Path,
        DatCatalogEntry? Catalog,
        CuratedTarget? Curated,
        int Score);
}
