using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace FFXITextureLab.Core;

/// <summary>The two content groups a Texture Set can belong to. Membership is Library-owned: a
/// source DAT under the environment or furniture family is Environment, every other classified DAT
/// is Everything Else, and a DAT with no Library membership at all is not in any Texture Set.</summary>
public static class TextureSetGroups
{
    public const string Environment = "environment";
    public const string EverythingElse = "everything-else";

    public static bool IsKnown(string? value) => value is Environment or EverythingElse;

    public static string DisplayName(string group) => group switch
    {
        Environment => EnhanceRecipes.EnvironmentName,
        EverythingElse => EnhanceRecipes.EverythingElseName,
        _ => throw new ArgumentException($"Unknown Texture Set group: {group}", nameof(group)),
    };
}

/// <summary>The exact reusable-output identity of a Texture Set: content group, build variant
/// (Detail + Color) and the full Enhance model-recipe pair. The pair stays internal; some
/// Environment DATs carry effect/water/atmospheric blocks that the Everything Else recipe processes,
/// so the opposite side genuinely alters an Environment set's bytes.</summary>
public sealed record TextureSetKey(string Group, string RecipeId, string ModelRecipeId)
{
    public string Key => $"{Group}|{RecipeId}|{ModelRecipeId}";

    public static TextureSetKey? TryParse(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var parts = key.Split('|', 3);
        if (parts.Length != 3 || !TextureSetGroups.IsKnown(parts[0]) || !BuildVariants.IsKnown(parts[1]) ||
            string.IsNullOrWhiteSpace(parts[2]))
            return null;
        return new TextureSetKey(parts[0], parts[1], parts[2]);
    }

    public static TextureSetKey Require(string key) =>
        TryParse(key) ?? throw new ArgumentException($"Unknown Texture Set key: {key}", nameof(key));

    /// <summary>The recipe text for this set's own group, e.g. <c>builtin:pbrify-v4</c> or
    /// <c>builtin:hdcube3+builtin:texturedat2</c>.</summary>
    public string OwnRecipeText => TextureSetLabels.RecipeSide(ModelRecipeId, Group);
    public string OppositeRecipeText => TextureSetLabels.RecipeSide(ModelRecipeId,
        Group == TextureSetGroups.Environment ? TextureSetGroups.EverythingElse : TextureSetGroups.Environment);
}

public sealed record TextureSetSummary(
    TextureSetKey Key,
    string Label,
    string RecipeLabel,
    int VariantCount,
    long StoredBytes,
    int UsedByPackCount)
{
    public string GroupName => TextureSetGroups.DisplayName(Key.Group);
    public string DetailTag => TextureSetLabels.DetailTag(Key.RecipeId);
    public string ColorTag => TextureSetLabels.ColorTag(Key.RecipeId);
}

public sealed record TexturePack(string Id, string Name, string? EnvironmentSetKey, string? EverythingElseSetKey)
{
    public bool References(TextureSetKey key) => References(key.Key);
    public bool References(string key) =>
        string.Equals(EnvironmentSetKey, key, StringComparison.Ordinal) ||
        string.Equals(EverythingElseSetKey, key, StringComparison.Ordinal);
    public bool SamePair(string? environmentSetKey, string? everythingElseSetKey) =>
        string.Equals(EnvironmentSetKey, environmentSetKey, StringComparison.Ordinal) &&
        string.Equals(EverythingElseSetKey, everythingElseSetKey, StringComparison.Ordinal);
}

public sealed record TextureSetDeletionPlan(
    IReadOnlyList<TextureSetKey> Sets,
    int VariantCount,
    IReadOnlyList<TexturePack> PacksToDelete,
    long ReclaimableBytes,
    bool BlockedByActivePack);

public sealed record TextureSetDeletionSummary(int VariantsDeleted, int PacksDeleted, int ObjectsDeleted, long BytesReclaimed);

/// <summary>User-facing wording for sets and recipes without any Python process: built-in names are
/// fixed, Custom Model names come from the existing registry file when it is readable, and anything
/// else shows its identifier.</summary>
public sealed class TextureSetLabels
{
    private static readonly IReadOnlyDictionary<string, string> BuiltIn = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["builtin:pbrify-v4"] = "PBRify V4",
        ["builtin:hdcube3"] = "HDCube3",
        ["builtin:texturedat2"] = "TextureDAT2",
    };
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);

    public TextureSetLabels(string? customModelsRoot = null)
    {
        foreach (var pair in BuiltIn) _names[pair.Key] = pair.Value;
        var registry = Path.Combine(customModelsRoot ?? ProjectLocator.CustomModelsRoot(), "registry.json");
        try
        {
            if (!File.Exists(registry)) return;
            using var document = JsonDocument.Parse(File.ReadAllText(registry));
            if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Object) return;
            foreach (var model in models.EnumerateObject())
            {
                if (model.Value.ValueKind == JsonValueKind.Object &&
                    model.Value.TryGetProperty("display_name", out var name) && name.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(name.GetString()))
                    _names[model.Name] = name.GetString()!;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Labels degrade to identifiers; the registry is never required to show Packs.
        }
    }

    public string ModelName(string id) => _names.TryGetValue(id, out var name) ? name : id;

    /// <summary>"PBRify V4" or "HDCube3 + TextureDAT2"; never "+ None".</summary>
    public string RecipeName(string recipeText) =>
        string.Join(" + ", recipeText.Split('+', StringSplitOptions.RemoveEmptyEntries).Select(ModelName));

    public static string DetailName(string recipeId) =>
        BuildVariants.IsDoublePassFourX(recipeId) ? "4x Double" : $"{BuildVariants.RequestedScale(recipeId)}x";

    public static string ColorName(string recipeId) =>
        BuildVariants.IsEnhancedColor(recipeId) ? "Enhanced Color" : "Standard Color";

    /// <summary>Compact chip text: 2×, 3×, 4× or 4×D.</summary>
    public static string DetailTag(string recipeId) =>
        BuildVariants.IsDoublePassFourX(recipeId) ? "4×D" : $"{BuildVariants.RequestedScale(recipeId)}×";

    /// <summary>Compact chip text: Std or Enh.</summary>
    public static string ColorTag(string recipeId) =>
        BuildVariants.IsEnhancedColor(recipeId) ? "Enh" : "Std";

    /// <summary>"PBRify V4 · 4x · Standard Color" — only this set's own group recipe.</summary>
    public string SetLabel(TextureSetKey key) =>
        $"{RecipeName(key.OwnRecipeText)} · {DetailName(key.RecipeId)} · {ColorName(key.RecipeId)}";

    /// <summary>Labels for a group of sets, adding the hidden opposite-side dependency only where two
    /// sets in the same group would otherwise read identically.</summary>
    public IReadOnlyDictionary<TextureSetKey, string> SetLabels(IEnumerable<TextureSetKey> keys)
    {
        var result = new Dictionary<TextureSetKey, string>();
        foreach (var collision in keys.Distinct().GroupBy(key => (key.Group, Label: SetLabel(key))))
        {
            var members = collision.ToArray();
            foreach (var key in members)
                result[key] = members.Length == 1 ? collision.Key.Label
                    : $"{collision.Key.Label} (with {RecipeName(key.OppositeRecipeText)})";
        }
        return result;
    }

    /// <summary>Recipe-only text for chip presentation ("PBRify V4"), with the same collision-only
    /// "(with ...)" suffix as <see cref="SetLabels"/>; Detail and Color are shown as chips instead.</summary>
    public IReadOnlyDictionary<TextureSetKey, string> RecipeLabels(IEnumerable<TextureSetKey> keys)
    {
        var result = new Dictionary<TextureSetKey, string>();
        foreach (var collision in keys.Distinct().GroupBy(key => (key.Group, Label: SetLabel(key))))
        {
            var members = collision.ToArray();
            foreach (var key in members)
                result[key] = members.Length == 1 ? RecipeName(key.OwnRecipeText)
                    : $"{RecipeName(key.OwnRecipeText)} (with {RecipeName(key.OppositeRecipeText)})";
        }
        return result;
    }

    internal static string RecipeSide(string modelRecipeId, string group)
    {
        var prefix = group == TextureSetGroups.Environment ? "environment=" : "everything-else=";
        foreach (var part in modelRecipeId.Split(';'))
            if (part.StartsWith(prefix, StringComparison.Ordinal)) return part[prefix.Length..];
        return modelRecipeId;
    }

    public static string FormatBytes(long bytes)
    {
        const double unit = 1024;
        if (bytes >= unit * unit * unit) return $"{bytes / (unit * unit * unit):0.0} GB";
        if (bytes >= unit * unit) return $"{bytes / (unit * unit):0.0} MB";
        if (bytes >= unit) return $"{bytes / unit:0} KB";
        return $"{bytes} B";
    }
}

public sealed partial class FederatedLibrary
{
    private const string TexturePacksSetting = "texture_packs";
    private const string ActiveTexturePackSetting = "active_texture_pack";
    private const string PinnedTexturePackSetting = "active_texture_pack_pinned";

    // Every variant row with its Library-derived content group. Sources whose DAT has no membership
    // in any registered installation carry a NULL group and never join a Texture Set.
    private const string ClassifiedVariantsSql = """
        WITH RECURSIVE source_paths(sha256,location_id,relative_path) AS (
          SELECT DISTINCT d.sha256,d.location_id,d.relative_path
          FROM installation_inventory d
          JOIN locations l ON l.id=d.location_id AND l.table_fingerprint IS NOT NULL
          WHERE d.sha256 IS NOT NULL
            AND d.sha256 IN (SELECT source_dat_sha256 FROM built_dat_variants)
        ), ancestors(sha256,id,parent_id) AS (
          SELECT s.sha256,n.id,n.parent_id
          FROM source_paths s
          JOIN logical_location_path_membership m
            ON m.location_id=s.location_id AND m.relative_path=s.relative_path
          JOIN logical_nodes n ON n.id=m.node_id
          UNION
          SELECT a.sha256,n.id,n.parent_id FROM ancestors a JOIN logical_nodes n ON n.id=a.parent_id
        ), source_groups AS (
          SELECT sha256,
            CASE WHEN MAX(CASE WHEN id IN ('family:environment','family:furniture-and-objects') THEN 1 ELSE 0 END)=1
                 THEN 'environment' ELSE 'everything-else' END AS content_group
          FROM ancestors GROUP BY sha256
        ), variants AS (
          SELECT v.variant_key,v.source_dat_sha256,v.object_sha256,g.content_group,
            json_extract(v.provenance_json,'$.recipeId') AS recipe_id,
            COALESCE(json_extract(v.provenance_json,'$.modelRecipeId'),$defaultRecipes) AS model_recipe_id,
            json_extract(v.provenance_json,'$.reportSha256') AS report_sha256,
            COALESCE(json_extract(v.provenance_json,'$.compatibilityEvidence.facts.outputBytes'),o.byte_count) AS output_bytes
          FROM built_dat_variants v
          LEFT JOIN source_groups g ON g.sha256=v.source_dat_sha256
          LEFT JOIN verified_objects o ON o.object_sha256=v.object_sha256
        )
        """;

    private sealed record ClassifiedVariant(string VariantKey, string Source, string Object, string? ReportSha256,
        long? OutputBytes, TextureSetKey Set);

    public IReadOnlyList<TextureSetSummary> ListTextureSets(TextureSetLabels? labels = null)
    {
        labels ??= new TextureSetLabels();
        var packs = TexturePacks();
        var sets = new Dictionary<TextureSetKey, (int Variants, HashSet<string> Objects, long Bytes)>();
        foreach (var variant in ReadClassifiedVariants())
        {
            if (!sets.TryGetValue(variant.Set, out var set))
                sets[variant.Set] = set = (0, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
            var bytes = set.Bytes;
            if (set.Objects.Add(variant.Object)) bytes += variant.OutputBytes ?? 0;
            sets[variant.Set] = (set.Variants + 1, set.Objects, bytes);
        }
        var names = labels.SetLabels(sets.Keys);
        var recipes = labels.RecipeLabels(sets.Keys);
        return sets
            .Select(pair => new TextureSetSummary(pair.Key, names[pair.Key], recipes[pair.Key], pair.Value.Variants, pair.Value.Bytes,
                packs.Count(pack => pack.References(pair.Key))))
            .OrderBy(set => set.Key.Group == TextureSetGroups.Environment ? 0 : 1)
            .ThenBy(set => set.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(set => set.Key.Key, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>True when at least one classified generated variant exists for the set.</summary>
    public bool TextureSetExists(TextureSetKey key) => ReadClassifiedVariants(key).Count > 0;

    private List<ClassifiedVariant> ReadClassifiedVariants(TextureSetKey? only = null)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = ClassifiedVariantsSql + """
            SELECT variant_key,source_dat_sha256,object_sha256,content_group,recipe_id,model_recipe_id,report_sha256,output_bytes
            FROM variants WHERE content_group IS NOT NULL AND recipe_id IS NOT NULL
            """ + (only is null ? ";" : " AND content_group=$group AND recipe_id=$recipe AND model_recipe_id=$model;");
        command.Parameters.AddWithValue("$defaultRecipes", EnhanceRecipes.DefaultIdentity);
        if (only is not null)
        {
            command.Parameters.AddWithValue("$group", only.Group);
            command.Parameters.AddWithValue("$recipe", only.RecipeId);
            command.Parameters.AddWithValue("$model", only.ModelRecipeId);
        }
        using var reader = command.ExecuteReader();
        var rows = new List<ClassifiedVariant>();
        while (reader.Read())
        {
            var recipe = reader.GetString(4);
            if (!BuildVariants.IsKnown(recipe)) continue;
            rows.Add(new ClassifiedVariant(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetInt64(7),
                new TextureSetKey(reader.GetString(3), recipe, reader.GetString(5))));
        }
        return rows;
    }

    // ---- Pack records -------------------------------------------------------------------------

    public IReadOnlyList<TexturePack> TexturePacks()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT value FROM library_settings WHERE key=$key;";
        command.Parameters.AddWithValue("$key", TexturePacksSetting);
        return ParseTexturePacks(command.ExecuteScalar() as string);
    }

    private static IReadOnlyList<TexturePack> ParseTexturePacks(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var packs = new List<TexturePack>();
            if (JsonNode.Parse(json) is not JsonObject document || document["packs"] is not JsonArray array) return packs;
            foreach (var node in array.OfType<JsonObject>())
            {
                var id = node["id"]?.GetValue<string>();
                var name = node["name"]?.GetValue<string>();
                var environment = node["environmentSetKey"]?.GetValue<string>();
                var everythingElse = node["everythingElseSetKey"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;
                if (environment is not null && TextureSetKey.TryParse(environment)?.Group != TextureSetGroups.Environment) continue;
                if (everythingElse is not null && TextureSetKey.TryParse(everythingElse)?.Group != TextureSetGroups.EverythingElse) continue;
                if (environment is null && everythingElse is null) continue;
                packs.Add(new TexturePack(id, name, environment, everythingElse));
            }
            return packs;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return [];
        }
    }

    private static string SerializeTexturePacks(IEnumerable<TexturePack> packs) => new JsonObject
    {
        ["schemaVersion"] = 1,
        ["packs"] = new JsonArray(packs.Select(pack => (JsonNode)new JsonObject
        {
            ["id"] = pack.Id,
            ["name"] = pack.Name,
            ["environmentSetKey"] = pack.EnvironmentSetKey,
            ["everythingElseSetKey"] = pack.EverythingElseSetKey,
        }).ToArray()),
    }.ToJsonString();

    public string? ActiveTexturePackId
    {
        get
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT value FROM library_settings WHERE key=$key;";
            command.Parameters.AddWithValue("$key", ActiveTexturePackSetting);
            var id = command.ExecuteScalar() as string;
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }
    }

    public TexturePack? ActiveTexturePack()
    {
        var id = ActiveTexturePackId;
        return id is null ? null : TexturePacks().FirstOrDefault(pack => pack.Id == id);
    }

    /// <summary>True once the user chose the active pack from Packs. Enhance then still creates or
    /// reuses packs but no longer replaces that choice; the next manual activation replaces it.</summary>
    public bool ActiveTexturePackIsPinned
    {
        get
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT value FROM library_settings WHERE key=$key;";
            command.Parameters.AddWithValue("$key", PinnedTexturePackSetting);
            return command.ExecuteScalar() as string == "1" && ActiveTexturePackId is not null;
        }
    }

    private void WriteTexturePacks(SqliteTransaction transaction, IEnumerable<TexturePack> packs, string? activeId, bool writeActive,
        bool? pinned = null)
    {
        if (pinned is not null)
        {
            if (pinned.Value)
                ExecuteInTransaction(transaction, """
                    INSERT OR REPLACE INTO library_settings(key,value,updated_at_utc) VALUES($key,'1',$updated);
                    """, ("$key", PinnedTexturePackSetting), ("$updated", DateTimeOffset.UtcNow.ToString("O")));
            else
                ExecuteInTransaction(transaction, "DELETE FROM library_settings WHERE key=$key;", ("$key", PinnedTexturePackSetting));
        }
        ExecuteInTransaction(transaction, """
            INSERT OR REPLACE INTO library_settings(key,value,updated_at_utc) VALUES($key,$value,$updated);
            """, ("$key", TexturePacksSetting), ("$value", SerializeTexturePacks(packs)),
            ("$updated", DateTimeOffset.UtcNow.ToString("O")));
        if (!writeActive) return;
        if (activeId is null)
            ExecuteInTransaction(transaction, "DELETE FROM library_settings WHERE key=$key;", ("$key", ActiveTexturePackSetting));
        else
            ExecuteInTransaction(transaction, """
                INSERT OR REPLACE INTO library_settings(key,value,updated_at_utc) VALUES($key,$value,$updated);
                """, ("$key", ActiveTexturePackSetting), ("$value", activeId),
                ("$updated", DateTimeOffset.UtcNow.ToString("O")));
    }

    private static void RequirePackSides(string? environmentSetKey, string? everythingElseSetKey)
    {
        if (environmentSetKey is null && everythingElseSetKey is null)
            throw new ArgumentException("Choose at least one Texture Set for the pack.");
        if (environmentSetKey is not null && TextureSetKey.Require(environmentSetKey).Group != TextureSetGroups.Environment)
            throw new ArgumentException("Only an Environment Texture Set can fill the Environment slot.");
        if (everythingElseSetKey is not null && TextureSetKey.Require(everythingElseSetKey).Group != TextureSetGroups.EverythingElse)
            throw new ArgumentException("Only an Everything Else Texture Set can fill the Everything Else slot.");
    }

    /// <summary>Manual composition from existing work. No enhancement, no copies; only an association.</summary>
    public TexturePack CreateTexturePack(string? environmentSetKey, string? everythingElseSetKey, string? name = null,
        TextureSetLabels? labels = null)
    {
        RequirePackSides(environmentSetKey, everythingElseSetKey);
        foreach (var key in new[] { environmentSetKey, everythingElseSetKey }.Where(key => key is not null))
            if (!TextureSetExists(TextureSetKey.Require(key!)))
                throw new InvalidOperationException("That Texture Set no longer has generated textures.");
        using var lease = AcquireSerializedWrite();
        var packs = TexturePacks().ToList();
        if (packs.Any(pack => pack.SamePair(environmentSetKey, everythingElseSetKey)))
            throw new InvalidOperationException("A pack with exactly these Texture Sets already exists.");
        using var transaction = BeginSerializedWrite();
        var pack = new TexturePack(Guid.NewGuid().ToString("N"),
            UniquePackName(packs, string.IsNullOrWhiteSpace(name)
                ? AutoPackName(environmentSetKey, everythingElseSetKey, labels ?? new TextureSetLabels()) : name.Trim()),
            environmentSetKey, everythingElseSetKey);
        packs.Add(pack);
        WriteTexturePacks(transaction, packs, null, writeActive: false);
        transaction.Commit();
        return pack;
    }

    public void RenameTexturePack(string id, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Enter a pack name.", nameof(name));
        using var lease = AcquireSerializedWrite();
        var packs = TexturePacks().ToList();
        var index = packs.FindIndex(pack => pack.Id == id);
        if (index < 0) throw new KeyNotFoundException("That pack no longer exists.");
        packs[index] = packs[index] with { Name = name.Trim() };
        using var transaction = BeginSerializedWrite();
        WriteTexturePacks(transaction, packs, null, writeActive: false);
        transaction.Commit();
    }

    public const string ActivePackDeleteMessage = "This pack is active. Activate another pack before deleting it.";
    public const string ActivePackSetDeleteMessage =
        "This Texture Set is used by the active pack. Activate another pack before deleting it.";

    /// <summary>Deletes only the association. Texture Sets and generated textures stay.</summary>
    public void DeleteTexturePack(string id)
    {
        using var lease = AcquireSerializedWrite();
        if (ActiveTexturePackId == id) throw new InvalidOperationException(ActivePackDeleteMessage);
        var packs = TexturePacks().ToList();
        if (packs.RemoveAll(pack => pack.Id == id) == 0) throw new KeyNotFoundException("That pack no longer exists.");
        using var transaction = BeginSerializedWrite();
        WriteTexturePacks(transaction, packs, null, writeActive: false);
        transaction.Commit();
    }

    /// <param name="explicitChoice">True for the user's Packs-page choice, which pins the active pack
    /// against automatic Enhance activation until the next manual activation.</param>
    public void ActivateTexturePack(string id, bool explicitChoice = false)
    {
        using var lease = AcquireSerializedWrite();
        var packs = TexturePacks();
        if (packs.All(pack => pack.Id != id)) throw new KeyNotFoundException("That pack no longer exists.");
        using var transaction = BeginSerializedWrite();
        WriteTexturePacks(transaction, packs, id, writeActive: true, pinned: explicitChoice ? true : null);
        transaction.Commit();
    }

    /// <summary>After Enhance has saved work: find or create the pack for exactly the sets this run
    /// configuration now has (partial pairs included) and keep any user name. It becomes active unless
    /// the user pinned an active pack from Packs. Returns null when no classified generated variant
    /// exists for the configuration.</summary>
    public TexturePack? RecordTexturePackForRun(string recipeId, string modelRecipeId, TextureSetLabels? labels = null)
    {
        if (!BuildVariants.IsKnown(recipeId)) throw new ArgumentException($"Unknown build variant: {recipeId}", nameof(recipeId));
        var environment = new TextureSetKey(TextureSetGroups.Environment, recipeId, modelRecipeId);
        var everythingElse = new TextureSetKey(TextureSetGroups.EverythingElse, recipeId, modelRecipeId);
        var environmentKey = TextureSetExists(environment) ? environment.Key : null;
        var everythingElseKey = TextureSetExists(everythingElse) ? everythingElse.Key : null;
        if (environmentKey is null && everythingElseKey is null) return null;
        using var lease = AcquireSerializedWrite();
        var packs = TexturePacks().ToList();
        var pack = packs.FirstOrDefault(existing => existing.SamePair(environmentKey, everythingElseKey));
        if (pack is null)
        {
            pack = new TexturePack(Guid.NewGuid().ToString("N"),
                UniquePackName(packs, AutoPackName(environmentKey, everythingElseKey, labels ?? new TextureSetLabels())),
                environmentKey, everythingElseKey);
            packs.Add(pack);
        }
        var keepPinned = ActiveTexturePackIsPinned && packs.Any(existing => existing.Id == ActiveTexturePackId);
        using var transaction = BeginSerializedWrite();
        WriteTexturePacks(transaction, packs, pack.Id, writeActive: !keepPinned);
        transaction.Commit();
        return pack;
    }

    private static string AutoPackName(string? environmentSetKey, string? everythingElseSetKey, TextureSetLabels labels)
    {
        var environment = environmentSetKey is null ? null : TextureSetKey.Require(environmentSetKey);
        var everythingElse = everythingElseSetKey is null ? null : TextureSetKey.Require(everythingElseSetKey);
        // Detail and Color already appear as chips under the name, so generated names carry only
        // the composition. Existing pack names are never rewritten.
        if (environment is not null && everythingElse is not null)
            return $"{labels.RecipeName(environment.OwnRecipeText)} / {labels.RecipeName(everythingElse.OwnRecipeText)}";
        var only = environment ?? everythingElse!;
        return $"{TextureSetGroups.DisplayName(only.Group)} only · {labels.RecipeName(only.OwnRecipeText)}";
    }

    private static string UniquePackName(IReadOnlyCollection<TexturePack> packs, string name)
    {
        var candidate = name;
        for (var suffix = 2; packs.Any(pack => pack.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)); suffix++)
            candidate = $"{name} ({suffix})";
        return candidate;
    }

    // ---- Staging ------------------------------------------------------------------------------

    /// <summary>What the existing XIPivot pipeline should stage for an installation: the active pack's
    /// variants when a pack is active, otherwise the historical per-source pointers.</summary>
    public IReadOnlyList<PackViewCandidate> StagingCandidates(string locationId)
    {
        var active = ActiveTexturePack();
        return active is null ? ImportedPackCandidates(locationId) : TexturePackCandidates(locationId, active);
    }

    /// <summary>Two index-friendly reads and an in-memory join: the installation's classified DAT
    /// paths (content group plus default-membership flag) and only the variants whose provenance matches
    /// one of the pack's set keys. A None side stages nothing for that group, so the original game
    /// textures remain there. No per-row file I/O.</summary>
    public IReadOnlyList<PackViewCandidate> TexturePackCandidates(string locationId, TexturePack pack)
    {
        var environment = pack.EnvironmentSetKey is null ? null : TextureSetKey.Require(pack.EnvironmentSetKey);
        var everythingElse = pack.EverythingElseSetKey is null ? null : TextureSetKey.Require(pack.EverythingElseSetKey);
        if (environment is null && everythingElse is null) return [];

        // (source sha) -> best candidate per side, preferring an explicit Other build, then the current
        // transparency recipe (a repaired DAT keeps its older build beside it, GitHub #13), then the lowest key.
        var environmentVariants = new Dictionary<string, (string Object, bool Other, bool Current, string Key)>(StringComparer.OrdinalIgnoreCase);
        var everythingElseVariants = new Dictionary<string, (string Object, bool Other, bool Current, string Key)>(StringComparer.OrdinalIgnoreCase);
        using (var command = _connection.CreateCommand())
        {
            var sides = new List<string>();
            if (environment is not null) sides.Add("(recipe_id=$envRecipe AND model_recipe_id=$envModel)");
            if (everythingElse is not null) sides.Add("(recipe_id=$eeRecipe AND model_recipe_id=$eeModel)");
            command.CommandText = """
                SELECT source_dat_sha256,object_sha256,variant_key,recipe_id,model_recipe_id,policy_mode,alpha_recipe FROM (
                  SELECT v.source_dat_sha256,v.object_sha256,v.variant_key,
                    json_extract(v.provenance_json,'$.recipeId') AS recipe_id,
                    COALESCE(json_extract(v.provenance_json,'$.modelRecipeId'),$defaultRecipes) AS model_recipe_id,
                    COALESCE(json_extract(v.provenance_json,'$.policyMode'),'default') AS policy_mode,
                    json_extract(v.provenance_json,'$.alphaRecipe') AS alpha_recipe
                  FROM built_dat_variants v
                  WHERE v.source_dat_sha256 IN (
                    SELECT sha256 FROM installation_inventory
                    WHERE location_id=$location AND exists_on_disk=1 AND sha256 IS NOT NULL))
                WHERE
                """ + string.Join(" OR ", sides) + ";";
            command.Parameters.AddWithValue("$location", locationId);
            command.Parameters.AddWithValue("$defaultRecipes", EnhanceRecipes.DefaultIdentity);
            if (environment is not null)
            {
                command.Parameters.AddWithValue("$envRecipe", environment.RecipeId);
                command.Parameters.AddWithValue("$envModel", environment.ModelRecipeId);
            }
            if (everythingElse is not null)
            {
                command.Parameters.AddWithValue("$eeRecipe", everythingElse.RecipeId);
                command.Parameters.AddWithValue("$eeModel", everythingElse.ModelRecipeId);
            }
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var source = reader.GetString(0);
                var candidate = (Object: reader.GetString(1), Other: reader.GetString(5) == EnhancementPolicies.Other,
                    Current: !reader.IsDBNull(6) && reader.GetString(6) == BuildReport.CurrentAlphaRecipe, Key: reader.GetString(2));
                var recipe = reader.GetString(3);
                var model = reader.GetString(4);
                // One Enhance run gives both sides the same recipe pair, so a variant can belong to each.
                foreach (var (side, target) in new[] { (environment, environmentVariants), (everythingElse, everythingElseVariants) })
                {
                    if (side is null || recipe != side.RecipeId || model != side.ModelRecipeId) continue;
                    if (!target.TryGetValue(source, out var current) ||
                        (candidate.Other != current.Other ? candidate.Other
                            : candidate.Current != current.Current ? candidate.Current
                            : string.CompareOrdinal(candidate.Key, current.Key) < 0))
                        target[source] = candidate;
                }
            }
        }
        if (environmentVariants.Count == 0 && everythingElseVariants.Count == 0) return [];

        using var paths = _connection.CreateCommand();
        paths.CommandText = """
            WITH RECURSIVE paths(relative_path,sha256) AS (
              SELECT d.relative_path,d.sha256 FROM installation_inventory d
              WHERE d.location_id=$location AND d.exists_on_disk=1 AND d.sha256 IS NOT NULL
            ), ancestors(relative_path,id,parent_id) AS (
              SELECT m.relative_path,n.id,n.parent_id FROM paths p
              JOIN logical_location_path_membership m ON m.location_id=$location AND m.relative_path=p.relative_path
              JOIN logical_nodes n ON n.id=m.node_id
              UNION
              SELECT a.relative_path,n.id,n.parent_id FROM ancestors a JOIN logical_nodes n ON n.id=a.parent_id
            ), path_groups AS (
              SELECT relative_path,
                MAX(CASE WHEN id IN ('family:environment','family:furniture-and-objects') THEN 1 ELSE 0 END) AS is_environment
              FROM ancestors GROUP BY relative_path
            ), path_policy AS (
              SELECT relative_path,MAX(CASE WHEN policy_mode='default' THEN 1 ELSE 0 END) AS has_default
              FROM logical_location_path_membership WHERE location_id=$location GROUP BY relative_path
            )
            SELECT p.relative_path,p.sha256,g.is_environment,pp.has_default
            FROM paths p
            JOIN path_groups g ON g.relative_path=p.relative_path
            JOIN path_policy pp ON pp.relative_path=p.relative_path
            ORDER BY p.relative_path COLLATE NOCASE;
            """;
        paths.Parameters.AddWithValue("$location", locationId);
        using var rows = paths.ExecuteReader();
        var result = new List<PackViewCandidate>();
        while (rows.Read())
        {
            var side = rows.GetInt32(2) == 1 ? environmentVariants : everythingElseVariants;
            if (!side.TryGetValue(rows.GetString(1), out var variant)) continue;
            if (!variant.Other && rows.GetInt32(3) != 1) continue;
            result.Add(new PackViewCandidate(locationId, rows.GetString(0), variant.Object));
        }
        return result;
    }

    // ---- Deletion -----------------------------------------------------------------------------

    public TextureSetDeletionPlan PlanTextureSetDeletion(IReadOnlyCollection<TextureSetKey> keys)
    {
        var selected = keys.Distinct().ToArray();
        var packs = TexturePacks();
        var activeId = ActiveTexturePackId;
        var affected = packs.Where(pack => selected.Any(pack.References)).ToArray();
        var blocked = affected.Any(pack => pack.Id == activeId);
        var (variants, reclaimable) = UnreferencedAfterDeletion(selected);
        return new TextureSetDeletionPlan(selected, variants.Count, affected, reclaimable.Sum(o => o.Bytes), blocked);
    }

    /// <summary>The selected variants and the objects (outputs and their retained reports) that no
    /// remaining variant, pack view or legacy owner still references.</summary>
    private (List<ClassifiedVariant> Variants, List<(string Sha256, long Bytes)> Objects) UnreferencedAfterDeletion(
        IReadOnlyCollection<TextureSetKey> keys)
    {
        var all = ReadClassifiedVariants();
        var selectedKeys = keys.ToHashSet();
        var variants = all.Where(variant => selectedKeys.Contains(variant.Set)).ToList();
        return (variants, UnreferencedObjects(variants.Select(variant =>
            (variant.VariantKey, variant.Object, variant.ReportSha256, variant.OutputBytes)).ToArray()));
    }

    /// <summary>The outputs and reports of these variants that nothing else would reference once they are gone.</summary>
    private List<(string Sha256, long Bytes)> UnreferencedObjects(
        IReadOnlyCollection<(string Key, string Object, string? Report, long? Bytes)> variants)
    {
        if (variants.Count == 0) return [];
        var removedKeys = variants.Select(variant => variant.Key).ToHashSet(StringComparer.Ordinal);
        var candidates = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var reportSizes = ReadVerifiedSizes(variants.Where(v => v.Report is not null).Select(v => v.Report!));
        foreach (var variant in variants)
        {
            candidates.TryAdd(variant.Object, variant.Bytes ?? 0);
            if (variant.Report is not null)
                candidates.TryAdd(variant.Report, reportSizes.GetValueOrDefault(variant.Report));
        }
        // Remaining rows keep their objects, including provenance of variants outside any set.
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = """
                SELECT variant_key,object_sha256,json_extract(provenance_json,'$.reportSha256') FROM built_dat_variants
                UNION ALL SELECT NULL,object_sha256,NULL FROM enhanced_objects;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0) && removedKeys.Contains(reader.GetString(0))) continue;
                candidates.Remove(reader.GetString(1));
                if (!reader.IsDBNull(2)) candidates.Remove(reader.GetString(2));
            }
        }
        return candidates.Select(pair => (pair.Key, pair.Value)).ToList();
    }

    private Dictionary<string, long> ReadVerifiedSizes(IEnumerable<string> shas)
    {
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var wanted = shas.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return sizes;
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT object_sha256,byte_count FROM verified_objects;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (wanted.Contains(reader.GetString(0))) sizes[reader.GetString(0)] = reader.GetInt64(1);
        return sizes;
    }

    /// <summary>Deletes the selected sets' generated variants, every pack referencing them, and the
    /// physical objects that thereby become unreferenced. Refused while the active pack uses one of
    /// them or while an enhancement batch is running.</summary>
    public TextureSetDeletionSummary DeleteTextureSets(IReadOnlyCollection<TextureSetKey> keys)
    {
        if (CumulativeBatchWorkspace.HasActiveBatch(Root))
            throw new InvalidOperationException("Stop or finish the current enhancement before deleting Texture Sets.");
        using var lease = AcquireSerializedWrite();
        var plan = PlanTextureSetDeletion(keys);
        if (plan.BlockedByActivePack) throw new InvalidOperationException(ActivePackSetDeleteMessage);
        var (variants, objects) = UnreferencedAfterDeletion(plan.Sets);
        var packs = TexturePacks().ToList();
        var removedPacks = packs.RemoveAll(pack => plan.PacksToDelete.Any(affected => affected.Id == pack.Id));
        using var transaction = BeginSerializedWrite();
        foreach (var variant in variants)
        {
            ExecuteInTransaction(transaction, """
                DELETE FROM active_built_recipes WHERE variant_key=$key;
                DELETE FROM preferred_built_variants WHERE variant_key=$key;
                DELETE FROM built_dat_variants WHERE variant_key=$key;
                """, ("$key", variant.VariantKey));
        }
        ForgetObjects(transaction, objects);
        if (removedPacks > 0) WriteTexturePacks(transaction, packs, null, writeActive: false);
        transaction.Commit();

        var (deletedObjects, reclaimed) = DeleteObjectFiles(objects);
        return new TextureSetDeletionSummary(variants.Count, removedPacks, deletedObjects, reclaimed);
    }

    private static void ForgetObjects(SqliteTransaction transaction, IEnumerable<(string Sha256, long Bytes)> objects)
    {
        foreach (var (sha, _) in objects)
        {
            ExecuteInTransaction(transaction, """
                DELETE FROM pack_membership WHERE object_sha256=$sha;
                DELETE FROM verified_objects WHERE object_sha256=$sha;
                """, ("$sha", sha));
        }
    }

    /// <summary>Deletes the files of objects whose rows are gone.</summary>
    private (int Deleted, long Bytes) DeleteObjectFiles(IEnumerable<(string Sha256, long Bytes)> objects)
    {
        var deletedObjects = 0;
        long reclaimed = 0;
        foreach (var (sha, bytes) in objects)
        {
            var path = ObjectPath(sha);
            try
            {
                if (!File.Exists(path)) continue;
                File.Delete(path);
                deletedObjects++;
                reclaimed += bytes;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The row is gone; a later deep verify or reset reclaims a file that was briefly held open.
            }
        }
        SavedVariantCompatibility.ForgetVerificationMemory(ObjectRoot);
        return (deletedObjects, reclaimed);
    }
}
